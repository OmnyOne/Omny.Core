namespace Omny.Core.Tenancy;

public sealed record TenantScope
{
    public string Key { get; }

    private TenantScope(string key) => Key = key;

    public static TenantScope Default { get; } = new("default");
    public static TenantScope ForType(string type) => new("type/" + Part(type));
    public static TenantScope ForSubtype(string type, string subtype) => new("subtype/" + Part(type) + "/" + Part(subtype));
    public static TenantScope ForTenant(string id) => new("tenant/" + Part(id));

    /// <summary>Returns matching scopes in descending order of specificity.</summary>
    public static IEnumerable<TenantScope> For(Tenant tenant)
    {
        yield return ForTenant(tenant.Id);
        if (tenant.Type is { Length: > 0 } type)
        {
            if (tenant.Subtype is { Length: > 0 } subtype)
                yield return ForSubtype(type, subtype);
            yield return ForType(type);
        }
        yield return Default;
    }

    private static string Part(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return value.Replace("%", "%25", StringComparison.Ordinal).Replace("/", "%2F", StringComparison.Ordinal);
    }
}

public sealed record TenantRule<T>(TenantScope Scope, T Value);

/// <summary>Loads one configuration snapshot for the requested tenant and feature.</summary>
public interface ITenantRuleStore<T>
{
    ValueTask<IReadOnlyList<TenantRule<T>>> ReadAsync(Tenant tenant, CancellationToken cancellationToken);
}

public sealed class TenantResolver<T>(IEnumerable<TenantRule<T>> rules, ITenantRuleStore<T>? store = null)
{
    private readonly Dictionary<TenantScope, TenantRule<T>> registered = rules.ToDictionary(rule => rule.Scope);

    public async ValueTask<TenantRule<T>?> ResolveAsync(Tenant tenant, CancellationToken cancellationToken = default)
    {
        var configured = store is null
            ? null
            : (await store.ReadAsync(tenant, cancellationToken)).ToDictionary(rule => rule.Scope);
        foreach (var scope in TenantScope.For(tenant))
        {
            if (registered.TryGetValue(scope, out var rule))
                return rule;
            if (configured is not null && configured.TryGetValue(scope, out var persisted))
                return persisted;
        }
        return null;
    }
}
