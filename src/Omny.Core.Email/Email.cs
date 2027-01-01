namespace Omny.Core.Email;

public sealed record EmailMessage(string To, string Subject, string TextBody, string? HtmlBody = null,
    string? ReplyTo = null);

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
