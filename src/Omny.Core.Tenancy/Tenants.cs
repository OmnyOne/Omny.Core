namespace Omny.Core.Tenancy;

public sealed record Tenant(string Id)
{
    public string? Type { get; init; }
    public string? Subtype { get; init; }
}
public sealed record TenantOidc(Uri Issuer, string Audience);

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
        tenants = domains.ToDictionary(entry => Normalize(entry.Key), entry => entry.Value, StringComparer.OrdinalIgnoreCase);
        var profiles = new Dictionary<string, Tenant>(StringComparer.Ordinal);
        foreach (var tenant in tenants.Values)
        {
            if (profiles.TryGetValue(tenant.Id, out var profile) && profile != tenant)
                throw new ArgumentException($"Domains for tenant '{tenant.Id}' must share a tenant profile.", nameof(domains));
            profiles[tenant.Id] = tenant;
        }
    }

    public ValueTask<Tenant?> FindAsync(string domain, CancellationToken cancellationToken) =>
        ValueTask.FromResult(tenants.GetValueOrDefault(Normalize(domain)));

    private static string Normalize(string domain) => domain.TrimEnd('.');
}
