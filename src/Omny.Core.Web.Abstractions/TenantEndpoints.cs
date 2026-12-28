using Omny.Core.Tenancy;

namespace Omny.Core.Web;

public static class TenantEndpoints
{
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
