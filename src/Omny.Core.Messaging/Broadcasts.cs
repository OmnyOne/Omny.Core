using System.Globalization;
using System.Text.Json.Serialization;
using Omny.Core.Email;
using Omny.Core.Events;
using Omny.Core.Events.Sql;
using Omny.Core.Sql;
using Omny.Core.Tenancy;

namespace Omny.Core.Messaging;

public sealed record MemberContact(Guid Id, string Name, string Email);

/// <summary>The product's members. Only those who may currently be mailed are returned.</summary>
public interface IMemberContacts
{
    /// <param name="ids">The members to look up, or null for every member.</param>
    ValueTask<IReadOnlyList<MemberContact>> FindActiveAsync(Tenant tenant, IReadOnlyList<Guid>? ids,
        CancellationToken cancellationToken);
}

/// <summary>Who a message is meant for: everyone, or any number of groups and individual members.</summary>
public sealed record BroadcastAudience(bool Everyone, IReadOnlyList<Guid> GroupIds, IReadOnlyList<Guid> MemberIds);

public sealed record BroadcastGroup(Guid GroupId, string Name);

/// <param name="IndividualCount">Members chosen by name who are in none of the chosen groups.</param>
public sealed record AudienceSummary(bool Everyone, IReadOnlyList<BroadcastGroup> Groups, int IndividualCount);

public sealed record BroadcastSummary(Guid BroadcastId, string Subject, DateTimeOffset QueuedAt, string Status,
    AudienceSummary Audience, int RecipientCount, int FailedCount);

public sealed record BroadcastDetail(Guid BroadcastId, string Subject, string Body, DateTimeOffset QueuedAt,
    DateTimeOffset? CompletedAt, string Status, Guid SenderId, string SenderName, AudienceSummary Audience,
    int RecipientCount, int FailedCount);

public sealed record BroadcastRecipient(Guid MemberId, string Name, string Email, bool Individual, string Status,
    string? FailureReason, DateTimeOffset? CompletedAt);

public sealed record RecipientPage(IReadOnlyList<BroadcastRecipient> Items, int Total);

public enum BroadcastRejection { EmptyAudience, UnknownGroup, UnknownMember, InvalidMessage }

public sealed record BroadcastResult(Guid BroadcastId, int RecipientCount, BroadcastRejection? Rejection = null);

public sealed record BroadcastQueued(string TenantId, Guid BroadcastId);

public sealed record BroadcastEmailQueued(string TenantId, Guid BroadcastId, MemberContact Recipient,
    string Subject, string Body);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(BroadcastQueued))]
[JsonSerializable(typeof(BroadcastEmailQueued))]
[JsonSerializable(typeof(EmailFeedback))]
internal partial class MessagingJson : JsonSerializerContext;

/// <summary>Sends a message to members and keeps what was sent and who received it.</summary>
public sealed class Broadcasts(ISql sql, SqlEvents events, IMemberContacts contacts)
{
    public const string QueuedEvent = "omny.broadcast-queued.v1";
    public const string EmailEvent = "omny.broadcast-email.v1";
    public const string Kind = "broadcast";
    public const int MaxSubject = 255;
    public const int MaxBody = 20_000;
    public const int RecipientsPerPage = 100;
    private const int RowsPerStatement = 500;

    public async ValueTask<BroadcastResult> QueueAsync(Tenant tenant, MemberContact sender, BroadcastAudience audience,
        string subject, string body, string sourceId, EventUserContext userContext,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > MaxSubject
            || string.IsNullOrWhiteSpace(body) || body.Length > MaxBody)
            return Rejected(BroadcastRejection.InvalidMessage);

        var groupIds = audience.Everyone ? [] : audience.GroupIds.Distinct().ToArray();
        var memberIds = audience.Everyone ? [] : audience.MemberIds.Distinct().ToArray();
        if (!audience.Everyone && groupIds.Length == 0 && memberIds.Length == 0)
            return Rejected(BroadcastRejection.EmptyAudience);

