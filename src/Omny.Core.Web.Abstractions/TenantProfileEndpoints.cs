using System.Text.Json;
using System.Text.Json.Serialization;
using Omny.Core.Tenancy;

namespace Omny.Core.Web;

/// <summary>Maps the public tenant profile used by browser applications on any supported host.</summary>
public static class TenantProfileEndpoints
{
    public static void Map(IHttpEndpoints endpoints, ITenantDirectory tenants, TenantResolver<string> frontend)
    {
        endpoints.Map("/api/tenant", HttpMethod.Get, false, async (request, cancellationToken) =>
        {
            var tenant = await tenants.FindAsync(request.Host, cancellationToken);
            if (tenant is null)
                return new ApiResponse(404, "Unknown tenant") { CacheControl = "no-store" };

            var module = (await frontend.ResolveAsync(tenant, cancellationToken))?.Value;
            var profile = new PublicTenant(tenant.Id, tenant.Type, tenant.Subtype, tenant.TimeZone, module);
            return ApiResponse.Json(JsonSerializer.Serialize(profile, TenantProfileJson.Default.PublicTenant))
                with { CacheControl = "no-store" };
        });
    }
}

public sealed record PublicTenant(string Id, string? Type, string? Subtype, string? TimeZone, string? FrontendModule);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PublicTenant))]
internal partial class TenantProfileJson : JsonSerializerContext;
