using Omny.Core.Sql;
using Omny.Core.Tenancy;
using Omny.Core.Web;

namespace Omny.Core.Payments.Server;

/// <summary>Who receives the money.</summary>
public enum PaymentMerchant
{
    /// <summary>The application's own account, used to charge its tenants.</summary>
    Platform,
    /// <summary>The account the tenant configured, used to charge the tenant's users.</summary>
    Tenant
}

/// <summary>
/// Whether a tenant may receive payments into its own provider account. Resolve it by tenant scope, so that an
/// application can allow it for a type of tenant, a subtype, or one tenant.
/// </summary>
/// <param name="TenantAccounts">Whether the tenant may configure and use its own account.</param>
/// <param name="AllowLive">Whether tenant accounts may use the provider's live environment.</param>
public sealed record PaymentPolicy(bool TenantAccounts, bool AllowLive = false)
{
    public static PaymentPolicy Disabled { get; } = new(false);

    public IReadOnlyList<string> Environments =>
        AllowLive ? [PaymentEnvironments.Sandbox, PaymentEnvironments.Live] : [PaymentEnvironments.Sandbox];
}

/// <summary>The platform's own merchant account, from host configuration.</summary>
public sealed record PlatformPaymentAccount(ProviderAccount? Account)
{
    /// <summary>
    /// Reads OMNY_PAYPAL_CLIENT_ID, OMNY_PAYPAL_CLIENT_SECRET, OMNY_PAYPAL_WEBHOOK_ID and OMNY_PAYPAL_ENVIRONMENT
    /// (sandbox unless set to live).
    /// </summary>
    public static PlatformPaymentAccount FromConfiguration(Func<string, string?> setting)
    {
        var id = setting("OMNY_PAYPAL_CLIENT_ID");
        var secret = setting("OMNY_PAYPAL_CLIENT_SECRET");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(secret)) return new((ProviderAccount?)null);
        var environment = setting("OMNY_PAYPAL_ENVIRONMENT") is { Length: > 0 } value ? value : PaymentEnvironments.Sandbox;
        if (environment is not (PaymentEnvironments.Sandbox or PaymentEnvironments.Live))
            throw new InvalidOperationException("OMNY_PAYPAL_ENVIRONMENT must be sandbox or live.");
        return new(new ProviderAccount(PayPalProvider.ProviderName, environment, id.Trim(), secret.Trim(),
            setting("OMNY_PAYPAL_WEBHOOK_ID")?.Trim() ?? ""));
    }
}

/// <summary>
/// A payment to collect. The application decides the amount on the server. At most one payment can take money for a
/// purpose and reference until it is refunded, so the reference must name the thing being bought.
/// </summary>
/// <param name="Origin">The site the payer returns to, such as https://tenant.example.</param>
/// <param name="ReturnPath">A path on that site. The payment ID is appended as the payment query parameter.</param>
/// <param name="Data">
/// What the handler needs to apply the payment, such as the chosen option. The payer can read it, so keep secrets out.
/// </param>
public sealed record CheckoutRequest(PaymentMerchant Merchant, string Purpose, string Reference, string PayerId,
    string Description, Money Amount, Uri Origin, string ReturnPath, string? Data = null);

/// <summary>What the application does when money for one purpose arrives or goes back.</summary>
public interface IPaymentHandler
{
    string Purpose { get; }

    /// <summary>Called before money is taken. Returns why it can no longer be applied, or null.</summary>
    ValueTask<string?> CheckAsync(Tenant tenant, PaymentView payment, CancellationToken cancellationToken);

    /// <summary>
    /// Applies a completed payment, in the transaction that records it. It runs once. Returns a problem for staff to
    /// resolve, such as a purchase that stopped being available, or null. Throw only for failures worth retrying.
    /// </summary>
    ValueTask<string?> CompletedAsync(ISql session, Tenant tenant, PaymentView payment, CancellationToken cancellationToken);

    /// <summary>Withdraws what a completed payment bought, after the money went back.</summary>
    ValueTask RefundedAsync(ISql session, Tenant tenant, PaymentView payment, CancellationToken cancellationToken);
}

/// <summary>The application's authorization for the payment routes.</summary>
public interface IPaymentAccess
{
    /// <summary>The application's ID for the caller, or null when the caller may not pay here.</summary>
    ValueTask<string?> PayerIdAsync(ApiRequest request, CancellationToken cancellationToken);
    /// <summary>Whether the caller may see every payment made to the tenant.</summary>
    ValueTask<bool> CanViewAllAsync(ApiRequest request, CancellationToken cancellationToken);
    /// <summary>Whether the caller may change where the tenant's money goes.</summary>
    ValueTask<bool> CanManageAccountAsync(ApiRequest request, CancellationToken cancellationToken);
}

/// <summary>A request the payment rules do not allow. The message is safe to show.</summary>
public sealed class PaymentRuleException(string message, int status = 400) : Exception(message)
{
    public int Status { get; } = status;
}
