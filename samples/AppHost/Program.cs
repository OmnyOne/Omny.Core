using System.Globalization;
using Omny.Core.Aspire;

var builder = DistributedApplication.CreateBuilder(args);
var gatewayPort = int.TryParse(builder.Configuration["OMNY_GATEWAY_PORT"], out var configuredPort)
    ? configuredPort
    : 5080;
var runId = builder.Configuration["OMNY_TEST_RUN_ID"] ?? "local";
var cognitoConfig = builder.Configuration["OMNY_COGNITO_CONFIG_FILE"]
    ?? Path.Combine(Path.GetTempPath(), $"omny-cognito-{runId}.json");
var oidcCallbackUrl = $"http://localhost:{gatewayPort.ToString(CultureInfo.InvariantCulture)}/auth/oidc/callback";
var exportRoutesOnly = builder.Configuration["OMNY_EXPORT_ROUTES_ONLY"] == "1";
var includeTypeScript = builder.Configuration["OMNY_ENABLE_TYPESCRIPT"] != "0"
    && (!exportRoutesOnly || builder.Configuration["OMNY_EXPORT_TYPESCRIPT"] == "1");
var apiEnvironment = new Dictionary<string, string>
{
    ["OMNY_COGNITO_CONFIG_FILE"] = cognitoConfig,
    ["OMNY_OIDC_CALLBACK_URL"] = oidcCallbackUrl,
    ["NODE_USE_SYSTEM_CA"] = "1"
};
if (builder.ExecutionContext.IsRunMode)
    apiEnvironment["OMNY_SQS_LOCAL_QUEUE_NAME"] = "omny-visits";
var applications = new List<OmnyApplicationDefinition>
{
    new()
    {
        Name = "api",
        Runtime = OmnyApplicationRuntime.Dotnet,
        Patterns = ["/api", "/api/*", "/auth", "/auth/*"],
        ProjectPath = "../ApiHost/Omny.Sample.ApiHost.csproj",
        UsesPlatformDatabase = builder.Configuration["OMNY_PLATFORM_DB_NAME"] is not null,
        Environment = apiEnvironment
    }
};

if (includeTypeScript)
{
    applications.Add(new OmnyApplicationDefinition
    {
        Name = "typescript",
        Runtime = OmnyApplicationRuntime.TypeScript,
        Patterns = ["/api/sample", "/api/sample/*", "/typescript/*"],
        ProjectPath = "../TypeScript",
        UsesPlatformDatabase = builder.Configuration["OMNY_PLATFORM_DB_NAME"] is not null,
        Environment = new Dictionary<string, string>
        {
            ["OMNY_COGNITO_CONFIG_FILE"] = cognitoConfig,
            ["NODE_USE_SYSTEM_CA"] = "1"
        },
        EnvironmentReferences = new Dictionary<string, string> { ["OMNY_TENANT_API"] = "api" }
    });
}

var useReact = builder.Configuration["OMNY_FRONTEND"] == "react";
applications.Add(new OmnyApplicationDefinition
{
    Name = "ui",
    Runtime = useReact ? OmnyApplicationRuntime.TypeScript : OmnyApplicationRuntime.Dotnet,
    Patterns = ["/**"],
    ProjectPath = useReact ? "../React" : "../Blazor/Omny.Sample.Blazor.csproj",
    IsFrontend = true
});

builder.AddOmnyApplication(new OmnyAppHostDefinition
{
    GatewayPort = gatewayPort,
    TraceSamplingRate = builder.Configuration["OMNY_TRACE_SAMPLING_RATE"] is { } rate
        ? double.Parse(rate, CultureInfo.InvariantCulture)
        : 0.1,
    AwsEmulator = new AwsEmulatorDefinition
    {
        Bootstrap = new AwsBootstrapDefinition
        {
            Name = "cognito-setup",
            Command = "node",
            WorkingDirectory = "../Cognito",
            Arguments = ["bootstrap.mjs"],
            EndpointEnvironmentVariable = "OMNY_COGNITO_ENDPOINT",
            Environment = new Dictionary<string, string>
            {
                ["OMNY_COGNITO_CONFIG_FILE"] = cognitoConfig,
                ["OMNY_OIDC_CALLBACK_URL"] = oidcCallbackUrl,
                ["NODE_USE_SYSTEM_CA"] = "1"
            }
        }
    },
    Postgres = new PostgresOptions
    {
        DbName = "visits",
        PlatformDbName = builder.Configuration["OMNY_PLATFORM_DB_NAME"],
        DomainMigrationFiles = ["001_visits.sql", "002_outbox.sql", "003_scheduling.sql"],
        PlatformMigrationFiles = ["004_tenants.sql", "005_auth_sessions.sql", "006_session_cleanup.sql", "007_revoke_auth_sessions.sql"],
        TestDbNameApproach = TestDbNameApproach.Test_Prefix_Then_Per_Run_Guid,
        MigrationProject = "../../src/Omny.Core.Postgres/Omny.Core.Postgres.csproj",
        ScriptsDirectory = "../Api/migrations"
    },
    Cache = builder.Configuration["OMNY_ENABLE_CACHES"] == "1"
        ? new CacheOptions { PersistentCache = CacheType.DynamoDB, TemporaryCache = CacheType.Redis }
        : null,
    Applications = [.. applications]
});

if (!exportRoutesOnly)
    builder.Build().Run();
