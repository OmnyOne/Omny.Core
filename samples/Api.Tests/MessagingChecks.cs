using Npgsql;
using Omny.Core.Email;
using Omny.Core.Email.Ses;
using Omny.Core.Events.Lambda;
using Omny.Core.Events;
using Omny.Core.Events.Postgres;
using Omny.Core.Events.Sql;
using Omny.Core.Messaging;
using Omny.Core.Postgres;
using Omny.Core.Sql;
using Omny.Core.Sql.Dapper;
using Omny.Core.Tenancy;

internal static class MessagingChecks
{
    public static async Task RunAsync(string database, PostgresSql sql, PostgresEvents events)
    {
        await PostgresMigrationRunner.ApplyAsync(new NpgsqlConnectionStringBuilder(database).Database!,
            Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "messaging-migrations")).Order().ToArray(), database);

        var tenant = new Tenant("messaging-" + Guid.NewGuid().ToString("N"));
        var ann = new MemberContact(Guid.NewGuid(), "Ann_1", "ann@example.test");
        var bo = new MemberContact(Guid.NewGuid(), "Bo", "bo@example.test");
        var cy = new MemberContact(Guid.NewGuid(), "Cy", "reject@example.test");
        var inactive = Guid.NewGuid();
        var singles = Guid.NewGuid();
        var doubles = Guid.NewGuid();
        await sql.InTransactionAsync(tenant, async (session, token) =>
        {
            await Groups.SaveAsync(session, tenant, singles, "Singles", token);
            await Groups.SaveAsync(session, tenant, doubles, "Doubles", token);
            Require(await Groups.AddMemberAsync(session, tenant, singles, ann.Id, null, DateTimeOffset.UtcNow, token), "add");
            Require(!await Groups.AddMemberAsync(session, tenant, singles, ann.Id, null, DateTimeOffset.UtcNow, token), "add twice");
            await Groups.AddMemberAsync(session, tenant, doubles, ann.Id, null, DateTimeOffset.UtcNow, token);
            await Groups.AddMemberAsync(session, tenant, doubles, inactive, null, DateTimeOffset.UtcNow, token);
            await Groups.AddMemberAsync(session, tenant, doubles, bo.Id, null, DateTimeOffset.UtcNow, token);
            Require(await Groups.RemoveMemberAsync(session, tenant, doubles, bo.Id, DateTimeOffset.UtcNow, token), "remove");
        }, default);

        var broadcasts = new Broadcasts(sql, events, new Contacts([ann, bo, cy]));
        var user = new EventUserContext("https://issuer.test", "sender");
        async Task<BroadcastResult> Queue(BroadcastAudience audience, string subject = "Hello") =>
            await broadcasts.QueueAsync(tenant, ann, audience, subject, "Body", Guid.NewGuid().ToString("N"), user);

        Require((await Queue(new(false, [], []))).Rejection == BroadcastRejection.EmptyAudience, "empty");
        Require((await Queue(new(false, [Guid.NewGuid()], []))).Rejection == BroadcastRejection.UnknownGroup, "group");
        Require((await Queue(new(false, [], [inactive]))).Rejection == BroadcastRejection.UnknownMember, "member");
        Require((await Queue(new(true, [], []), " ")).Rejection == BroadcastRejection.InvalidMessage, "subject");

        var sent = await Queue(new(false, [singles, doubles], [ann.Id, cy.Id]));
        Require(sent is { Rejection: null, RecipientCount: 2 }, "recipients");

        var handlers = new Func<ISql, DurableEventHandlers>(session =>
        {
            var registered = new DurableEventHandlers(MessagingTestJson.Default);
            Broadcasts.Register(registered, session, events, new RejectingSender());
            return registered;
        });
        var transport = new Collector();
        for (var round = 0; round < 2; round++)
        {
            await events.DispatchAsync(tenant, transport, limit: 100);
            foreach (var envelope in transport.Take(tenant.Id))
                await events.ConsumeAsync(envelope, Guid.NewGuid().ToString("N"), "messaging", handlers);
        }

        var found = await broadcasts.FindAsync(tenant, sent.BroadcastId) ?? throw new InvalidOperationException("missing");
        Require(found.Status == "Captured" && found.CompletedAt is not null && found.Body == "Body", "status " + found.Status);
        Require(found.Audience.Groups.Select(group => group.Name).SequenceEqual(["Singles", "Doubles"])
            && found.Audience.IndividualCount == 1, "audience");
        var listed = (await broadcasts.ListAsync(tenant, 10)).Single();
        Require(listed.Audience.Groups.Count == 2 && listed.RecipientCount == 2, "list");
        var all = await broadcasts.ListRecipientsAsync(tenant, sent.BroadcastId, null, 1);
        Require(all.Total == 2 && all.Items[0] is { Individual: false, Status: "Captured" }
            && all.Items[1] is { Individual: true, Status: "Failed", FailureReason: "Rejected." }, "deliveries");
        Require((await broadcasts.ListRecipientsAsync(tenant, sent.BroadcastId, "N_1", 1)).Total == 1, "search");
        Require((await broadcasts.ListRecipientsAsync(tenant, sent.BroadcastId, "%", 1)).Total == 0, "literal search");
        Require(await broadcasts.FindAsync(new Tenant("another"), sent.BroadcastId) is null, "tenant");
        Require(found.FailedCount == 1 && listed.FailedCount == 1, "failed count");
        var refused = (await EmailDelivery.ListFailuresAsync(sql, tenant, 10)).Single();
        Require(refused is { Type: "Refused", Kind: Broadcasts.Kind, Reason: "Rejected." } && refused.MemberId == cy.Id,
            "refused");

        // A provider reports a bounce and a complaint through the event queue, possibly more than once.
        var reference = new EmailReference(tenant.Id, Broadcasts.Kind, sent.BroadcastId, ann.Id);
        var bounce = await FeedbackChecks.ReportAsync(reference, ann.Email, "Bounce");
        var complaint = await FeedbackChecks.ReportAsync(reference, ann.Email, "Complaint");
        var lambda = new LambdaEvents(events, transport, [tenant], handlers, "messaging", SesFeedback.Read);
        var handled = await lambda.HandleAsync(new LambdaEventInvocation(
            [new("1", bounce), new("2", bounce), new("3", complaint), new("4", """{"source":"aws.ses","detail":{}}""")]),
            new TestLambdaContext());
        Require(handled.BatchItemFailures.Length == 0, "feedback batch");
        var failures = await EmailDelivery.ListFailuresAsync(sql, tenant, 10);
        Require(failures.Count == 3 && failures.Any(failure => failure is { Type: "Bounced", Reason: "550 no such user" })
            && failures.Any(failure => failure.Type == "Complained"), "feedback " + failures.Count);
        var bounced = (await broadcasts.ListRecipientsAsync(tenant, sent.BroadcastId, "Ann", 1)).Items.Single();
        Require(bounced is { Status: "Failed", FailureReason: "Reported as spam" }, "recipient " + bounced.FailureReason);

        // Errors are retried until the queue's last attempt, which records the failure instead of losing it.
        var message = new EmailMessage("down@example.test", "Down", "Body", Reference: reference with { Id = Guid.NewGuid() });
        var attempted = DurableEvents.Create("test", "test", tenant.Id, "x", MessagingTestJson.Default.String);
        try
        {
            await EmailDelivery.SendAsync(sql, new BrokenSender(), message, new(attempted, "1"), default);
            throw new InvalidOperationException("Messaging check failed: retry");
        }
        catch (IOException) { }
        var gaveUp = await EmailDelivery.SendAsync(sql, new BrokenSender(), message, new(attempted, "5", true), default);
        Require(gaveUp.Status == "Failed"
            && (await EmailDelivery.ListFailuresAsync(sql, tenant, 10)).Any(failure => failure.Type == "GaveUp"), "gave up");
    }

    private static void Require(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException("Messaging check failed: " + what);
    }

    private sealed class Collector : IEventTransport
    {
        private readonly List<EventEnvelope> sent = [];

        public ValueTask SendAsync(EventEnvelope envelope, CancellationToken cancellationToken)
        {
            sent.Add(envelope);
            return ValueTask.CompletedTask;
        }

        public EventEnvelope[] Take(string tenantId)
        {
            var found = sent.Where(envelope => envelope.TenantId == tenantId).ToArray();
            sent.Clear();
            return found;
        }
    }

    private sealed class Contacts(MemberContact[] members) : IMemberContacts
    {
        public ValueTask<IReadOnlyList<MemberContact>> FindActiveAsync(Tenant tenant, IReadOnlyList<Guid>? ids,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyList<MemberContact>>(
                members.Where(member => ids is null || ids.Contains(member.Id)).ToArray());
    }

    private sealed class BrokenSender : IEmailSender
    {
        public ValueTask<EmailOutcome> SendAsync(EmailMessage message, CancellationToken cancellationToken) =>
            throw new IOException("The provider is unreachable.");
    }

    private sealed class RejectingSender : IEmailSender
    {
        public ValueTask<EmailOutcome> SendAsync(EmailMessage message, CancellationToken cancellationToken) =>
            message.To.StartsWith("reject", StringComparison.Ordinal)
                ? throw new EmailRejectedException("Rejected.")
                : ValueTask.FromResult(EmailOutcome.Captured);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal partial class MessagingTestJson : System.Text.Json.Serialization.JsonSerializerContext;
