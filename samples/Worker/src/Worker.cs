using Omny.Core.Events;
using Omny.Core.SharpFlare;
using Omny.Core.Tenancy;
using Omny.Sample.Api;
using SharpFlare;

[Worker]
public sealed class Worker : WorkerEntrypoint
{
    public override Task<CfResponse> FetchAsync(CfRequest request, CfEnv env, CfExecutionContext context)
    {
        var domain = env.GetVar("OMNY_TENANT_DOMAIN");
        var tenants = new DomainTenants([KeyValuePair.Create(domain, new Tenant("sample"))]);
        var database = new D1Sql(_ => env.GetD1("DB"));
        var events = new InProcessEvents();
        var visits = new VisitsApi(tenants, database, new VisitStatements(useSqlite: true), events);
        VisitsApiOmnyEvents.Map(events, visits);

        var router = new CfRouter();
        var endpoints = new WorkerEndpoints(router);
        StatusApiOmnyEndpoints.Map(endpoints);
        VisitsApiOmnyEndpoints.Map(endpoints, visits);
        return router.RunAsync(request, env, context);
    }
}
