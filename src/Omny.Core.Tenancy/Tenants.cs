namespace Omny.Core.Tenancy;

public sealed record Tenant(string Id)
{
    public string? Type { get; init; }
    public string? Subtype { get; init; }
    public string? TimeZone { get; init; }
}
public sealed record TenantOidc(Uri Issuer, string Audience, string? ClientId = null, string? CallbackUrl = null,
    string? LoginUrl = null, string? LogoutUrl = null, string? ClientSecret = null, string Scopes = "openid email profile");

public interface ITenantDirectory
{
    ValueTask<Tenant?> FindAsync(string domain, CancellationToken cancellationToken);
}

public interface ITenantOidcProvider
{
    ValueTask<TenantOidc?> FindAsync(Tenant tenant, CancellationToken cancellationToken);
}

public delegate ValueTask<string?> TenantDatabaseLookup(Tenant tenant, CancellationToken cancellationToken);

public sealed class TenantDatabases(string primary, TenantDatabaseLookup? lookup = null)
{
    public string Primary { get; } = string.IsNullOrWhiteSpace(primary)
        ? throw new ArgumentException("The primary database is required.", nameof(primary))
        : primary;

    public async ValueTask<string> ForAsync(Tenant tenant, CancellationToken cancellationToken = default)
    {
        var connection = lookup is null ? null : await lookup(tenant, cancellationToken);
        return connection ?? Primary;
    }
}

public sealed class DomainTenants : ITenantDirectory
{
    private readonly Dictionary<string, Tenant> tenants;

    public DomainTenants(IEnumerable<KeyValuePair<string, Tenant>> domains)
    {
        tenants = domains.ToDictionary(entry => TenantDirectory.Normalize(entry.Key), entry => entry.Value, StringComparer.Ordinal);
        var profiles = new Dictionary<string, Tenant>(StringComparer.Ordinal);
        foreach (var tenant in tenants.Values)
        {
            if (profiles.TryGetValue(tenant.Id, out var profile) && profile != tenant)
                throw new ArgumentException($"Domains for tenant '{tenant.Id}' must share a tenant profile.", nameof(domains));
            profiles[tenant.Id] = tenant;
        }
    }

    public ValueTask<Tenant?> FindAsync(string domain, CancellationToken cancellationToken) =>
        ValueTask.FromResult(tenants.GetValueOrDefault(TenantDirectory.Normalize(domain)));
}
