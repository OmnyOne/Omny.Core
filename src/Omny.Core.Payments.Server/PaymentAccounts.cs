using System.Security.Cryptography;
using Omny.Core.Sql;
using Omny.Core.Tenancy;

namespace Omny.Core.Payments.Server;

/// <summary>A merchant account that can take a payment now.</summary>
/// <param name="Currency">The currency a tenant's account was configured for. Null for the platform account.</param>
public sealed record ActiveMerchant(IPaymentProvider Provider, ProviderAccount Account, string? Currency);

/// <summary>Stores and reads the platform's and each tenant's provider accounts.</summary>
public sealed class PaymentAccounts(ISql sql, IEnumerable<IPaymentProvider> providers,
    TenantResolver<PaymentPolicy> policies, PlatformPaymentAccount platform, SecretProtector? protector = null)
{
    private readonly Dictionary<string, IPaymentProvider> providers = providers.ToDictionary(item => item.Name, StringComparer.Ordinal);

    public async ValueTask<PaymentPolicy> PolicyAsync(Tenant tenant, CancellationToken cancellationToken = default) =>
        (await policies.ResolveAsync(tenant, cancellationToken))?.Value ?? PaymentPolicy.Disabled;

    /// <summary>The account that would take a payment, or null when none is usable.</summary>
    public async ValueTask<ActiveMerchant?> FindAsync(Tenant tenant, PaymentMerchant merchant,
        CancellationToken cancellationToken = default)
    {
        if (merchant == PaymentMerchant.Platform)
            return platform.Account is { } account && providers.TryGetValue(account.Provider, out var own)
                ? new(own, account, null) : null;

        var policy = await PolicyAsync(tenant, cancellationToken);
        if (!policy.TenantAccounts || protector is null) return null;
        var stored = await ReadAsync(tenant, cancellationToken);
        if (stored is null || !stored.Enabled || !policy.Environments.Contains(stored.Environment)
            || !providers.TryGetValue(stored.Provider, out var provider)) return null;
        return new(provider, new(stored.Provider, stored.Environment, stored.ClientId,
            Unprotect(tenant, stored), stored.WebhookId), stored.Currency);
    }

    /// <summary>
    /// The account that took an earlier payment, even if it has since been disabled, so that the payment can be
    /// followed to its end.
    /// </summary>
    internal async ValueTask<ActiveMerchant?> ForPaymentAsync(Tenant tenant, PaymentMerchant merchant, string providerName,
        string environment, CancellationToken cancellationToken)
    {
        if (!providers.TryGetValue(providerName, out var provider)) return null;
        if (merchant == PaymentMerchant.Platform)
            return platform.Account is { } account && account.Provider == providerName && account.Environment == environment
                ? new(provider, account, null) : null;
        if (protector is null) return null;
        var stored = await ReadAsync(tenant, cancellationToken);
        return stored is null || stored.Provider != providerName || stored.Environment != environment
            ? null
            : new(provider, new(stored.Provider, stored.Environment, stored.ClientId, Unprotect(tenant, stored),
                stored.WebhookId), stored.Currency);
    }

    public async ValueTask<PaymentAccountView> ViewAsync(Tenant tenant, CancellationToken cancellationToken = default)
    {
        var policy = await PolicyAsync(tenant, cancellationToken);
        var stored = policy.TenantAccounts ? await ReadAsync(tenant, cancellationToken) : null;
        var provider = stored?.Provider ?? providers.Keys.FirstOrDefault() ?? "";
        return new(policy.TenantAccounts, provider, policy.Environments, stored is not null,
            stored?.Environment ?? PaymentEnvironments.Sandbox, stored?.Currency ?? "USD", stored?.ClientId ?? "",
            stored?.WebhookId ?? "", stored?.Enabled ?? false, "/api/payments/webhooks/" + provider, stored?.UpdatedAt,
            policy.TenantAccounts && protector is null
                ? "Online payment settings are not set up on this server yet." : null);
    }

    /// <summary>Checks the credentials with the provider, then stores them.</summary>
    public async ValueTask<PaymentAccountView> SaveAsync(Tenant tenant, SavePaymentAccountRequest request, string actorId,
        CancellationToken cancellationToken = default)
    {
        var policy = await PolicyAsync(tenant, cancellationToken);
        if (!policy.TenantAccounts) throw new PaymentRuleException("This tenant cannot set its own payment account.", 403);
        if (protector is null) throw new PaymentRuleException("Online payment settings are not set up on this server yet.", 409);
        if (!providers.TryGetValue(request.Provider ?? "", out var provider))
            throw new PaymentRuleException("Choose a supported payment provider.");
        if (!policy.Environments.Contains(request.Environment))
            throw new PaymentRuleException("That payment environment is not available.");
        var currency = request.Currency?.Trim().ToUpperInvariant() ?? "";
        var clientId = request.ClientId?.Trim() ?? "";
        var webhookId = request.WebhookId?.Trim() ?? "";
        if (!Money.IsCurrency(currency)) throw new PaymentRuleException("Enter a three-letter currency code.");
        if (clientId.Length is 0 or > 200 || clientId.Contains(':')) throw new PaymentRuleException("Enter the client ID.");
        if (webhookId.Length > 100 || request.ClientSecret?.Length > 500)
            throw new PaymentRuleException("The secret or webhook ID is too long.");

        var stored = await ReadAsync(tenant, cancellationToken);
        var secret = request.ClientSecret?.Trim();
        if (string.IsNullOrEmpty(secret))
        {
            // A stored secret belongs to its client ID and environment.
            if (stored is null || stored.ClientId != clientId || stored.Environment != request.Environment
                || stored.Provider != provider.Name)
                throw new PaymentRuleException("Enter the client secret.");
            secret = Unprotect(tenant, stored);
        }
        try
        {
            await provider.VerifyAccountAsync(new(provider.Name, request.Environment, clientId, secret, webhookId),
                cancellationToken);
        }
        catch (PaymentProviderException exception)
        {
            throw new PaymentRuleException(exception.Message, 422);
        }

        await sql.ExecuteAsync(tenant, new SqlStatement("""
            INSERT INTO omny_payment_accounts (tenant_id, provider, environment, currency, client_id,
                client_secret_protected, webhook_id, enabled, updated_by, updated_at)
            VALUES (@tenant_id, @provider, @environment, @currency, @client_id, @secret, @webhook_id, @enabled, @actor, now())
            ON CONFLICT (tenant_id) DO UPDATE SET provider = EXCLUDED.provider, environment = EXCLUDED.environment,
                currency = EXCLUDED.currency, client_id = EXCLUDED.client_id,
                client_secret_protected = EXCLUDED.client_secret_protected, webhook_id = EXCLUDED.webhook_id,
                enabled = EXCLUDED.enabled, updated_by = EXCLUDED.updated_by, updated_at = now()
            """, new("tenant_id", tenant.Id), new("provider", provider.Name), new("environment", request.Environment),
            new("currency", currency), new("client_id", clientId),
            new("secret", protector.Protect(secret, Context(tenant, provider.Name))), new("webhook_id", webhookId),
            new("enabled", request.Enabled), new("actor", actorId)), cancellationToken);
        return await ViewAsync(tenant, cancellationToken);
    }

    public async ValueTask RemoveAsync(Tenant tenant, CancellationToken cancellationToken = default) =>
        await sql.ExecuteAsync(tenant, new SqlStatement("DELETE FROM omny_payment_accounts WHERE tenant_id = @tenant_id",
            new SqlParameter("tenant_id", tenant.Id)), cancellationToken);

    private static string Context(Tenant tenant, string provider) => $"omny-payment-account\n{tenant.Id}\n{provider}";

    private string Unprotect(Tenant tenant, Stored stored)
    {
        try { return protector!.Unprotect(stored.Secret, Context(tenant, stored.Provider)); }
        catch (CryptographicException)
        {
            throw new PaymentRuleException("The stored payment secret can no longer be read. Enter it again.", 409);
        }
    }

    private async ValueTask<Stored?> ReadAsync(Tenant tenant, CancellationToken cancellationToken)
    {
        var rows = await sql.QueryAsync(tenant, new SqlStatement("""
            SELECT provider, environment, currency, client_id, client_secret_protected, webhook_id, enabled, updated_at::text
            FROM omny_payment_accounts WHERE tenant_id = @tenant_id
            """, new SqlParameter("tenant_id", tenant.Id)), row => new Stored(row.GetString(0), row.GetString(1),
                row.GetString(2), row.GetString(3), row.GetString(4), row.GetString(5), row.GetBoolean(6),
                PaymentRows.Time(row.GetString(7))), cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    private sealed record Stored(string Provider, string Environment, string Currency, string ClientId, string Secret,
        string WebhookId, bool Enabled, DateTimeOffset UpdatedAt);
}
