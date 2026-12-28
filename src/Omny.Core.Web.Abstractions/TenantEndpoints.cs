using Omny.Core.Tenancy;

namespace Omny.Core.Web;

public static class TenantEndpoints
{
    public static void MapTenantPermission(this IHttpEndpoints endpoints, TenantDirectory tenants, TenantAccess access,
        string pattern, HttpMethod methods, string permission, ApiHandler handler)
    {
        endpoints.Map(pattern, methods, true, async (request, token) =>
        {
            var registration = await tenants.ResolveAsync(request.Host, token);
            if (request.Identity is not { } identity || registration?.Tenant.Id != identity.Tenant.Id
                || !await access.AllowsAsync(registration, identity.Subject, permission, token))
                return new(403, "Forbidden") { CacheControl = "no-store" };

            return await handler(request with { Tenant = registration.Tenant }, token);
        });
    }

    /// <summary>Maps one route and selects its handler after resolving the request domain to a tenant.</summary>
    public static void MapTenant(this IHttpEndpoints endpoints, ITenantDirectory tenants, string pattern,
        HttpMethod methods, TenantResolver<ApiHandler> handlers, bool requireAuthorization = true)
    {
        endpoints.Map(pattern, methods, requireAuthorization, async (request, token) =>
        {
            var tenant = await tenants.FindAsync(request.Host, token);
            if (tenant is null || await handlers.ResolveAsync(tenant, token) is not { } handler)
                return new(404, "Not found");

            return await handler.Value(request with { Tenant = tenant }, token);
        });
    }
}
