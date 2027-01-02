namespace Omny.Core.Email;

public sealed record EmailMessage(string To, string Subject, string TextBody, string? HtmlBody = null,
    string? ReplyTo = null, EmailReference? Reference = null);

/// <summary>What a message was sent for, so that a later delivery failure can be matched to it.</summary>
public sealed record EmailReference(string TenantId, string Kind, Guid Id, Guid MemberId);

public enum EmailFailureType
{
    /// <summary>The provider would not accept the message.</summary>
    Refused,
    /// <summary>Every attempt to send failed.</summary>
    GaveUp,
    /// <summary>The recipient's mail system did not take the message.</summary>
    Bounced,
    /// <summary>The recipient reported the message as spam.</summary>
    Complained,
    /// <summary>The provider accepted the message and then discarded it.</summary>
    Rejected
}

/// <summary>A delivery problem a mail provider reported after it accepted a message.</summary>
public sealed record EmailFeedback(EmailReference Reference, string Recipient, string Subject, EmailFailureType Type,
    string Reason, DateTimeOffset OccurredAt)
{
    public const string EventType = "omny.email-feedback.v1";
}

/// <summary>What happened to an accepted message. A sender throws when the message was not accepted.</summary>
public enum EmailOutcome
{
    /// <summary>A mail provider accepted the message for delivery.</summary>
    Sent,
    /// <summary>The message was recorded without contacting a mail provider.</summary>
    Captured
}

public interface IEmailSender
{
    ValueTask<EmailOutcome> SendAsync(EmailMessage message, CancellationToken cancellationToken);
}

/// <summary>The message can never be delivered as configured. Retrying the same message does not help.</summary>
public sealed class EmailRejectedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Keeps recent messages in memory so local runs and tests never contact a mail provider.</summary>
public sealed class CapturedEmailSender(int capacity = 200) : IEmailSender
{
    private readonly Queue<EmailMessage> messages = new();
    private readonly Lock gate = new();

    public IReadOnlyList<EmailMessage> Messages
    {
        get { lock (gate) return messages.ToArray(); }
    }

    public ValueTask<EmailOutcome> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            messages.Enqueue(message);
            while (messages.Count > capacity)
                messages.Dequeue();
        }
        return ValueTask.FromResult(EmailOutcome.Captured);
    }
}

/// <summary>Rejects every message with a clear reason when a deployed host has no sender address.</summary>
public sealed class UnconfiguredEmailSender : IEmailSender
{
    public ValueTask<EmailOutcome> SendAsync(EmailMessage message, CancellationToken cancellationToken) =>
        throw new EmailRejectedException("Email delivery is not configured.");
}
