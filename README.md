# Omny.Core

Omny is an infrastructure-from-code starter for C# and TypeScript. An Aspire AppHost describes applications, paths, databases, and optional caches. Application libraries declare handlers. Host projects select transport, SQL execution, tenant resolution, and authentication.

The visit-book sample has a Blazor WebAssembly frontend and a separate ASP.NET Core API host. The SharpFlare Worker uses the same API library through Cloudflare bindings with D1.

## Run the sample

Use a current .NET 10 SDK or .NET 11, Aspire CLI 13.6 or later, Node.js 24+, and Docker. Make sure the `aspire` on your PATH supports `start`, `wait`, and `stop`.

```sh
OMNY_GATEWAY_PORT=5080 aspire run --apphost samples/AppHost/Omny.Sample.AppHost.csproj
```

Open `http://localhost:5080`. Aspire starts PostgreSQL and Floci, runs the SQL migrations, and routes the frontend and the API through `stack-ready`. The sample sends outbox events through Floci SQS. The dashboard lists each resource and its logs. See the [sample AppHost](samples/AppHost/Program.cs).

```csharp
var stack = builder.AddOmnyApp()
    .WithFlociAws()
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

Set `OMNY_ENABLE_CACHES=1` to add Redis and expose DynamoDB through the same Floci instance. Set `OMNY_ENABLE_TYPESCRIPT=1` to add the Node sample at `/typescript/status`. Its response reports whether Aspire supplied the PostgreSQL URL.

## Test

```sh
dotnet build src/Omny.Core.slnx
dotnet run --project tests/Omny.Core.Routing.Tests --no-build
npm ci --prefix samples/TestOidc
npm ci --prefix samples/TypeScript
cd tests/e2e
npm ci
npx playwright install chromium
OMNY_ENABLE_TYPESCRIPT=1 npm test
```

The runner starts an isolated Aspire AppHost, waits for `stack-ready`, discovers the assigned URL, and stops the AppHost on completion. The local OIDC fixture signs in Alice and Bob with authorization code and PKCE. The visit-book sample verifies both the committed visit and its asynchronous outbox receipt.

Set `OMNY_VIDEO=all` to keep all browser recordings or `OMNY_VIDEO=failure` to keep failed recordings. Add `OMNY_DEMO=1` to create the annotated PNG and WebM alongside the test results. See [sample testing and packaging](docs/testing.md).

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

See the [platform roadmap](docs/roadmap.md) for tenant customization, planned work, and open decisions.
