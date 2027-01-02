namespace Omny.Core.Payments.Server;

/// <summary>The credentials of one merchant account at a provider.</summary>
public sealed record ProviderAccount(string Provider, string Environment, string ClientId, string ClientSecret,
    string WebhookId)
{
    public override string ToString() => $"{Provider} {Environment} account";
}

public sealed record ProviderOrderRequest(Guid PaymentId, string CustomId, string Description, Money Amount,
    string ReturnUrl, string CancelUrl);

public enum ProviderOrderState
{
    /// <summary>The payer has not approved the order.</summary>
    AwaitingPayer,
    /// <summary>The payer approved, and the money has not been taken.</summary>
    Approved,
    /// <summary>The money arrived.</summary>
    Completed,
    /// <summary>The provider is still processing the money.</summary>
    Pending,
    /// <summary>The order can no longer be paid.</summary>
    Failed
}

public sealed record ProviderOrder(string OrderId, ProviderOrderState State, string? ApprovalUrl = null,
    string? CaptureId = null, Money? Captured = null);

public enum ProviderEventKind { Other, OrderApproved, CaptureCompleted, CaptureFailed, CaptureRefunded, CaptureReversed }

/// <summary>A verified provider notification. <see cref="CustomId"/> is the value given when the order was created.</summary>
public sealed record ProviderEvent(string EventId, string Type, ProviderEventKind Kind, string? CustomId,
    string? OrderId, string? CaptureId, Money? Amount);

/// <summary>A payment processor. Implementations hold no per-tenant state.</summary>
public interface IPaymentProvider
{
    string Name { get; }
    Task VerifyAccountAsync(ProviderAccount account, CancellationToken cancellationToken);
    Task<ProviderOrder> CreateOrderAsync(ProviderAccount account, ProviderOrderRequest request, CancellationToken cancellationToken);
    Task<ProviderOrder> GetOrderAsync(ProviderAccount account, string orderId, CancellationToken cancellationToken);
    /// <summary>Takes the money. The same idempotency key never takes it twice.</summary>
    Task<ProviderOrder> CaptureOrderAsync(ProviderAccount account, string orderId, string idempotencyKey,
        CancellationToken cancellationToken);
    /// <summary>Returns null when the notification did not come from the provider.</summary>
    Task<ProviderEvent?> ReadEventAsync(ProviderAccount account, Func<string, string?> header, string body,
        CancellationToken cancellationToken);
}

/// <summary>A provider refused a request or could not be reached. The message is safe to show.</summary>
public sealed class PaymentProviderException(string message, string? code = null, bool declined = false,
    Exception? inner = null) : Exception(message, inner)
{
    public string? Code { get; } = code;
    /// <summary>The payer's funding was refused. No money moved.</summary>
    public bool Declined { get; } = declined;
}
