using System.Globalization;

namespace Omny.Core.Payments;

/// <summary>One tax rate that applies to every new subscription.</summary>
/// <param name="Inclusive">True when the price already contains the tax, false when the tax is added to it.</param>
public sealed record TaxRate(decimal Percentage, bool Inclusive, string Name)
{
    public string Description => string.Create(CultureInfo.InvariantCulture,
        $"{(Inclusive ? "Includes" : "Plus")} {Percentage:0.####}% {Name}");
}

/// <param name="Reference">The application's own name for what is subscribed, returned with every event about it.</param>
public sealed record SubscriptionCheckout(string Reference, string? CustomerId, string SuccessUrl, string CancelUrl);

public enum SubscriptionState
{
    Active,
    Suspended
}

/// <param name="OccurredAt">Unix seconds. Events can arrive out of order, so an older one must not replace a newer one.</param>
public sealed record SubscriptionEvent(string Reference, SubscriptionState State, string SubscriptionId, string? CustomerId,
    long OccurredAt);

/// <param name="IsAuthentic">False when the provider did not sign the message. Answer it with an error.</param>
/// <param name="Subscription">Null for an authentic message that changes nothing.</param>
public sealed record PaymentNotification(bool IsAuthentic, SubscriptionEvent? Subscription = null)
{
    public static PaymentNotification Refused { get; } = new(false);
    public static PaymentNotification Ignored { get; } = new(true);
}

/// <summary>
/// Sells subscriptions through a payment provider's own pages, so card details never reach the application.
/// Only a notification from the provider proves that a subscription works: a browser returning from checkout does not.
/// </summary>
public interface IPaymentProvider
{
    string Name { get; }

    /// <summary>False when the provider's keys or price are not configured.</summary>
    bool CanCharge { get; }

    TaxRate? Tax { get; }

    /// <summary>Returns the page to send the buyer to, or null when the provider refused or did not answer.</summary>
    Task<string?> CreateCheckoutAsync(SubscriptionCheckout checkout, CancellationToken cancellationToken);

    /// <summary>The provider's page for changing how to pay, reading invoices, and cancelling.</summary>
    Task<string?> CreatePortalAsync(string customerId, string returnUrl, CancellationToken cancellationToken);

    /// <summary>Checks and reads a webhook request. Pass the body exactly as it arrived.</summary>
    PaymentNotification ReadNotification(string body, Func<string, string?> header);
}
