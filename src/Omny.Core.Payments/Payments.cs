using System.Globalization;
using System.Text.Json.Serialization;

namespace Omny.Core.Payments;

/// <summary>Where a payment stands. Only <see cref="Completed"/> means that the money arrived and has not been returned.</summary>
public static class PaymentStatuses
{
    /// <summary>A checkout was started and the payer has not paid.</summary>
    public const string Pending = "pending";
    /// <summary>The provider was asked to take the money, and the result is not yet known.</summary>
    public const string Capturing = "capturing";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    public const string Refunded = "refunded";
    /// <summary>The provider or the payer's bank took the money back.</summary>
    public const string Reversed = "reversed";
}

public static class PaymentEnvironments
{
    public const string Sandbox = "sandbox";
    public const string Live = "live";
}

/// <summary>An amount in a currency's major unit.</summary>
public sealed record Money(decimal Amount, string Currency)
{
    private static readonly HashSet<string> WholeUnits = new(StringComparer.Ordinal) { "HUF", "JPY", "TWD" };

    public static int Decimals(string currency) => WholeUnits.Contains(currency) ? 0 : 2;

    /// <summary>Whether the amount is positive and has no more decimal places than its currency takes.</summary>
    [JsonIgnore]
    public bool IsPayable => Amount > 0 && Amount <= 9_999_999.99m && IsCurrency(Currency)
        && decimal.Round(Amount, Decimals(Currency)) == Amount;

    public static bool IsCurrency(string? value) => value is { Length: 3 } && value.All(char.IsAsciiLetterUpper);

    public string Format() => Amount.ToString(Decimals(Currency) == 0 ? "0" : "0.00", CultureInfo.InvariantCulture);

    public override string ToString() => $"{Format()} {Currency}";
}

/// <summary>A payment as an application or its users see it. It holds no credentials.</summary>
public sealed record PaymentView(Guid Id, string Purpose, string Reference, string PayerId, string Description,
    decimal Amount, string Currency, string Status, string Provider, string Environment,
    string? ProviderOrderId, string? ProviderCaptureId, string? Issue, DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt, string? Data = null);

/// <summary>Where to send the payer to approve a payment.</summary>
public sealed record CheckoutResponse(Guid PaymentId, string ApprovalUrl);

/// <summary>A tenant's provider account. The client secret is write-only.</summary>
public sealed record PaymentAccountView(bool Configurable, string Provider, IReadOnlyList<string> Environments,
    bool Configured, string Environment, string Currency, string ClientId, string WebhookId, bool Enabled,
    string WebhookPath, DateTimeOffset? UpdatedAt, string? Unavailable = null);

/// <summary>Leave <see cref="ClientSecret"/> empty to keep the stored secret.</summary>
public sealed record SavePaymentAccountRequest(string Provider, string Environment, string Currency, string ClientId,
    string? ClientSecret, string? WebhookId, bool Enabled);

public sealed record PaymentError(string Error);

[JsonSourceGenerationOptions(System.Text.Json.JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(PaymentView))]
[JsonSerializable(typeof(IReadOnlyList<PaymentView>))]
[JsonSerializable(typeof(CheckoutResponse))]
[JsonSerializable(typeof(PaymentAccountView))]
[JsonSerializable(typeof(SavePaymentAccountRequest))]
[JsonSerializable(typeof(PaymentError))]
public sealed partial class PaymentJson : JsonSerializerContext;