        var groups = new List<BroadcastGroup>();
        var inGroups = new HashSet<Guid>();
        if (groupIds.Length > 0)
        {
            var (list, parameters) = In(tenant, "group", groupIds);
            var names = (await sql.QueryAsync(tenant, new SqlStatement(
                $"SELECT id, name FROM omny_groups WHERE tenant_id = @tenant AND id IN ({list})", parameters),
                row => new BroadcastGroup(row.GetGuid(0), row.GetString(1)), cancellationToken))
                .ToDictionary(group => group.GroupId);
            if (names.Count != groupIds.Length) return Rejected(BroadcastRejection.UnknownGroup);
            groups.AddRange(groupIds.Select(id => names[id]));
            inGroups.UnionWith(await sql.QueryAsync(tenant, new SqlStatement(
                $"SELECT member_id FROM omny_group_members WHERE tenant_id = @tenant AND group_id IN ({list}) AND removed_at IS NULL",
                parameters), row => row.GetGuid(0), cancellationToken));
        }

        var individuals = memberIds.Where(id => !inGroups.Contains(id)).ToHashSet();
        var recipients = await contacts.FindActiveAsync(tenant,
            audience.Everyone ? null : inGroups.Union(memberIds).ToArray(), cancellationToken);
        // A member chosen by name has to be mailable. Inactive group members are left out.
        var found = recipients.Select(recipient => recipient.Id).ToHashSet();
        if (memberIds.Any(id => !found.Contains(id))) return Rejected(BroadcastRejection.UnknownMember);
        if (recipients.Count == 0) return Rejected(BroadcastRejection.EmptyAudience);

