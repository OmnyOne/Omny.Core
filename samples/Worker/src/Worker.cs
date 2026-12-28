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

    public override async Task ScheduledAsync(CfScheduledEvent scheduledEvent, CfEnv env, CfExecutionContext context)
    {
        var tenant = new Tenant("sample");
        var database = new D1Sql(_ => env.GetD1("DB"));
        var statements = new VisitStatements(useSqlite: true);
        var handlers = VisitEvents.Register(database, statements);
        var pending = await database.QueryAsync(tenant,
            new("SELECT id, body FROM omny_outbox WHERE sent_at IS NULL AND dead_lettered_at IS NULL ORDER BY created_at, id LIMIT 25"),
            row => new PendingEvent(row.GetString(0), row.GetString(1)), CancellationToken.None);

        foreach (var item in pending)
        {
            try
            {
                var envelope = DurableEvents.Deserialize(item.Body);
                if (envelope.TenantId != tenant.Id || envelope.Id.ToString("D") != item.Id)
                    throw new InvalidOperationException("The D1 outbox event identity does not match its row.");
                await handlers.DispatchAsync(new(envelope, "d1-recovery:" + scheduledEvent.Cron), CancellationToken.None);
                await database.ExecuteAsync(tenant,
                    new("UPDATE omny_outbox SET sent_at = CURRENT_TIMESTAMP, last_attempt_at = CURRENT_TIMESTAMP, last_error = NULL WHERE id = ? AND sent_at IS NULL AND dead_lettered_at IS NULL",
                        new SqlParameter("id", item.Id)), CancellationToken.None);
            }
            catch (Exception error)
            {
                await database.ExecuteAsync(tenant,
                    new("UPDATE omny_outbox SET attempts = attempts + 1, last_attempt_at = CURRENT_TIMESTAMP, last_error = ?, dead_lettered_at = CASE WHEN attempts + 1 >= 5 THEN CURRENT_TIMESTAMP ELSE dead_lettered_at END WHERE id = ? AND sent_at IS NULL AND dead_lettered_at IS NULL",
                        new SqlParameter("error", error.GetType().Name), new("id", item.Id)), CancellationToken.None);
            }
        }
    }
}

internal sealed class D1VisitWriter(D1Sql database, IVisitStatements statements) : IVisitWriter
{
    public async ValueTask RecordAsync(VisitRecorded visit, string sourceId, EventUserContext? userContext,
        CancellationToken cancellationToken)
    {
        var envelope = VisitEvents.CreateEnvelope(visit, sourceId, userContext);
        var eventId = envelope.Id.ToString("D");
        await database.ExecuteBatchAsync(visit.Tenant, [
            statements.Insert(visit),
            new("INSERT INTO omny_outbox(id, source_id, body) VALUES (?, ?, ?)",
                new SqlParameter("id", eventId), new("source", sourceId), new("body", DurableEvents.Serialize(envelope)))
        ], cancellationToken);
    }
}

internal sealed record PendingEvent(string Id, string Body);
