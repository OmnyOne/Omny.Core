using Omny.Core.Events;
using Omny.Core.SharpFlare;
using Omny.Core.Sql;
using Omny.Core.Tenancy;
using Omny.Core.Web;
using Omny.Sample.Api;
using SharpFlare;

[Worker]
public sealed class Worker : WorkerEntrypoint
{
    public override async Task<CfResponse> FetchAsync(CfRequest request, CfEnv env, CfExecutionContext context)
    {
        var domain = env.GetVar("OMNY_TENANT_DOMAIN");
        var tenants = new DomainTenants([KeyValuePair.Create(domain, new Tenant("sample") { Type = "tennis", Subtype = "seasonal", TimeZone = "America/Toronto" })]);
        var database = new D1Sql(_ => env.GetD1("DB"));
        var statements = new VisitStatements(useSqlite: true);
        var visits = new VisitsApi(tenants, database, statements, new D1VisitWriter(database, statements));

        return await OmnyWorker.RunAsync(request, env, context, endpoints =>
        {
            StatusApiOmnyEndpoints.Map(endpoints);
            VisitsApiOmnyEndpoints.Map(endpoints, visits);
            Scheduling.Map(endpoints, tenants, database, useSqlite: true);
            TenantProfileEndpoints.Map(endpoints, tenants, TenantFeatures.Frontend());
        });
    }
}

internal sealed class D1VisitWriter(D1Sql database, IVisitStatements statements) : IVisitWriter
{
    public async ValueTask RecordAsync(VisitRecorded visit, string sourceId, CancellationToken cancellationToken)
    {
        var envelope = VisitEvents.CreateEnvelope(visit, sourceId);
        var eventId = envelope.Id.ToString("D");
        await database.ExecuteBatchAsync(visit.Tenant, [
            statements.Insert(visit),
            new("INSERT INTO omny_outbox(id, source_id, body) VALUES (?, ?, ?)",
                new SqlParameter("id", eventId), new("source", sourceId), new("body", DurableEvents.Serialize(envelope)))
        ], cancellationToken);

        // D1 runs the sample receipt locally. A separate Worker consumer can drain pending rows after failure.
        await database.ExecuteBatchAsync(visit.Tenant, [
            statements.InsertReceipt(visit, envelope.SourceId),
            new("UPDATE omny_outbox SET sent_at = CURRENT_TIMESTAMP WHERE id = ?", new SqlParameter("id", eventId))
        ], cancellationToken);
    }
}
