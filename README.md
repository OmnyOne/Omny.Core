# Omny.Core

Omny is an infrastructure-from-code starter for C# and TypeScript. An Aspire AppHost describes applications, paths, databases, and optional caches. Application libraries declare handlers. Host projects select transport, SQL execution, tenant resolution, and authentication.

The visit-book sample has a Blazor WebAssembly frontend and a separate ASP.NET Core API host. The SharpFlare Worker uses the same API library through Cloudflare bindings with D1.

## Run the sample

Use a current .NET 10 SDK or .NET 11, Aspire CLI 13.6 or later, Node.js 24+, and Docker. Make sure the `aspire` on your PATH supports `start`, `wait`, and `stop`.

```sh
OMNY_GATEWAY_PORT=5080 aspire run --apphost samples/AppHost/Omny.Sample.AppHost.csproj
```

Open `http://localhost:5080`. Aspire starts PostgreSQL, runs the SQL migrations, and routes the frontend and the API through `stack-ready`. The dashboard lists each resource and its logs. See the [sample AppHost](samples/AppHost/Program.cs).

```csharp
var stack = builder.AddOmnyApp()
    .WithCSharpWebApplication("ui", ["/**"], "../Blazor/Omny.Sample.Blazor.csproj",
        options => options.IsFrontend = true)
    .WithCSharpWebApplication("api", ["/api", "/api/*", "/auth", "/auth/*"],
        "../ApiHost/Omny.Sample.ApiHost.csproj")
    .WithPostgresOptions(options =>
    {
        options.DbName = "visits";
        options.TestDbNameApproach = TestDbNameApproach.Test_Prefix_Then_Per_Run_Guid;
        options.MigrationProject = "../../src/Omny.Core.Postgres/Omny.Core.Postgres.csproj";
        options.ScriptsDirectory = "../Api/migrations";
    })
    .WithCacheOptions(options =>
    {
        options.PersistentCache = CacheType.DynamoDB;
        options.TemporaryCache = CacheType.Redis;
    });

stack.WithGateway("../../src/Omny.Core.Gateway/Omny.Core.Gateway.csproj");
```

The checked-in sample enables cache containers with `OMNY_ENABLE_CACHES=1`. Set `OMNY_ENABLE_TYPESCRIPT=1` to add the Node sample at `/typescript/status`. Its response reports whether Aspire supplied the PostgreSQL URL.

## Test

```sh
dotnet build src/Omny.Core.slnx
dotnet run --project tests/Omny.Core.Routing.Tests --no-build
cd tests/e2e
npm ci
npx playwright install chromium
npm test
```

The npm runner starts the AppHost with Aspire, waits for `stack-ready` to be healthy, runs the TypeScript Playwright suite, and stops the AppHost. Each invocation passes a generated `OMNY_TEST_RUN_ID` for a separate PostgreSQL database. Use `ASPIRE_CLI` to select a different Aspire CLI binary. Set `OMNY_ASPIRE_NO_BUILD=1` after an explicit build to reuse its outputs.

## Run the SharpFlare Worker locally

```sh
cd samples/Worker
dotnet build
npx wrangler d1 migrations apply DB --local
npx wrangler dev
```

Use the printed localhost URL with `/api/status` and `/api/visits`. POST a plain-text name to record a visit. The checked-in D1 ID is a placeholder for local development. The [SharpFlare SDK](https://github.com/sebastienros/SharpFlare) builds the Wrangler bundle under `build/worker`. Check the upstream NetWasm license before distributing this target.

## Platform and deployment

- [Platform design, contracts, and open decisions](docs/platform.md)
- [Pulumi deployment and artifact setup](docs/deployment.md)
