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
public sealed record VisitReceipt(string SourceId);
public sealed record SessionInfo(bool Authenticated, string? UserId);

public interface IVisitWriter
{
    ValueTask RecordAsync(VisitRecorded visit, string sourceId, CancellationToken cancellationToken);
}

public interface IVisitStatements
{
    SqlStatement List(string tenant);
    SqlStatement Insert(VisitRecorded visit);
    SqlStatement Receipt(string tenant, string id);
    SqlStatement InsertReceipt(VisitRecorded visit, string sourceId);
}

public sealed class VisitsApi(ITenantDirectory tenants, ISql database, IVisitStatements statements, IVisitWriter writer)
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
        await writer.RecordAsync(new VisitRecorded(tenant, visit.Id, name), request.EventSourceId, cancellationToken);
        return ApiResponse.Json(JsonSerializer.Serialize(visit, VisitJson.Default.Visit), 201);
    }

    [WebApi(Route: "/auth/session")]
    public ValueTask<ApiResponse> Session(ApiRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ApiResponse.Json(JsonSerializer.Serialize(new SessionInfo(true, request.UserId), VisitJson.Default.SessionInfo)));

    [WebApi(HttpMethod.Get, "/api/visits/{id}/receipt", false)]
    public async ValueTask<ApiResponse> Receipt(ApiRequest request, CancellationToken cancellationToken)
    {
        var tenant = await tenants.FindAsync(request.Host, cancellationToken);
        if (tenant is null || !request.RouteValues.TryGetValue("id", out var id))
            return new(404, "Receipt not found");

        var result = await database.QueryAsync(tenant, statements.Receipt(tenant.Id, id),
            row => new VisitReceipt(row.GetString(0)), cancellationToken);
        return result.Count == 0 ? new(404, "Receipt not found") :
            ApiResponse.Json(JsonSerializer.Serialize(result[0], VisitJson.Default.VisitReceipt));
    }
}

public sealed class VisitEvents(ISql sql, IVisitStatements statements)
{
    [EventHandler]
    public async ValueTask RecordReceipt(VisitRecorded visit, EventDelivery delivery, CancellationToken cancellationToken) =>
        await sql.ExecuteAsync(visit.Tenant, statements.InsertReceipt(visit, delivery.Envelope.SourceId), cancellationToken);

    public static DurableEventHandlers Register(ISql session, IVisitStatements statements)
    {
        var handlers = new DurableEventHandlers(VisitJson.Default);
        VisitEventsOmnyEvents.MapDurable(handlers, new VisitEvents(session, statements));
        return handlers;
    }

    public static EventEnvelope CreateEnvelope(VisitRecorded visit, string sourceId) =>
        DurableEvents.Create(VisitRecordedOmnyEvent.Name, sourceId, visit.Tenant.Id, visit, VisitJson.Default.VisitRecorded);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Visit))]
[JsonSerializable(typeof(Visit[]))]
[JsonSerializable(typeof(VisitReceipt))]
[JsonSerializable(typeof(SessionInfo))]
[JsonSerializable(typeof(VisitRecorded))]
internal partial class VisitJson : JsonSerializerContext;
