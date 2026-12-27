using System.Text.Json;
using System.Text.Json.Serialization;
using Omny.Core.Events;
using Omny.Core.Sql;
using Omny.Core.Tenancy;
using Omny.Core.Web;
using HttpMethod = Omny.Core.Web.HttpMethod;

namespace Omny.Sample.Api;

[OmnyEvent("visits.recorded.v1")]
public sealed record VisitRecorded(Tenant Tenant, string Id, string Name);

public sealed record Visit(string Id, string Name);

public interface IVisitStatements
{
    SqlStatement List(string tenant);
    SqlStatement Insert(VisitRecorded visit);
}

public sealed class VisitsApi(ITenantDirectory tenants, ISql database, IVisitStatements statements, IEventPublisher events)
{
    [WebApi(HttpMethod.Get, "/api/visits", false)]
    public async ValueTask<ApiResponse> List(ApiRequest request, CancellationToken cancellationToken)
    {
        var tenant = await tenants.FindAsync(request.Host, cancellationToken);
        if (tenant is null)
            return new(404, "Unknown tenant");

        var visits = await database.QueryAsync(tenant, statements.List(tenant.Id),
            row => new Visit(row.GetString(0), row.GetString(1)), cancellationToken);
        return ApiResponse.Json(JsonSerializer.Serialize(visits.ToArray(), VisitJson.Default.VisitArray));
    }

    [WebApi(HttpMethod.Post, "/api/visits", false)]
    public async ValueTask<ApiResponse> Record(ApiRequest request, CancellationToken cancellationToken)
    {
        var tenant = await tenants.FindAsync(request.Host, cancellationToken);
        if (tenant is null)
            return new(404, "Unknown tenant");

        var name = request.Body.Trim();
        if (name.Length is < 1 or > 80)
            return new(400, "Enter a name between 1 and 80 characters.");

        var visit = new Visit(Guid.NewGuid().ToString("N"), name);
        await events.PublishAsync(new VisitRecorded(tenant, visit.Id, name), cancellationToken);
        return ApiResponse.Json(JsonSerializer.Serialize(visit, VisitJson.Default.Visit), 201);
    }

    [WebApi(Route: "/auth/session")]
    public ValueTask<ApiResponse> Session(ApiRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ApiResponse.Json("""{"authenticated":true}"""));

    [EventHandler]
    public async ValueTask Store(VisitRecorded visit, CancellationToken cancellationToken) =>
        await database.ExecuteAsync(visit.Tenant, statements.Insert(visit), cancellationToken);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Visit))]
[JsonSerializable(typeof(Visit[]))]
internal partial class VisitJson : JsonSerializerContext;
