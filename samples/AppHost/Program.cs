using Omny.Core.Aspire;
using Aspire.Hosting.ApplicationModel;
using System.Globalization;

var builder = DistributedApplication.CreateBuilder(args);
IResourceBuilder<ExecutableResource>? oidc = null;
if (builder.Configuration["OMNY_ENABLE_TEST_OIDC"] == "1")
{
    oidc = builder.AddExecutable("test-oidc", "npm", "../TestOidc", "run", "dev")
        .WithHttpEndpoint(name: "http", env: "PORT")
        .WithHttpHealthCheck("/.well-known/openid-configuration", endpointName: "http");
    oidc.WithEnvironment("OMNY_TEST_OIDC_ISSUER", oidc.GetEndpoint("http"));
}
var stack = builder.AddOmnyApp().WithFlociAws();
if (builder.Configuration["OMNY_FRONTEND"] == "react")
    stack.WithTypeScriptWebApplication("ui", ["/**"], "../React", options => options.IsFrontend = true);
else
    stack.WithCSharpWebApplication("ui", ["/**"], "../Blazor/Omny.Sample.Blazor.csproj", options => options.IsFrontend = true);
stack.WithCSharpWebApplication("api", ["/api", "/api/*", "/auth", "/auth/*"], "../ApiHost/Omny.Sample.ApiHost.csproj", options =>
    {
        options.UsesPlatformDatabase = builder.Configuration["OMNY_PLATFORM_DB_NAME"] is not null;
        if (oidc is not null)
            options.EnvironmentReferences["OMNY_TEST_OIDC_ISSUER"] = ReferenceExpression.Create($"{oidc.GetEndpoint("http")}");
        if (builder.ExecutionContext.IsRunMode)
            options.Environment["OMNY_SQS_LOCAL_QUEUE_NAME"] = "omny-visits";
    })
    .WithTelemetryOptions(telemetry =>
    {
        if (builder.Configuration["OMNY_TRACE_SAMPLING_RATE"] is { } rate)
            telemetry.TraceSamplingRate = double.Parse(rate, CultureInfo.InvariantCulture);
    })
    .WithPostgresOptions(postgres =>
    {
        postgres.DbName = "visits";
        postgres.PlatformDbName = builder.Configuration["OMNY_PLATFORM_DB_NAME"];
        postgres.DomainMigrationFiles = ["001_visits.sql", "002_outbox.sql", "003_scheduling.sql"];
        postgres.PlatformMigrationFiles = ["004_tenants.sql", "005_auth_sessions.sql", "006_session_cleanup.sql", "007_revoke_auth_sessions.sql"];
        postgres.TestDbNameApproach = TestDbNameApproach.Test_Prefix_Then_Per_Run_Guid;
        postgres.MigrationProject = "../../src/Omny.Core.Postgres/Omny.Core.Postgres.csproj";
        postgres.ScriptsDirectory = "../Api/migrations";
    });

if (builder.Configuration["OMNY_ENABLE_CACHES"] == "1")
    stack.WithCacheOptions(options =>
    {
        options.PersistentCache = CacheType.DynamoDB;
        options.TemporaryCache = CacheType.Redis;
    });

if (builder.Configuration["OMNY_ENABLE_TYPESCRIPT"] != "0"
    && (builder.Configuration["OMNY_EXPORT_ROUTES_ONLY"] != "1" || builder.Configuration["OMNY_EXPORT_TYPESCRIPT"] == "1"))
    stack.WithTypeScriptWebApplication("typescript", ["/api/sample", "/api/sample/*", "/typescript/*"], "../TypeScript", options =>
    {
        var tenantApi = stack.GetApplicationEndpoint("api");
        options.EnvironmentReferences["OMNY_TENANT_API"] = ReferenceExpression.Create($"{tenantApi}");
        if (oidc is not null)
            options.EnvironmentReferences["OMNY_TEST_OIDC_ISSUER"] = ReferenceExpression.Create($"{oidc.GetEndpoint("http")}");
    });

var gateway = stack.WithGateway(int.TryParse(builder.Configuration["OMNY_GATEWAY_PORT"], out var port) ? port : null);
if (oidc is not null)
    gateway.WaitFor(oidc);
if (builder.Configuration["OMNY_EXPORT_ROUTES_ONLY"] != "1")
    builder.Build().Run();
