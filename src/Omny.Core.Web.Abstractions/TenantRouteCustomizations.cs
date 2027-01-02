using Omny.Core.Tenancy;

namespace Omny.Core.Web;

/// <summary>Handles a shared route for some tenants. Call <paramref name="next"/> to run the shared behavior.</summary>
public delegate ValueTask<ApiResponse> TenantRouteHandler(ApiRequest request, ApiHandler next,
    CancellationToken cancellationToken);

/// <summary>Changes one mapped route for every tenant in a scope. The pattern and methods must equal the mapped route's.</summary>
public sealed record TenantRouteCustomization(string Pattern, HttpMethod Methods, TenantScope Scope,
    TenantRouteHandler Handler);

/// <summary>
/// Maps shared routes and layers each tenant's customizations over them. Every matching scope applies: the most
/// specific one runs first and reaches the less specific ones, and then the shared handler, through its next handler.
/// The shared route's authorization requirement always runs before a customization.
/// </summary>
public sealed class TenantCustomizedEndpoints : IHttpEndpoints
{
    private readonly IHttpEndpoints inner;
    private readonly ITenantDirectory tenants;
    private readonly ILookup<(string, HttpMethod), TenantRouteCustomization> customizations;
    private readonly HashSet<(string, HttpMethod)> mapped = [];

    public TenantCustomizedEndpoints(IHttpEndpoints inner, ITenantDirectory tenants,
        IEnumerable<TenantRouteCustomization> customizations)
    {
        this.inner = inner;
        this.tenants = tenants;
        this.customizations = customizations.ToLookup(item => (item.Pattern, item.Methods));
        foreach (var route in this.customizations)
            if (route.GroupBy(item => item.Scope).FirstOrDefault(scope => scope.Count() > 1) is { } duplicate)
                throw new ArgumentException(
                    $"{route.Key.Item2} {route.Key.Item1} has more than one customization for '{duplicate.Key.Key}'.",
                    nameof(customizations));
    }

    public void Map(string pattern, HttpMethod methods, bool requireAuthorization, ApiHandler handler)
    {
        mapped.Add((pattern, methods));
        var layers = customizations[(pattern, methods)].ToDictionary(item => item.Scope, item => item.Handler);
        inner.Map(pattern, methods, requireAuthorization, layers.Count == 0 ? handler : async (request, token) =>
        {
            var tenant = request.Identity?.Tenant ?? request.Tenant ?? await tenants.FindAsync(request.Host, token);
            return await (tenant is null ? handler : Layer(tenant, layers, handler))(request, token);
        });
    }

    /// <summary>Fails when a customization names a route that was never mapped, so a renamed route cannot drop it silently.</summary>
    public void Verify()
    {
        var unused = customizations.Where(route => !mapped.Contains(route.Key))
            .Select(route => $"{route.Key.Item2} {route.Key.Item1}").ToArray();
        if (unused.Length > 0)
            throw new InvalidOperationException("No shared route matches these customizations: " + string.Join(", ", unused));
    }

    private static ApiHandler Layer(Tenant tenant, IReadOnlyDictionary<TenantScope, TenantRouteHandler> layers,
        ApiHandler shared)
    {
        var handler = shared;
        foreach (var scope in TenantScope.For(tenant).Reverse())
            if (layers.TryGetValue(scope, out var layer))
            {
                var next = handler;
                handler = (request, token) => layer(request, next, token);
            }
        return handler;
    }
}
