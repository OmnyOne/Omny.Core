# Platform design

## Software factory and portability

Omny.Core is a software factory for domain-focused applications, distinct from Omny.Brand. Infrastructure from code is a principle element of the factory: portable contracts and replaceable runtime adapters let application code focus on domain behavior. The target is the same core application code running in a single process with SQLite and in-process dependencies, or in a properly architected distributed system on AWS, Cloudflare, GCP, or Azure.

Hosts should be small and use convention-over-configuration defaults. Environment variables are the common host configuration contract; Aspire AppHosts add local resources, integrations, and environment references. C# and TypeScript AppHosts should compose equivalent logical stacks through Aspire Polyglot with similar, minimal configuration. Application and shared plugin implementations may be C# or TypeScript, and applications may mix both languages. Blazor is a frontend runtime only. C# plugins can target a C# backend or either frontend as NativeAOT WASM; TypeScript plugins target TypeScript/JavaScript backends and frontends. A TypeScript-to-WASM binding for Blazor is a future capability.

The current repository proves selected PostgreSQL, D1, AWS, Cloudflare, C#, and TypeScript paths. SQLite single-process execution and GCP/Azure deployment profiles are not yet implemented. Keep a capability map that records guarantees and deliberate differences for transactions, events, identity, cache, migrations, and observability across profiles.

## Application code and host adapters

`samples/Api` contains the visit-book API, event, and handler. Methods declare `[WebApi]` with a verb and path. Authorization defaults to required. `[OmnyEvent("visits.recorded.v1")]` declares an event contract, and `[EventHandler]` marks a method accepting that contract. The Roslyn generator emits a registration class for each declaring type. The host supplies the instance and calls its generated `Map` once at composition time. Servicing a request uses a typed delegate and source-generated JSON metadata.

The generator currently accepts top-level, non-generic types and accessible methods. An HTTP handler accepts `ApiRequest` and `CancellationToken` and returns `ValueTask<ApiResponse>`. Optional portable parameter attributes provide generated binding and OpenAPI metadata. An event handler accepts the marked event, optional delivery metadata, and a cancellation token. The generator supplies the stable event name and emits typed durable registration. A successful visit POST commits the visit and its outbox row atomically. The consumer processes the receipt asynchronously and deduplicates retries through a transactional inbox.

`Omny.Core.AspNet` adapts ASP.NET Core requests to `IHttpEndpoints`. `Omny.Core.SharpFlare` adapts SharpFlare requests through its router and translates responses to `CfResponse`. The portable contract currently covers text and JSON bodies, basic path parameters, query strings, and authorization. Advanced template constraints, multipart, streaming, and cancellation parity require more work. The previous reflection-based mapper and standalone router remain available for existing consumers and require a JIT for reflective delegate binding.

The TypeScript modules in `src/omny-typescript` provide explicit route and event declarations and Web-API-based request handling. The Node sample delegates tenant profile and scoped authorization checks to the C# backend. The Node sample supplies a host adapter and uses Aspire's `PORT` and `OMNY_DATABASE_URL`. The TypeScript sample demonstrates injected database configuration. The portable TypeScript sample event bus remains in-process. The C# durable envelope and SQS producer can serve as the contract for a future TypeScript outbox adapter.

## Local resources and readiness

`WithCSharpWebApplication` and `WithTypeScriptWebApplication` add HTTP resources. `WithGateway` materializes the SQL, cache, and routing model. Routes accept literal paths, prefix paths ending in `/*`, and one frontend fallback `/**`. Declare `/api` as well as `/api/*` when the prefix's bare path belongs to that API. The deployment manifest carries the same ordered declarations. Keep public paths lowercase while matching differences between YARP, CloudFront, and Cloudflare are investigated.

The Aspire YARP `stack-ready` resource waits for the frontend and backend resources. Its `/_omny/ready` route probes the main API. The ASP.NET Core API becomes healthy when it can open the primary database, query the migration ledger through the tenant configuration migration, and access the visits table. The sample also checks its Floci SQS queue. With cache options enabled, Aspire waits for Redis and exposes DynamoDB through the same Floci resource. The sample AppHosts also wait for a one-shot Floci Cognito bootstrap that creates a local user pool, code-flow client, and Alice/Bob test users before either API starts. The gateway and server-side hosts receive resource configuration through environment variables. The browser receives relative API paths so the origin remains the gateway or CDN.

