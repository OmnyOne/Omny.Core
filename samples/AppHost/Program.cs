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
var stack = builder.AddOmnyApp()
    .WithFlociAws()
    .WithCSharpWebApplication("ui", ["/**"], "../Blazor/Omny.Sample.Blazor.csproj", options => options.IsFrontend = true)
    .WithCSharpWebApplication("api", ["/api", "/api/*", "/auth", "/auth/*"], "../ApiHost/Omny.Sample.ApiHost.csproj", options =>
    {
        if (oidc is not null)
            options.EnvironmentReferences["OMNY_TEST_OIDC_ISSUER"] = ReferenceExpression.Create($"{oidc.GetEndpoint("http")}");
        if (builder.ExecutionContext.IsRunMode)
            options.Environment["OMNY_SQS_LOCAL_QUEUE_NAME"] = "omny-visits";
        options.Environment["Omny__Domains__localhost"] = "sample";
        options.Environment["Omny__Domains__127.0.0.1"] = "sample-alternate";
        options.Environment["Omny__Domains__all-year.example.test"] = "all-year";
        options.Environment["Omny__Domains__generic.example.test"] = "generic";
        options.Environment["Omny__TenantProfiles__sample__Type"] = "tennis";
        options.Environment["Omny__TenantProfiles__sample__Subtype"] = "seasonal";
        options.Environment["Omny__TenantProfiles__sample-alternate__Type"] = "tennis";
        options.Environment["Omny__TenantProfiles__sample-alternate__Subtype"] = "seasonal";
        options.Environment["Omny__TenantProfiles__all-year__Type"] = "tennis";
        options.Environment["Omny__TenantProfiles__all-year__Subtype"] = "all-year";
    })
    .WithTelemetryOptions(telemetry =>
    {
        if (builder.Configuration["OMNY_TRACE_SAMPLING_RATE"] is { } rate)
            telemetry.TraceSamplingRate = double.Parse(rate, CultureInfo.InvariantCulture);
    })
    .WithPostgresOptions(postgres =>
    {
        postgres.DbName = "visits";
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

if (builder.Configuration["OMNY_ENABLE_TYPESCRIPT"] == "1")
    stack.WithTypeScriptWebApplication("typescript", ["/typescript/*"], "../TypeScript", options =>
    {
        if (oidc is not null)
            options.EnvironmentReferences["OMNY_TEST_OIDC_ISSUER"] = ReferenceExpression.Create($"{oidc.GetEndpoint("http")}");
    });

var gateway = stack.WithGateway("../../src/Omny.Core.Gateway/Omny.Core.Gateway.csproj",
    int.TryParse(builder.Configuration["OMNY_GATEWAY_PORT"], out var port) ? port : null);
if (oidc is not null)
    gateway.WaitFor(oidc);
if (builder.Configuration["OMNY_EXPORT_ROUTES_ONLY"] != "1")
    builder.Build().Run();