        var broadcastId = Guid.NewGuid();
        var envelope = DurableEvents.Create(QueuedEvent, sourceId, tenant.Id, new BroadcastQueued(tenant.Id, broadcastId),
            MessagingJson.Default.BroadcastQueued, userContext);
        await events.CommitAsync(tenant, envelope, async (session, token) =>
        {
            await session.ExecuteAsync(tenant, new SqlStatement("""
                INSERT INTO omny_broadcasts (tenant_id, id, event_id, sender_id, sender_name, subject, body, everyone,
                    individual_count, recipient_count, status, queued_at)
                VALUES (@tenant, @id, @event, @sender, @sender_name, @subject, @body, @everyone,
                    @individuals, @recipients, 'Queued', @queued_at)
                """, new("tenant", tenant.Id), new("id", broadcastId), new("event", envelope.Id),
                new("sender", sender.Id), new("sender_name", sender.Name), new("subject", subject), new("body", body),
                new("everyone", audience.Everyone), new("individuals", individuals.Count),
                new("recipients", recipients.Count), new("queued_at", DateTimeOffset.UtcNow)), token);

            for (var position = 0; position < groups.Count; position++)
                await session.ExecuteAsync(tenant, new SqlStatement("""
                    INSERT INTO omny_broadcast_groups (tenant_id, broadcast_id, group_id, group_name, position)
                    VALUES (@tenant, @id, @group, @name, @position)
                    """, new("tenant", tenant.Id), new("id", broadcastId), new("group", groups[position].GroupId),
                    new("name", groups[position].Name), new("position", position)), token);

            foreach (var chunk in recipients.Chunk(RowsPerStatement))
                await session.ExecuteAsync(tenant, new SqlStatement(
                    "INSERT INTO omny_broadcast_recipients (tenant_id, broadcast_id, member_id, name, email, individual, status) VALUES "
                        + string.Join(", ", chunk.Select((_, i) => $"(@tenant, @id, @member{i}, @name{i}, @email{i}, @individual{i}, 'Queued')")),
                    [
                        new("tenant", tenant.Id), new("id", broadcastId),
                        .. chunk.SelectMany((recipient, i) => new SqlParameter[]
                        {
                            new("member" + i, recipient.Id), new("name" + i, recipient.Name),
                            new("email" + i, recipient.Email), new("individual" + i, individuals.Contains(recipient.Id))
                        })
                    ]), token);
        }, cancellationToken);
        return new BroadcastResult(broadcastId, recipients.Count);
    }

    public async ValueTask<IReadOnlyList<BroadcastSummary>> ListAsync(Tenant tenant, int take,
        CancellationToken cancellationToken = default)
    {
        var rows = await sql.QueryAsync(tenant, new SqlStatement("""
            SELECT id, subject, CAST(queued_at AS text), status, everyone, CAST(individual_count AS bigint), CAST(recipient_count AS bigint),
                   (SELECT CAST(count(*) AS bigint) FROM omny_broadcast_recipients r
                       WHERE r.tenant_id = b.tenant_id AND r.broadcast_id = b.id AND r.status = 'Failed')
            FROM omny_broadcasts b WHERE tenant_id = @tenant ORDER BY queued_at DESC LIMIT @take
            """, new("tenant", tenant.Id), new("take", take)),
            row => (Id: row.GetGuid(0), Subject: row.GetString(1), QueuedAt: Time(row.GetString(2)), Status: row.GetString(3),
                Everyone: row.GetBoolean(4), Individuals: row.GetInt64(5), Recipients: row.GetInt64(6), Failed: row.GetInt64(7)), cancellationToken);
        var groups = await GroupsAsync(tenant, rows.Select(row => row.Id).ToArray(), cancellationToken);
        return rows.Select(row => new BroadcastSummary(row.Id, row.Subject, row.QueuedAt, row.Status,
            new AudienceSummary(row.Everyone, groups[row.Id].ToArray(), checked((int)row.Individuals)),
            checked((int)row.Recipients), checked((int)row.Failed))).ToArray();
    }

    public async ValueTask<BroadcastDetail?> FindAsync(Tenant tenant, Guid broadcastId,
        CancellationToken cancellationToken = default)
    {
        var rows = await sql.QueryAsync(tenant, new SqlStatement("""
            SELECT subject, body, CAST(queued_at AS text), COALESCE(CAST(completed_at AS text), ''), status, sender_id,
                   sender_name, everyone, CAST(individual_count AS bigint), CAST(recipient_count AS bigint),
                   (SELECT CAST(count(*) AS bigint) FROM omny_broadcast_recipients r
                       WHERE r.tenant_id = b.tenant_id AND r.broadcast_id = b.id AND r.status = 'Failed')
            FROM omny_broadcasts b WHERE tenant_id = @tenant AND id = @id
            """, new("tenant", tenant.Id), new("id", broadcastId)),
            row => (Subject: row.GetString(0), Body: row.GetString(1), QueuedAt: Time(row.GetString(2)),
                Completed: row.GetString(3), Status: row.GetString(4), SenderId: row.GetGuid(5), Sender: row.GetString(6),
                Everyone: row.GetBoolean(7), Individuals: row.GetInt64(8), Recipients: row.GetInt64(9), Failed: row.GetInt64(10)), cancellationToken);
        if (rows.Count == 0) return null;
        var found = rows[0];
        var groups = await GroupsAsync(tenant, [broadcastId], cancellationToken);
        return new BroadcastDetail(broadcastId, found.Subject, found.Body, found.QueuedAt,
            found.Completed.Length == 0 ? null : Time(found.Completed), found.Status, found.SenderId, found.Sender,
            new AudienceSummary(found.Everyone, groups[broadcastId].ToArray(), checked((int)found.Individuals)),
            checked((int)found.Recipients), checked((int)found.Failed));
    }

    /// <summary>A message can reach every member, so its recipients are read a page at a time.</summary>
    public async ValueTask<RecipientPage> ListRecipientsAsync(Tenant tenant, Guid broadcastId, string? search, int page,
        CancellationToken cancellationToken = default)
    {
        var filter = string.IsNullOrWhiteSpace(search) ? "" :
            " AND (lower(name) LIKE @search ESCAPE '!' OR lower(email) LIKE @search ESCAPE '!')";
        SqlParameter[] parameters =
        [
            new("tenant", tenant.Id), new("id", broadcastId), new("limit", RecipientsPerPage),
            new("offset", (page - 1L) * RecipientsPerPage),
            .. filter.Length == 0 ? [] : new SqlParameter[] { new("search", Contains(search!)) }
        ];
        var rows = await sql.QueryAsync(tenant, new SqlStatement(
            "SELECT member_id, name, email, individual, status, COALESCE(failure_reason, ''), "
            + "COALESCE(CAST(completed_at AS text), ''), CAST(count(*) OVER () AS bigint) FROM omny_broadcast_recipients "
            + "WHERE tenant_id = @tenant AND broadcast_id = @id" + filter
            + " ORDER BY name, member_id LIMIT @limit OFFSET @offset", parameters),
            row => (Item: new BroadcastRecipient(row.GetGuid(0), row.GetString(1), row.GetString(2), row.GetBoolean(3),
                row.GetString(4), row.GetString(5) is { Length: > 0 } reason ? reason : null,
                row.GetString(6) is { Length: > 0 } at ? Time(at) : null), Total: row.GetInt64(7)), cancellationToken);
        return new RecipientPage(rows.Select(row => row.Item).ToArray(), rows.Count == 0 ? 0 : checked((int)rows[0].Total));
    }

    /// <summary>Adds the handlers that deliver queued messages. <paramref name="session"/> is the consumer's transaction.</summary>
    public static void Register(DurableEventHandlers handlers, ISql session, SqlEvents events, IEmailSender email)
    {
        handlers.Subscribe(QueuedEvent, MessagingJson.Default.BroadcastQueued, async (queued, delivery, token) =>
        {
            var tenant = new Tenant(queued.TenantId);
            // Each recipient is a separate event, so one failing address is retried without resending the others.
            IReadOnlyList<BroadcastEmailQueued> messages;
            var after = Guid.Empty;
            do
            {
                messages = await session.QueryAsync(tenant, new SqlStatement("""
                    SELECT r.member_id, r.name, r.email, b.subject, b.body
                    FROM omny_broadcast_recipients r
                    JOIN omny_broadcasts b ON b.tenant_id = r.tenant_id AND b.id = r.broadcast_id
                    WHERE r.tenant_id = @tenant AND r.broadcast_id = @id AND r.status = 'Queued' AND r.member_id > @after
                    ORDER BY r.member_id LIMIT @limit
                    """, new("tenant", tenant.Id), new("id", queued.BroadcastId), new("after", after),
                    new("limit", RowsPerStatement)),
                    row => new BroadcastEmailQueued(tenant.Id, queued.BroadcastId,
                        new MemberContact(row.GetGuid(0), row.GetString(1), row.GetString(2)), row.GetString(3),
                        row.GetString(4)), token);
                if (messages.Count == 0) break;
                after = messages[^1].Recipient.Id;
                await events.EnqueueAsync(session, tenant, messages.Select(message => DurableEvents.Create(EmailEvent,
                    delivery.InvocationId, tenant.Id, message, MessagingJson.Default.BroadcastEmailQueued,
                    delivery.Envelope.UserContext)).ToArray(), token);
            } while (messages.Count == RowsPerStatement);
        });
        handlers.Subscribe(EmailEvent, MessagingJson.Default.BroadcastEmailQueued, async (message, delivery, token) =>
        {
            var tenant = new Tenant(message.TenantId);
            var attempt = await EmailDelivery.SendAsync(session, email, new EmailMessage(message.Recipient.Email,
                message.Subject, message.Body,
                Reference: new(tenant.Id, Kind, message.BroadcastId, message.Recipient.Id)), delivery, token);

            // Recipients finish concurrently. Writing the broadcast row makes them take turns, so one sees the last delivery.
            await LockAsync(session, tenant, message.BroadcastId, token);
            await session.ExecuteAsync(tenant, new SqlStatement("""
                UPDATE omny_broadcast_recipients SET status = @status, failure_reason = @failure, completed_at = @at
                WHERE tenant_id = @tenant AND broadcast_id = @id AND member_id = @member AND status = 'Queued'
                """, new("tenant", tenant.Id), new("id", message.BroadcastId), new("member", message.Recipient.Id),
                new("status", attempt.Status), new("failure", attempt.FailureReason), new("at", DateTimeOffset.UtcNow)), token);
            await CompleteAsync(session, tenant, message.BroadcastId, token);
        });
        handlers.Subscribe(EmailFeedback.EventType, MessagingJson.Default.EmailFeedback, async (feedback, _, token) =>
        {
            var tenant = new Tenant(feedback.Reference.TenantId);
            await EmailDelivery.RecordAsync(session, feedback.Reference, feedback.Recipient, feedback.Subject, feedback.Type,
                feedback.Reason, feedback.OccurredAt, token);
            if (feedback.Reference.Kind != Kind) return;

            // A complaint means the message arrived. Anything else means it did not.
            var complained = feedback.Type == EmailFailureType.Complained;
            await LockAsync(session, tenant, feedback.Reference.Id, token);
            await session.ExecuteAsync(tenant, new SqlStatement(
                "UPDATE omny_broadcast_recipients SET "
                + (complained ? "" : "status = 'Failed', ")
                + "failure_reason = @reason WHERE tenant_id = @tenant AND broadcast_id = @id AND member_id = @member",
                new("tenant", tenant.Id), new("id", feedback.Reference.Id), new("member", feedback.Reference.MemberId),
                new("reason", complained ? "Reported as spam" : $"{feedback.Type}: {feedback.Reason}")), token);
            if (!complained) await CompleteAsync(session, tenant, feedback.Reference.Id, token);
        });
    }

    private static async ValueTask LockAsync(ISql session, Tenant tenant, Guid broadcastId, CancellationToken token) =>
        await session.ExecuteAsync(tenant, new SqlStatement(
            "UPDATE omny_broadcasts SET status = status WHERE tenant_id = @tenant AND id = @id",
            new("tenant", tenant.Id), new("id", broadcastId)), token);

    private static async ValueTask CompleteAsync(ISql session, Tenant tenant, Guid broadcastId, CancellationToken token) =>
        await session.ExecuteAsync(tenant, new SqlStatement("""
            UPDATE omny_broadcasts SET completed_at = @at, status = CASE
                WHEN EXISTS (SELECT 1 FROM omny_broadcast_recipients WHERE tenant_id = @tenant AND broadcast_id = @id AND status = 'Sent') THEN 'Sent'
                WHEN EXISTS (SELECT 1 FROM omny_broadcast_recipients WHERE tenant_id = @tenant AND broadcast_id = @id AND status = 'Captured') THEN 'Captured'
                ELSE 'Failed' END
            WHERE tenant_id = @tenant AND id = @id AND status = 'Queued'
              AND NOT EXISTS (SELECT 1 FROM omny_broadcast_recipients WHERE tenant_id = @tenant AND broadcast_id = @id AND status = 'Queued')
            """, new("tenant", tenant.Id), new("id", broadcastId), new("at", DateTimeOffset.UtcNow)), token);

    private async ValueTask<ILookup<Guid, BroadcastGroup>> GroupsAsync(Tenant tenant, Guid[] broadcastIds,
        CancellationToken cancellationToken)
    {
        if (broadcastIds.Length == 0) return Array.Empty<Guid>().ToLookup(id => id, _ => default(BroadcastGroup)!);
        var (list, parameters) = In(tenant, "broadcast", broadcastIds);
        var rows = await sql.QueryAsync(tenant, new SqlStatement(
            "SELECT broadcast_id, group_id, group_name FROM omny_broadcast_groups "
            + $"WHERE tenant_id = @tenant AND broadcast_id IN ({list}) ORDER BY position", parameters),
            row => (Broadcast: row.GetGuid(0), Group: new BroadcastGroup(row.GetGuid(1), row.GetString(2))), cancellationToken);
        return rows.ToLookup(row => row.Broadcast, row => row.Group);
    }

    private static (string List, SqlParameter[] Parameters) In(Tenant tenant, string prefix, Guid[] ids) =>
        (string.Join(", ", ids.Select((_, i) => $"@{prefix}{i}")),
            [new("tenant", tenant.Id), .. ids.Select((id, i) => new SqlParameter(prefix + i, id))]);

    private static string Contains(string search) =>
        "%" + search.Trim().ToLowerInvariant().Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%";

    private static DateTimeOffset Time(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static BroadcastResult Rejected(BroadcastRejection rejection) => new(Guid.Empty, 0, rejection);
}