| Setting | Meaning |
| --- | --- |
| `OMNY_POSTGRES_EXTERNAL` | Npgsql-format connection to an existing Postgres database. Set the database to `DbName`. |
| `OMNY_POSTGRES_ADMIN` | Optional connection to a maintenance database, typically `postgres`, with permission to create databases and run migrations. |
| `OMNY_POSTGRES_EXTERNAL_URL` | Equivalent PostgreSQL URL when registering a TypeScript host on an external server. Aspire replaces its database path with the resolved name. |
| `OMNY_TEST_RUN_ID` | GUID supplied by the test runner. The test name is `test_<DbName>_<32-character-guid>` under the per-run approach. |
| `OMNY_DATABASE` | Resolved Npgsql connection injected into C# hosts. Standalone C# hosts may also use `ConnectionStrings__omny-db`. |
| `OMNY_DATABASE_URL` | Resolved PostgreSQL URL for TypeScript, or a secret/binding lookup for a Worker that connects to PostgreSQL. |
| `OMNY_REDIS` | Redis URI when the local cache integration is enabled. |
| `AWS_ENDPOINT_URL` | Floci endpoint injected into backend resources by `WithFlociAws()`, with test credentials and a region. |
| `OMNY_DYNAMODB_ENDPOINT` | The same Floci endpoint when a cache option selects DynamoDB. |
| `OMNY_SQS_LOCAL_QUEUE_NAME` | The sample queue to create and poll in Floci during local development. |
| `OMNY_COGNITO_CONFIG_FILE` | AppHost-generated local pool issuer, app-client ID, and sample user subjects for local Cognito OIDC. |
| `OMNY_DEFAULT_OIDC_ISSUER` / `OMNY_DEFAULT_OIDC_AUDIENCE` | Default tenant trust set by Pulumi from its Cognito pool and public client; explicit tenant settings take precedence. |
| `OMNY_OIDC_CLIENT_ID` / `OMNY_OIDC_CALLBACK_URL` | Cognito public client and registered callback configured by Pulumi for the managed API. |

Floci data is disposable across AppHost runs. The deployed stack uses AWS SQS and Lambda as defined by Pulumi.

The external settings also accept Aspire’s `ConnectionStrings:omny-external`, `ConnectionStrings:omny-admin`, and `ConnectionStrings:omny-external-url` configuration keys. The managed Postgres resource creates the database. The same migration executable runs on a managed or external target. On an external server with an admin connection, it serializes creation across processes, creates the named DB if absent, and runs the scripts on it. Without the admin connection it expects the target database to exist and the target role to have migration rights. With separate admin and application users, the operator must grant database, schema, table, and ledger permissions through the site's role policy. External per-run databases require the admin connection. They stay on that server until an operator or CI retention policy removes them.

Migration files are lexically ordered. In PostgreSQL the runner executes pending SQL and migration ledger writes in one transaction under an advisory lock and verifies checksums of applied scripts. Put one-time startup SQL here when it can run transactionally. Treat an applied file as immutable. D1 uses Wrangler's migration ledger and the same compatible `001_visits.sql`.

## SQL and tenants

`Omny.Core.Sql.Abstractions` uses the `Omny.Core.Sql` namespace and defines parameterized commands, explicit row mapping, and tenant-aware execution. The sample compiles the same visit queries with SqlKata’s PostgreSQL and SQLite compilers using explicit columns and values. Its ASP.NET Core adapter uses Dapper.AOT for the fixed migration readiness query and Npgsql commands for parameterized SQL. That path avoids Dapper's reflective dynamic parameter and row mapping. The D1 adapter uses ordered SQLite bindings and ordinal mapping. Its host chooses the generated SQLite statements. SqlKata runs at development time so its reflective compilation stays outside the native hosts. An application can switch the compiler or statements when host composition changes, provided its query semantics and migration scripts are portable.

Regenerate the sample SQL after editing the declarations in the query compiler:

```sh
dotnet run --project samples/QueryCompiler -- samples/Api/VisitStatements.g.cs
```

