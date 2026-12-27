using Omny.Core.Aspire;

var builder = DistributedApplication.CreateBuilder(args);
var stack = builder.AddOmnyApp()
    .WithCSharpWebApplication("ui", ["/**"], "../Blazor/Omny.Sample.Blazor.csproj", options => options.IsFrontend = true)
    .WithCSharpWebApplication("api", ["/api", "/api/*", "/auth", "/auth/*"], "../ApiHost/Omny.Sample.ApiHost.csproj", options =>
    {
        options.Environment["Omny__Domains__localhost"] = "sample";
        options.Environment["Omny__Domains__127.0.0.1"] = "sample-alternate";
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
    stack.WithTypeScriptWebApplication("typescript", ["/typescript/*"], "../TypeScript");

stack.WithGateway("../../src/Omny.Core.Gateway/Omny.Core.Gateway.csproj",
    int.TryParse(builder.Configuration["OMNY_GATEWAY_PORT"], out var port) ? port : null);
if (builder.Configuration["OMNY_EXPORT_ROUTES_ONLY"] != "1")
    builder.Build().Run();
