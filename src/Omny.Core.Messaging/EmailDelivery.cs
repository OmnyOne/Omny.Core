using System.Globalization;
using Omny.Core.Email;
using Omny.Core.Events;
using Omny.Core.Sql;
using Omny.Core.Tenancy;

namespace Omny.Core.Messaging;

public sealed record EmailFailure(string Kind, Guid ReferenceId, Guid MemberId, string Type, string Recipient,
    string Subject, string Reason, DateTimeOffset OccurredAt);

/// <param name="Status">Sent, Captured or Failed.</param>
public sealed record EmailAttempt(string Status, string? FailureReason);

/// <summary>Sends email from an event handler and records what did not arrive.</summary>
public static class EmailDelivery
{
    /// <summary>
    /// Sends a message that has a <see cref="EmailMessage.Reference"/>. A refused address fails at once. Other errors
    /// escape, so that the event is retried, until the last attempt, when they are recorded.
    /// </summary>
    public static async ValueTask<EmailAttempt> SendAsync(ISql session, IEmailSender email, EmailMessage message,
        EventDelivery delivery, CancellationToken cancellationToken)
    {
        var reference = message.Reference ?? throw new ArgumentException("The message needs a reference.", nameof(message));
        EmailFailureType type;
        string reason;
        try
        {
            return new((await email.SendAsync(message, cancellationToken)).ToString(), null);
        }
        catch (EmailRejectedException refused) { (type, reason) = (EmailFailureType.Refused, refused.Message); }
        catch (Exception error) when (delivery.LastAttempt && !cancellationToken.IsCancellationRequested)
        {
            // Provider errors can name internal resources, so only the kind of error is kept.
            (type, reason) = (EmailFailureType.GaveUp, "Every attempt failed: " + error.GetType().Name);
        }

        await RecordAsync(session, reference, message.To, message.Subject, type, reason, DateTimeOffset.UtcNow,
            cancellationToken);
        return new("Failed", reason);
    }

    public static async ValueTask RecordAsync(ISql session, EmailReference reference, string recipient, string subject,
        EmailFailureType type, string reason, DateTimeOffset at, CancellationToken cancellationToken) =>
        await session.ExecuteAsync(new Tenant(reference.TenantId), new SqlStatement("""
            INSERT INTO omny_email_failures
                (tenant_id, kind, reference_id, member_id, failure_type, recipient, subject, reason, occurred_at)
            VALUES (@tenant, @kind, @reference, @member, @type, @recipient, @subject, @reason, @at)
            ON CONFLICT (tenant_id, kind, reference_id, member_id, failure_type) DO NOTHING
            """, new("tenant", reference.TenantId), new("kind", reference.Kind), new("reference", reference.Id),
            new("member", reference.MemberId), new("type", type.ToString()), new("recipient", recipient),
            new("subject", subject), new("reason", reason), new("at", at)), cancellationToken);

    public static ValueTask<IReadOnlyList<EmailFailure>> ListFailuresAsync(ISql sql, Tenant tenant, int take,
        CancellationToken cancellationToken = default) =>
        sql.QueryAsync(tenant, new SqlStatement("""
            SELECT kind, reference_id, member_id, failure_type, recipient, subject, reason, CAST(occurred_at AS text)
            FROM omny_email_failures WHERE tenant_id = @tenant ORDER BY occurred_at DESC LIMIT @take
            """, new("tenant", tenant.Id), new("take", take)),
            row => new EmailFailure(row.GetString(0), row.GetGuid(1), row.GetGuid(2), row.GetString(3), row.GetString(4),
                row.GetString(5), row.GetString(6),
                DateTimeOffset.Parse(row.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)),
            cancellationToken);
}
