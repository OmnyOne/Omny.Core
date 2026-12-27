namespace Omny.Core.Tenancy;

public sealed record Tenant(string Id);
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

public sealed class DomainTenants(IEnumerable<KeyValuePair<string, Tenant>> domains) : ITenantDirectory
{
    private readonly Dictionary<string, Tenant> tenants = domains.ToDictionary(
        entry => Normalize(entry.Key), entry => entry.Value, StringComparer.OrdinalIgnoreCase);

    public ValueTask<Tenant?> FindAsync(string domain, CancellationToken cancellationToken) =>
        ValueTask.FromResult(tenants.GetValueOrDefault(Normalize(domain)));

    private static string Normalize(string domain) => domain.TrimEnd('.');
}
