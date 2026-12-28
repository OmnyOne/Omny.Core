namespace Omny.Core.Tenancy;

public sealed record TenantSubject(string Issuer, string Subject);
public sealed record TenantDomain(string Name, string TenantId, TenantSubject Owner);
public sealed record TenantRegistration(TenantDomain Domain, Tenant Tenant);

public interface ITenantDefinitions
{
    ValueTask<TenantDomain?> FindDomainAsync(string domain, CancellationToken cancellationToken);
    ValueTask<Tenant?> FindTenantAsync(string id, CancellationToken cancellationToken);
}

public sealed class TenantDefinitions(IEnumerable<Tenant> tenants, IEnumerable<TenantDomain> domains) : ITenantDefinitions
{
    private readonly Dictionary<string, Tenant> profiles = tenants.ToDictionary(tenant => tenant.Id, StringComparer.Ordinal);
    private readonly Dictionary<string, TenantDomain> bindings =
        domains.ToDictionary(domain => TenantDirectory.Normalize(domain.Name), StringComparer.Ordinal);

    public ValueTask<TenantDomain?> FindDomainAsync(string domain, CancellationToken cancellationToken) =>
        ValueTask.FromResult(bindings.GetValueOrDefault(TenantDirectory.Normalize(domain)));

    public ValueTask<Tenant?> FindTenantAsync(string id, CancellationToken cancellationToken) =>
        ValueTask.FromResult(profiles.GetValueOrDefault(id));
}

/// <summary>Resolves domain bindings and tenant profiles from code first, then from the optional store.</summary>
public sealed class TenantDirectory(ITenantDefinitions plugin, ITenantDefinitions? store = null) : ITenantDirectory
{
    public async ValueTask<TenantRegistration?> ResolveAsync(string domain, CancellationToken cancellationToken = default)
    {
        var name = Normalize(domain);
        var binding = await plugin.FindDomainAsync(name, cancellationToken);
        if (binding is null && store is not null)
            binding = await store.FindDomainAsync(name, cancellationToken);
        if (binding is null)
            return null;

        if (Normalize(binding.Name) != name || string.IsNullOrWhiteSpace(binding.Owner.Issuer)
            || string.IsNullOrWhiteSpace(binding.Owner.Subject))
            throw new InvalidOperationException("The domain binding must match the requested domain and have an owner.");

        var tenant = await plugin.FindTenantAsync(binding.TenantId, cancellationToken);
        if (tenant is null && store is not null)
            tenant = await store.FindTenantAsync(binding.TenantId, cancellationToken);
        if (tenant is null || tenant.Id != binding.TenantId || string.IsNullOrWhiteSpace(tenant.Id))
            throw new InvalidOperationException("The domain binding must refer to an existing tenant.");
        return new(binding, tenant);
    }

    public async ValueTask<Tenant?> FindAsync(string domain, CancellationToken cancellationToken) =>
        (await ResolveAsync(domain, cancellationToken))?.Tenant;

    public static string Normalize(string domain) => domain.TrimEnd('.').ToLowerInvariant();
}