Keep this slice on SqlKata and versioned SQL migrations. They keep SQL and mapping explicit and let PostgreSQL and D1 use separate execution adapters. EF Core remains a possible host-specific adapter for teams that need unit-of-work and LINQ. [EF Core NativeAOT and query precompilation](https://learn.microsoft.com/ef/core/performance/nativeaot-and-precompiled-queries) have constraints, and SharpFlare's default NetWasm compiler lacks the BCL surface used by EF Core.

The host registers a domain-to-tenant directory and an optional tenant database lookup. In the sample, `SampleTenantPlugin` maps domains to tennis tenants and PostgreSQL provides a generic fallback profile. `Omny__TenantDatabases__sample` can override the primary database. Both backend runtimes consume the same tenant profile contract. Unknown domains receive 404 on tenant-scoped routes. Every visits statement also binds the tenant ID because tenants can share a database. A missing per-tenant database override uses the primary connection. Tenant-specific databases must already be migrated.

`ITenantOidcProvider` resolves a tenant's trusted issuer and audience. The ASP.NET Core plugin fetches discovery metadata, validates signed bearer tokens, and refreshes signing metadata as needed. The sample reads `Omny__Oidc__<tenant>__Issuer` and `Omny__Oidc__<tenant>__Audience`. Pulumi supplies Cognito by default, and both Aspire AppHosts use Floci Cognito locally. ASP.NET Core exposes authorization-code/PKCE login and callback routes, stores opaque browser sessions in PostgreSQL, rotates provider and application credentials, and clears local/provider state during logout. The Worker adapter accepts a host-provided authorization delegate. The TypeScript host accepts an OIDC lookup and a verifier callback. Without a verifier/provider, protected routes return 401. The C# and TypeScript samples share PostgreSQL-backed browser sessions and can revoke all sessions for a subject within one tenant domain. Live AWS callback verification, hosted CI, claims policies, and provider-specific access-token rules remain open. The visit-book read and write endpoints are public for the local sample.

Hyperdrive supplies PostgreSQL connection metadata. `WorkerEndpoints.PostgresConnections` can resolve it or a Worker secret for the common tenant database abstraction. A supported PostgreSQL client or bridge is still needed to execute those commands from SharpFlare. The demonstrated Worker executes through its D1 binding.

## Decisions for later iterations

See the [roadmap and tenant customization pattern](roadmap.md) for the implemented scheduling example, proposed sequence, and open questions.

- **Events.** Extend the durable envelope to TypeScript publishers and consumers. Decide on fan-out across different Lambdas, event versioning, outbox retention, tracing of delivery latency, and a durable recovery process for D1.
- **Discovery.** Decide if generated modules should be auto-discovered by an AppHost/packaging manifest, and how manifest versioning should work for C# and TypeScript.
- **Tenants.** Choose onboarding, aliases, trusted proxy handling, protected host-level domain ownership, and row-level isolation. Define OIDC token and authorization policy, signing key rollover behavior, and per-tenant migration lifecycle for large fleets.
- **Databases.** Add a real PostgreSQL/Hyperdrive execution adapter for Workers, test alternate SqlKata dialects, and decide how to support nontransactional migrations, seeding, schema validation, and retention of test DBs.
- **Deployment.** Extend the current single API origin topology to multiple apps and shared domain routing. Decide where migrations run in release workflows and how to provision credentials, networking, cache backends, and logging. Define the promotion and rollback policy for Pages, Lambda, and Workers.
- **Compatibility.** Establish an AOT build and execution matrix across Lambda Linux, SharpFlare, and Blazor. Add contract tests for exact and prefix routing, path casing, forwarded tenant identity, body limits, and the production providers.

See the [SQL naming conventions](sql-schema.md) and [shared sessions and generated OpenAPI](auth-and-openapi.md).

The SQL outbox orchestration lives in `Omny.Core.Events.Sql`, with common parameterized statements in `SqlOutboxStatements`. PostgreSQL supplies a transaction-safe claim query using row locks and `SKIP LOCKED`. Recovery looks up source IDs with individual parameters rather than provider-specific array operators. A new database adapter must provide a claim operation with equivalent concurrency and transaction semantics before using the shared dispatcher. SqlKata compiles portable application queries ahead of time for the existing AOT hosts.
