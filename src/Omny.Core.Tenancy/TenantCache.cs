using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Omny.Core.Tenancy;

/// <summary>A cached value, if there is a live one, and the version a later fill has to match.</summary>
public readonly record struct TenantCacheRead(string? Value, string? Version);

/// <summary>
/// A cache shared by every instance of an application. Invalidation changes the version, so that a fill which read
/// before a change cannot put the old value back.
/// </summary>
public interface ITenantCacheStore
{
    /// <summary>Returns null when the cache cannot be read, and the caller then loads without filling.</summary>
    ValueTask<TenantCacheRead?> ReadAsync(string key, CancellationToken cancellationToken);
    ValueTask FillAsync(string key, string value, string? version, TimeSpan lifetime, CancellationToken cancellationToken);
    /// <summary>Must throw when it fails, because the old value would otherwise stay until it expires.</summary>
    ValueTask InvalidateAsync(string key, CancellationToken cancellationToken);
}

/// <summary>Remembers what one request or event has already loaded.</summary>
public static class RequestCache
{
    private static readonly AsyncLocal<ConcurrentDictionary<string, object>?> Values = new();

    public static IDisposable Begin()
    {
        var previous = Values.Value;
        Values.Value = new(StringComparer.Ordinal);
        return new Scope(previous);
    }

    /// <summary>Loads once per request. Null results are not kept, and outside a request nothing is.</summary>
    public static async ValueTask<T?> GetAsync<T>(string key, Func<ValueTask<T?>> load) where T : class
    {
        var values = Values.Value;
        if (values is not null && values.TryGetValue(key, out var found)) return (T)found;
        var loaded = await load();
        if (loaded is not null) values?.TryAdd(key, loaded);
        return loaded;
    }

    public static void Remove(string key) => Values.Value?.TryRemove(key, out _);

    private sealed class Scope(ConcurrentDictionary<string, object>? previous) : IDisposable
    {
        public void Dispose() => Values.Value = previous;
    }
}

/// <summary>How long a shared entry can outlive a change that did not invalidate it, such as a manual database edit.</summary>
public sealed record TenantCacheLifetimes(TimeSpan Definitions, TimeSpan Roles)
{
    public static TenantCacheLifetimes Default { get; } = new(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1));
}

/// <summary>Looks in the request, then in the shared store if one is configured, then loads.</summary>
public sealed class TenantCache(ITenantCacheStore? store = null, TenantCacheLifetimes? lifetimes = null)
{
    public TenantCacheLifetimes Lifetimes { get; } = lifetimes ?? TenantCacheLifetimes.Default;

    public static string Key(params string[] parts) => JsonSerializer.Serialize(parts, TenantCacheJson.Default.StringArray);

    public ValueTask<T?> GetAsync<T>(string key, TimeSpan lifetime, JsonTypeInfo<T> json, Func<ValueTask<T?>> load,
        CancellationToken cancellationToken) where T : class => RequestCache.GetAsync<T>(key, async () =>
    {
        if (store is null) return await load();
        var read = await store.ReadAsync(key, cancellationToken);
        if (read?.Value is { } cached && Parse(cached, json) is { } value) return value;
        var loaded = await load();
        if (loaded is not null && read is { } seen)
            await store.FillAsync(key, JsonSerializer.Serialize(loaded, json), seen.Version, lifetime, cancellationToken);
        return loaded;
    });

    /// <summary>Applies a change between two invalidations, so that an unreachable cache stops it before it happens.</summary>
    public async ValueTask ChangeAsync(string key, Func<ValueTask> change, CancellationToken cancellationToken)
    {
        if (store is not null) await store.InvalidateAsync(key, cancellationToken);
        try
        {
            await change();
        }
        finally
        {
            RequestCache.Remove(key);
            // The change may have been made even if it threw or the caller has gone.
            if (store is not null) await store.InvalidateAsync(key, CancellationToken.None);
        }
    }

    private static T? Parse<T>(string cached, JsonTypeInfo<T> json) where T : class
    {
        // An entry written by another version of the application may not match, and is then loaded again.
        try { return JsonSerializer.Deserialize(cached, json); }
        catch (JsonException) { return null; }
    }
}

public sealed class CachedTenantDefinitions(ITenantDefinitions definitions, TenantCache cache) : ITenantDefinitions
{
    public ValueTask<TenantDomain?> FindDomainAsync(string domain, CancellationToken cancellationToken) =>
        cache.GetAsync(TenantCache.Key("domain", domain), cache.Lifetimes.Definitions, TenantCacheJson.Default.TenantDomain,
            () => definitions.FindDomainAsync(domain, cancellationToken), cancellationToken);

    public ValueTask<Tenant?> FindTenantAsync(string id, CancellationToken cancellationToken) =>
        cache.GetAsync(TenantCache.Key("tenant", id), cache.Lifetimes.Definitions, TenantCacheJson.Default.Tenant,
            () => definitions.FindTenantAsync(id, cancellationToken), cancellationToken);
}

/// <summary>
/// Caches each subject's roles and each role's permissions. Role changes made through this class take effect at once.
/// Lists of role holders are not cached.
/// </summary>
public sealed class CachedTenantRoles(ITenantRoleAssignments assignments, ITenantRoleManagement management,
    ITenantRolePermissions permissions, ITenantRoleDirectory directory, TenantCache cache)
    : ITenantRoleAssignments, ITenantRoleManagement, ITenantRolePermissions, ITenantRoleDirectory
{
    public async ValueTask<IReadOnlyList<string>?> FindRolesAsync(Tenant tenant, TenantSubject subject,
        CancellationToken cancellationToken) =>
        await cache.GetAsync(RolesKey(tenant, subject), cache.Lifetimes.Roles, TenantCacheJson.Default.StringArray,
            async () => (await assignments.FindRolesAsync(tenant, subject, cancellationToken))?.ToArray(), cancellationToken);

    public async ValueTask<IReadOnlySet<string>?> FindPermissionsAsync(Tenant tenant, string role,
        CancellationToken cancellationToken)
    {
        var found = await cache.GetAsync(TenantCache.Key("permissions", tenant.Id, role), cache.Lifetimes.Roles,
            TenantCacheJson.Default.StringArray,
            async () => (await permissions.FindPermissionsAsync(tenant, role, cancellationToken))?.ToArray(), cancellationToken);
        return found?.ToHashSet(StringComparer.Ordinal);
    }

    public ValueTask<IReadOnlyList<TenantSubject>> FindSubjectsAsync(Tenant tenant, IReadOnlyList<string> roles,
        CancellationToken cancellationToken) => directory.FindSubjectsAsync(tenant, roles, cancellationToken);

    public ValueTask AssignRoleAsync(Tenant tenant, TenantSubject subject, string role, CancellationToken cancellationToken) =>
        cache.ChangeAsync(RolesKey(tenant, subject),
            () => management.AssignRoleAsync(tenant, subject, role, cancellationToken), cancellationToken);

    public ValueTask RemoveRoleAsync(Tenant tenant, TenantSubject subject, string role, CancellationToken cancellationToken) =>
        cache.ChangeAsync(RolesKey(tenant, subject),
            () => management.RemoveRoleAsync(tenant, subject, role, cancellationToken), cancellationToken);

    private static string RolesKey(Tenant tenant, TenantSubject subject) =>
        TenantCache.Key("roles", tenant.Id, subject.Issuer, subject.Subject);
}

[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(Tenant))]
[JsonSerializable(typeof(TenantDomain))]
internal sealed partial class TenantCacheJson : JsonSerializerContext;
