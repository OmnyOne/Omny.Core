# Omny platform architecture and roadmap

This document is a self-contained architectural handoff for planning future changes to Omny. It describes the intended platform, current repository shape, runtime contracts, integrations, implementation status, and decisions that remain open. Treat the source tree as the implementation authority when this document and code disagree; update this document whenever a structural decision changes.

## Purpose and design goals

Omny.Core is a software factory for building domain-focused applications. Infrastructure from code is one principle element: the platform supplies portable application contracts, host adapters, integrations, generators, and deployment conventions so application code describes domain behavior rather than how or where it runs. This is distinct from Omny.Brand.

The target is one application codebase that can run in a single process with SQLite and other in-process dependencies for development or small deployments, then run as a properly architected distributed system on AWS, Cloudflare, GCP, or Azure without changing core application code. Provider-specific adapters and operational topology may differ; the application contract should not. Hosts such as ASP.NET Core APIs and event consumers should stay minimal, with convention-over-configuration defaults driven by environment variables and composed by Aspire AppHosts.

Applications and AppHosts may be authored in C# or TypeScript, or combine both. Aspire's Polyglot support should let C# and TypeScript AppHosts express equivalent logical stacks with small, similar configuration, primarily by adding integrations and wiring their outputs. Shared plugins should also be possible in either language. C# plugins can run in C# backends and, when built as NativeAOT WASM, either frontend. TypeScript plugins run in TypeScript/JavaScript backends and frontends; a future WASM binding library may register them for Blazor WebAssembly. Blazor is supported as a frontend only: Omny.Core does not support Blazor as a backend. Keep reusable libraries composable so another factory can build on them with different platform goals.

The desired application code is small and declarative:

- API libraries declare routes and their request parameters. A host maps those declarations without each app implementing HTTP transport details.
- Event libraries declare event contracts and handlers. A transaction writes business data and an outbox record together. The runtime publishes the outbox to a transport and starts the matching handler.
- Tenant plugins describe version-controlled domain ownership, tenant type/subtype, time zone, OIDC, feature policies, and role grants. Optional database configuration supplies fallback tenant metadata or editable policy.
- AppHosts are the primary local configuration surface. They pass runtime configuration into ASP.NET Core, SharpFlare Workers, TypeScript servers, and frontends through environment references.
- A single-process profile using SQLite and in-process services is a first-class execution target, not a separate application implementation. The same core application code should work on ASP.NET Core and distributed AWS, Cloudflare, GCP, and Azure topologies through adapters and host composition.
- Hosts should use convention-over-configuration defaults and standard environment variables. AppHosts should mostly compose Aspire integrations and expose resource outputs, not reproduce infrastructure implementation in application-specific code.
- C# and TypeScript AppHosts should support equivalent logical composition through Aspire Polyglot, and applications may mix C# and TypeScript services. Shared plugin contracts should support C# and TypeScript implementations with the runtime capabilities described above.
- Blazor is a supported frontend target, including a future C# plugin path through NativeAOT WASM. Blazor backend hosting is explicitly outside the platform's current goals.
- Keep libraries layered and composable so a different software factory can reuse them without inheriting every Omny.Core opinion.
- C# libraries and hosts should support NativeAOT. TypeScript packages should be publishable to npm. Initially, adopters clone this repository and pin an upstream commit in their own branch or fork.

## Repository map

### Shared C# libraries

| Project | Responsibility and boundary |
| --- | --- |
| `src/Omny.Core.Web.Abstractions` | Portable HTTP request/response types, method and endpoint interfaces, parameter metadata, tenant route helpers, and the public tenant profile route. No ASP.NET Core dependency. |
| `src/Omny.Core` | Cross-host API mapping extensions over the portable web contracts. |
| `src/Omny.Core.Generators` | Roslyn incremental generator for `[WebApi]` route maps, event subscriptions, and named event contract constants. Generated code uses portable abstractions and avoids runtime reflection. |
| `src/Omny.Core.Tenancy` | Tenant profiles, domain ownership, plugin and database resolution, tenant-scoped policy resolution, role/permission evaluation, time-zone helpers, OIDC/session contracts, and framework-neutral abstractions. |
| `src/Omny.Core.Sql.Abstractions` | Tenant-aware `ISql`, `ITransactionalSql`, `SqlStatement`, and parameter/row contracts. Intended to hide provider-specific drivers and SQL connection ownership from application code. |
| `src/Omny.Core.Sql.Dapper` | PostgreSQL Dapper implementation plus PostgreSQL tenant and browser-session configuration adapters. Dapper.AOT is enabled for compile-time SQL mapping. The implementation is designed so another adapter can implement `ISql` for D1/Hyperdrive. |
| `src/Omny.Core.Events.Abstractions` | Event envelopes, event contracts/handler attributes, in-process dispatch contracts, and durable delivery types. |
| `src/Omny.Core.Events.Sql` | SQL-backed outbox orchestration over `ITransactionalSql` and generic statement abstractions. |
| `src/Omny.Core.Events.Postgres` | PostgreSQL outbox statement implementation, including `FOR UPDATE SKIP LOCKED`. This is the remaining provider-specific event project; the intended boundary is for it to own only irreducible SQL dialect behavior. |
| `src/Omny.Core.Events.Sqs` | AWS SQS transport and Lambda outbox recovery signal parsing. |
| `src/Omny.Core.AspNet` | ASP.NET Core endpoint adapter, authentication/session middleware, request identity, and mapping of portable endpoint metadata into ASP.NET Core/OpenAPI. |
| `src/Omny.Core.AspNet.Hosting` | New high-level ASP.NET Core host composition package. `AddOmnyAspNetCore` provides default DI registrations/configuration; its callback exposes `IServiceCollection` for overrides. `UseOmnyAspNetCore` wires middleware, sessions, readiness, and endpoint mapping. It contains shared local outbox and Floci adapters. |
| `src/Omny.Core.SharpFlare` | SharpFlare endpoint adapter and D1 `ISql` implementation. `OmnyWorker.RunAsync` provides a small per-request composition point shared by Worker entrypoints. |
| `src/Omny.Core.Telemetry` | OpenTelemetry registration, ASP.NET Core and HTTP instrumentation, OTLP exporter, sampling configuration, and tracing helpers for event flow. |
| `src/Omny.Core.Aspire` | Aspire composition facade: applications and route patterns, PostgreSQL/migrations, Floci, optional cache resources, telemetry settings, gateway construction, and route manifest export. |
| `src/Omny.Core.Postgres` | Small migration runner executable. It can create the target DB through an admin connection and runs supplied SQL scripts. Aspire and deployment use it for app startup/release migrations. |
| `src/Omny.Core.Routing` | Reusable route-tree/template logic and independent route tests. |

### Shared TypeScript and sample projects

| Path | Purpose |
| --- | --- |
| `src/omny-typescript` | npm library with tenant scope resolution, API dispatch, time-zone helpers, browser session contracts, and unit tests. It should remain interoperable with C# tenant/profile/token/database contracts. |
| `samples/Api` | Application library for visit and scheduling APIs, SQL statements, event contract/handler registration, and migrations. It is intentionally referenced by multiple hosts. |
| `samples/ApiHost` | ASP.NET Core executable for the sample. It references the shared hosting package and the sample API library. `Program.cs` should stay as composition glue. `SampleConfiguration.cs` and `SampleTenantPlugin.cs` contain sample-specific definitions. |
| `samples/Worker` | SharpFlare Worker/WebAssembly executable. It references the same API library as ASP.NET Core and uses D1 through `Omny.Core.SharpFlare`. |
| `samples/EventHost` | AWS Lambda SQS/recovery executable. It uses Lambda Runtime Support, source-generated JSON serialization, shared durable event types, PostgreSQL, and SQS. |
| `samples/AppHost` | C# Aspire AppHost. It composes Blazor or React, ASP.NET Core, optional TypeScript API, PostgreSQL, migrations, Floci, optional Redis/DynamoDB emulation, test OIDC, telemetry, and YARP. |
| `samples/TypeScriptAppHost` | TypeScript Aspire AppHost intended to compose equivalent resources and mixed-language routes. |
| `samples/Blazor`, `samples/React`, `samples/Pwa` | Blazor WebAssembly and React frontend implementations, tenant-specific dynamically imported modules, PWA output and shared service-worker/build behavior. Blazor is frontend-only in this platform. |
| `samples/TypeScript` | Node API example that uses C# tenant profile API and demonstrates shared sessions, permissions, and tracing. |
| `samples/TestOidc` | Local OIDC test issuer used by Aspire and Playwright to sign in as multiple subjects. |
| `tests/e2e` | TypeScript Playwright harness, AppHost lifecycle, shared OIDC and demo helpers, video configuration, and tests across both frontends and API implementations. |
| `deploy` | Pulumi TypeScript deployment definitions and helper scripts for AWS/Cloudflare targets, route manifest, S3-backed Pulumi state, CloudFront routing, Pages, Lambda, D1, and Worker integration. |
| `.github/workflows/tests.yml` | Parallel CI jobs for library checks and sample suites. Hosted GitHub execution has not yet been verified. |

## Dependency and integration choices

| Library/tool | Current use | Why / boundary to preserve |
| --- | --- | --- |
| .NET 10 and C# | Shared libraries, ASP.NET Core, Blazor, Lambda, AppHost | Common compile target for current C# examples. Aspire is currently pinned to 17.0.2. Keep application contracts free of ASP.NET-specific types. |
| Roslyn source generators | API/event declaration mapping and event contract constants | Generates direct calls and route registration for AOT. C# libraries should not need ASP.NET Core at compile time. Extend with diagnostics and collision checks before relying on generated scoped routes. |
| ASP.NET Core | Web host and OpenAPI document generation | Host adapter only. OpenAPI attributes should stay portable; ASP.NET mapping should translate optional parameter metadata into `Microsoft.AspNetCore.OpenApi` metadata. |
| SharpFlare + NetWasm | C# Worker compiled to WebAssembly and hosted by Wrangler | Enables the shared C# API library to run in a Cloudflare Worker. Worker startup must avoid APIs unavailable to WebAssembly and keep AOT behavior verifiable. |
| Dapper + Dapper.AOT | Current PostgreSQL `ISql` implementation | Gives direct SQL and compile-time mapping without EF's model/runtime pipeline. Preserve provider neutrality above `ISql`; do not leak Npgsql objects into application APIs. |
| Npgsql | PostgreSQL driver and migration runner | Used in the PostgreSQL adapter and startup migrations. Tenant-specific connection lookup belongs in the host/adapter boundary. |
| SqlKata | Currently a sample query compiler/experiment, not the central `ISql` contract | Keep or remove only after deciding if its dialect/query builder is worth sharing. It does not by itself remove provider-specific execution behavior. |
| PostgreSQL / SQLite/D1 | The current Aspire sample uses PostgreSQL; the Worker sample uses D1. SQLite is the planned single-process profile. | Schema uses plural lowercase `snake_case`. Avoid arrays or dialect assumptions in common data contracts when normalized tables or generic SQL can express the behavior. |
| Aspire 17.0.2 | AppHost composition, health/resource graph, PostgreSQL and YARP integrations | Keep AppHost as the normal local configuration surface. Version policy is update to latest stable and verify both AppHost forms. |
| YARP | Local route gateway managed through Aspire | Route specificity sends nested paths such as `/api/sample/*` to TypeScript and broader `/api/*` to C#. Do not hand-build a second gateway. |
| Floci | Local AWS service emulation through Aspire | Supplies local SQS (and optionally DynamoDB) so outbox and routing flows can be exercised without AWS. |
| AWS SQS / Lambda / CloudWatch / X-Ray | Production async delivery and recovery | Outbox sends to SQS; handler Lambdas can be mapped by event type; CloudWatch log recovery retries committed pending messages; OpenTelemetry sample spans export to X-Ray via ADOT. |
| Cloudflare Pages / Workers / D1 / Hyperdrive | Frontend and optional all-Cloudflare API/database path | Pages handles static app and cache behavior; SharpFlare Worker handles C# APIs; D1 is SQLite-like; Hyperdrive may expose PostgreSQL. Durable outbox and tenant SQL behavior still need parity. |
| TypeScript / Node / npm | TS API, AppHost, frontend, Playwright, shared package | TypeScript is the required browser test language across C# and TS applications. Keep TS and C# contracts equivalent for domain, auth, events, routing, and schema. |
| Playwright | E2E, screenshot/video demo capture | Tests should start/use Aspire and wait for one `stack-ready` resource that implies DB and app health. Video capture can be all cases or failures only. Reuse test scenarios for annotated demos. |
| Pulumi | Cloud deployment | Defaults to S3 state, Pages for UI, Lambda for API, CloudFront for consistent route forwarding with caching disabled. Cloudflare-only and multi-origin topology are incomplete. |

### EF Core decision

EF Core is not currently the chosen persistence abstraction. The platform uses direct SQL because the target hosts need a small, explicit, AOT-friendly execution surface across PostgreSQL, SQLite/D1, and potentially Hyperdrive. `ISql` plus typed `SqlStatement` and `ITransactionalSql` currently play the Dapper-like abstraction role; `Omny.Core.Sql.Dapper` is the PostgreSQL executor. EF Core remains a possible provider-specific implementation if a real use case needs migrations/change tracking, but its provider support, generated/runtime model behavior, AOT constraints, and D1 parity must be evaluated before adding it. The current migration project is plain SQL and should remain host-neutral.

## Runtime architecture

### Software factory and portability profiles

The product boundary is the domain application contract plus a set of replaceable runtime capabilities. A host profile chooses implementations for persistence, event delivery, cache, identity, telemetry, scheduling, and process topology. Moving from local single-process execution to a distributed cloud deployment should replace those implementations and deployment wiring, not require edits to domain handlers or application APIs. This is an architectural target that needs explicit parity criteria; the current sample proves only selected paths.

Define at least two supported profiles:

| Profile | Intended shape | Key proof |
| --- | --- | --- |
| Single-process | One application process, SQLite, in-process event dispatch and other local/in-process services; suitable for development, tests, and compact deployments. | Start the app with default local conventions and run the same domain scenarios without a separate infrastructure stack. |
| Distributed | Separate API/event/worker processes and managed data, messaging, cache, identity, and telemetry services, using the target cloud's normal architecture. | Deploy the same application package and pass the same domain contract scenarios on AWS, Cloudflare, GCP, and Azure as each adapter becomes supported. |

The transition boundary must cover transaction semantics, event durability and delivery, tenant isolation, identity, configuration, observability, readiness, migrations, and failure behavior. SQLite is a local execution choice; it does not imply that every distributed provider has identical operational semantics. Make unavoidable differences visible as capability contracts and validation errors rather than silent behavior changes.

### AppHost and route ownership

An AppHost adds application resources with names, patterns, frontend flags, environment values/references, database and migration settings, cache settings, and telemetry sampling. `OmnyApp` should provision local resources, configure references and wait conditions, and export an ordered route manifest. It should not contain application business handlers.

The C# sample's local graph is roughly:

```text
Browser -> Aspire YARP gateway (`stack-ready`)
            ├── UI: Blazor or React, `/**`
            ├── C# API: ASP.NET Core, `/api/*`, `/auth/*`
            └── TypeScript API: Node, `/api/sample/*`, `/typescript/*`

PostgreSQL -> migration executable -> C# API and TypeScript API
Floci SQS <- C# API transactional outbox -> local SQS consumer
Test OIDC -> browser session login and API token validation
OTLP -> Aspire dashboard
```

The nested route is more specific and wins. The YARP gateway's `stack-ready` endpoint is the single test-facing readiness resource. It waits on app health; the C# API readiness route checks its migration marker, a configured SQL check, and Floci queue health when present. Keep readiness truthful: a test should not begin merely because a port is open.

Both C# and TypeScript AppHosts should configure the same logical stack and share route manifest semantics. Aspire Polyglot should make equivalent composition concise in both languages. Prefer reusable integration/resource composition and environment references over custom infrastructure code in each AppHost. Production Pulumi currently consumes the C# AppHost route export and supports fewer origins than local Aspire; this gap is tracked below.

### API declaration and hosts

Application API libraries expose methods decorated with `WebApiAttribute` and optional parameter attributes. `Omny.Core.Generators` validates signatures at compile time and emits `IHttpEndpoints` maps. `WebApiAttribute` carries method, route, authorization requirement, and optional OpenAPI title/description/operation ID. Parameter bindings should carry optional name, description, requiredness, and source-generated JSON metadata without referencing ASP.NET Core.

`IHttpEndpoints`, `ApiRequest`, `ApiResponse`, and `ApiHandler` form the portable boundary. ASP.NET Core adapts requests, credentials, HTTP methods, and OpenAPI metadata; SharpFlare adapts `CfRequest`/`CfResponse` to the same endpoint contract. The same compiled sample API library is used by both.

ASP.NET Core setup is centralized in `Omny.Core.AspNet.Hosting`: call `builder.AddOmnyAspNetCore(omny => { ... })` immediately after builder creation, register sample/app services through DI, build the app, call `UseOmnyAspNetCore()`, and then map application endpoints. Options contain host-level readiness/OpenAPI/service-name settings and expose `IServiceCollection`. `TryAdd*` registrations let an application supply replacement defaults in the callback. ASP.NET Core hosts should not carry references to every low-level Omny implementation package.

The Worker has no ASP.NET builder. `OmnyWorker.RunAsync` supplies the request router and request ID, and the Worker maps its app endpoints through portable abstractions. Worker-specific bindings, such as D1, remain in the entrypoint/host adapter. TypeScript and EventHost should have comparable small composition helpers where that reduces app-specific wiring. The intended steady state is a minimal ASP.NET API host or event host whose defaults are selected from environment variables and whose AppHost supplies local resource references and overrides.

### Plugin portability

Plugins package reusable behavior and domain extension points; they should not be coupled to one host or UI framework unless their capability explicitly requires it. C# plugins target C# backends directly and may target either frontend through NativeAOT WASM. TypeScript plugins target TypeScript/JavaScript backends and frontends. A future TypeScript-to-WASM binding library may register those plugins for Blazor WebAssembly. Keep plugin metadata, capability identifiers, lifecycle, and cross-language data contracts portable, while allowing runtime-specific implementations behind adapters. Do not imply that the future TS-to-WASM bridge or general plugin packaging is implemented today.

### Tenant identity, plugins, policy, and access

The request host/domain resolves to a domain binding, stable tenant ID, owner identity, profile, optional type/subtype, and optional IANA time zone. Domain aliases share tenant identity. Keep that stable ID as the key for authentication, database selection, events, and tenant-scoped rules.

Definitions and executable behavior should be code-first through host-registered plugins for version control. When a code definition is missing, a tenant/configuration database may provide turn-key fallback. Tenant existence, domain mapping, and subtype assignment need to be independently overridable through plugin and database. A failure to query a configured fallback should not silently masquerade as “tenant not found.” Future DB provisioning must verify domain ownership and distinguish plugin-owned from editable values.

Resolve a policy or handler independently by specificity:

1. `tenant/<tenant-id>`
2. `subtype/<tenant-type>/<subtype>`
3. `type/<tenant-type>`
4. `default`

The first scope that provides a value wins. A code registration wins over database config at the same scope. Each value is currently a complete policy rather than a partial object merge. Capability IDs are preferable when DB settings select executable behavior: validate a DB value against a host-registered capability rather than dynamically loading arbitrary code. The same scope order is intended for route handler selection and generic scheduling rules, with tenant-specific rules overriding seasonal/all-year tenant subtype behavior and generic policy.

Authorization is tenant-scoped RBAC. Every tenant has an implicit `admin` role passing all tenant permission checks. A domain owner receives the owner/admin grant on that domain, subject to the tenant's OIDC validation. Other role and permission assignments may come from plugins or the DB. Available permissions are defined by tenant type/subtype. Routes explicitly request permission keys and host authorization runs before the protected operation. Type/subtype/plugin selection alone must never grant access.

Tenant timezone is optional. If configured, business calendar resources are interpreted in that zone; persist instants in UTC and convert at boundaries. Browser clients obtain public tenant data from same-origin `GET /api/tenant`. It exposes tenant ID, type, subtype, time zone, and allowlisted frontend module ID with `Cache-Control: no-store`, never ownership or secrets.

### Authentication and browser sessions

C# and TypeScript must trust compatible OIDC issuers/audiences and use the same PostgreSQL session schema and token interpretation. Browser sessions use secure, domain-bound cookies that rotate/refresh. Unsafe requests require exact same-origin checks and a CSRF header/token. OIDC configuration is tenant-specific and supplied through plugin or deployment config. The sample issuer supports multiple test subjects so Playwright can test owner/admin/user differences. Production sign-in/logout, provider compatibility, and session revocation propagation remain incomplete.

### SQL, migrations, and tenant databases

Portable application code receives `ISql`/`ITransactionalSql` and passes tenant identity plus parameterized statement. The local profile should provide SQLite and single-process transaction/event adapters with no application-code fork. Distributed hosts resolve managed database and messaging integrations from environment variables and AppHost references. PostgreSQL/Dapper.AOT and Cloudflare D1 are current examples; AWS, GCP, and Azure adapters and provider-specific production topologies remain to be designed and implemented. Keep naming `snake_case`, plural tables, and equivalent migrations in C# and TypeScript; leave configurability for a future naming policy.

`src/Omny.Core.Postgres` applies SQL migration files and can create a database when given admin credentials. Aspire normally provisions PostgreSQL and passes the connection; an existing server can be configured later if the integration supports create-database and migration behavior equivalently. The samples have PostgreSQL migrations for visits, outbox, scheduling, tenants, browser sessions, and cleanup; the Worker carries its D1 migration subset. Schema drift between copies should be eliminated or mechanically checked.

Avoid PostgreSQL-only data structures where a normalized schema or generic interface suffices. `Events.Postgres` still owns PostgreSQL row-claim SQL because `SKIP LOCKED` is dialect-specific. Evaluate whether generic row-claim orchestration can move to `Events.Sql`, leaving only the claim statement in a dialect provider. Do not delete a provider-specific implementation until transactional concurrency and recovery tests still pass.

### Transactional outbox and async events

An application transaction writes its domain row and durable outbox envelope in one database transaction. A commit makes both visible. Outbox dispatch claims pending envelopes, sends them, and marks delivery in transactional SQL. Delivery is at least once: a crash after publish but before marking sent can redeliver. Consumer inbox/deduplication keys are persisted in the same transaction as handler effects. Non-database side effects still require idempotency.

The default event topology is one event-handler Lambda receiving all events. App configuration may map named event types to multiple handler Lambdas/queues; a given event maps to one consumer destination and handlers inside a consumer can fan out transactionally. SQS uses partial-batch failure reports, retries, and dead-letter queues. API Lambda flushes request-produced events after request handling. Source ID is the request ID locally and Lambda invocation/event ID in AWS according to runtime context. Handler Lambda flushes follow-up events after a batch.

Failures to flush or handle events log explicit structured messages with source IDs. CloudWatch log subscriptions call a recovery Lambda for marker lines and invocation failure reports; a scheduled sweep covers missed signals. Recovery queries committed pending rows for affected source IDs and retries. Verify free allowance assumptions, log retention/cost, retry bounds, and alert completeness in an actual AWS account. Floci emulates the local SQS path. D1 currently writes an outbox and processes a sample receipt locally but lacks durable equivalent recovery/consumer semantics.

### Observability

AppHost configures an OpenTelemetry sampling rate (default `0.1` in the sample) and forwards it through environment variables to C#, Node, and deployment. Local traces export to Aspire OTLP. Trace context is stored in durable event envelopes for correlation. AWS Lambda uses an ADOT collector extension and X-Ray exporter by default. Configure the same sampling decision and propagation semantics across request, outbox, SQS, and TypeScript services. Worker Cloudflare telemetry is separate and needs parity work.

### Frontend modules and PWA

Blazor and React are SPAs and PWA outputs. Each loads the public tenant profile and maps its `frontendModule` ID through a build-time allowlist to a lazy dynamic import. Tenant custom UI can be packaged with the application/plugin in either language, and module version URLs should be content hashed. Plugin configuration must never become an unvalidated import path. The module contract should be language/frontend-specific at mount time while tenant metadata remains shared across C# and TypeScript.

Pages handles static asset caching and module invalidation. CloudFront uses CachingDisabled for UI and API to simplify expiry. The app shell/release marker/service worker revalidate; hashed modules can be cached immutably. Future work must define cache invalidation across deploy/rollback, offline behavior, retained old assets, and module version compatibility.

### Cloud deployment

Pulumi reads environment configuration and (currently) an exported C# AppHost route manifest. The implemented deployment sample currently targets Cloudflare Pages plus AWS Lambda/SQS/CloudFront. This is one adapter profile, not the product's cloud boundary. The factory target includes properly architected AWS, Cloudflare, GCP, and Azure profiles, using each provider's appropriate compute, data, event, networking, identity, and telemetry services. AppHost integration composition and environment contracts should remain the source of local conventions, with deployment adapters consuming an equivalent application/resource model.

An optional Cloudflare-only topology should run APIs in Workers, use D1 or Hyperdrive, and route through Cloudflare. It is not at the same completeness as local Aspire/AWS. GCP and Azure deployment adapters, production multi-API origin support, and equivalent route manifest generation from TypeScript AppHost remain unfinished. Live deployment has not been performed for the sample.

## Current implementation status

### Implemented and exercised

- C# and TypeScript tenant scope resolution, type/subtype customization sample, domain aliases, optional timezone metadata, and public profile contract.
- C# API generator for annotated routes, event handlers, and event names; portable API abstractions and ASP.NET Core OpenAPI document generation.
- ASP.NET Core API host separated from the sample API library, and SharpFlare Worker using the same sample API library.
- PostgreSQL/Dapper.AOT SQL implementation, SQL migrations, transactional PostgreSQL outbox, SQS/Floci local path, Lambda event host/recovery path, and test run isolation.
- Tenant-scoped access checks and domain owner/admin behavior in the sample; shared browser sessions exercised across C# and TypeScript.
- C# Aspire AppHost, TypeScript AppHost, Aspire YARP routing, Floci, test OIDC, Playwright video/demo helpers, Blazor and React PWA sample paths.
- New `Omny.Core.AspNet.Hosting` composition package. Sample `ApiHost/Program.cs` now uses `AddOmnyAspNetCore` and `UseOmnyAspNetCore`; common PostgreSQL session/tenant adapters, outbox transports/pump and tenant profile endpoint moved into shared libraries. Sample business services/plugins remain in the sample library/host.
- `OmnyWorker.RunAsync` removes router/request-ID construction boilerplate from SharpFlare entrypoints.
- The recent local verification for this refactor: solution build succeeded with zero warnings/errors; Aspire/Playwright passed 14 tests with 1 intentionally skipped; SharpFlare Worker D1 smoke passed.

### Not done or not proven

- NativeAOT publish for the new shared ASP.NET host was attempted locally but did not finish; NuGet vulnerability metadata could not reach `api.nuget.org`, and the native publish stalled before emitting a publish artifact. The successful ordinary solution build does not prove AOT compatibility.
- GitHub-hosted Actions have not been verified. No live AWS/Cloudflare deploy or production OIDC sign-in has been exercised.
- TypeScript and EventHost still have more entrypoint-specific wiring than ASP.NET Core; no universal cross-language DI plugin container exists by design.
- D1 transactional outbox recovery, multi-consumer event routing parity, Hyperdrive, existing-database setup, robust migration fleet coordination, and multi-origin Pulumi routes remain incomplete.
- Database fallback provisioning/admin UI, domain verification, policy audit/versioning, tenant role management, and ownership transfer remain future work.
- Plugin module release/version invalidation and cross-frontend plugin packaging remain design-level contracts with sample implementations only.

## Roadmap and recommended sequencing

### Planning implications of the software-factory direction

Use these questions to drive the next architecture pass before expanding provider-specific features:

1. **Define the application portability contract.** Inventory the capabilities domain code may depend on (transactions, events, timers, cache, files, identity, tenant context, configuration, telemetry). For each, define the portable interface, supported guarantees, and what happens when a host lacks a capability.
2. **Specify the single-process profile.** Choose SQLite provider and migration behavior, process-local event semantics, cache/session behavior, and startup defaults. Decide which guarantees intentionally differ from durable distributed delivery and how an application opts into stronger guarantees.
3. **Make configuration a host contract.** Define canonical environment variable names, precedence between defaults/environment/AppHost/secrets, validation, and generated/documented configuration metadata. Keep host entrypoints small and ensure hosts can run outside Aspire with the same conventions.
4. **Establish AppHost parity.** Identify the logical resource model shared by C# and TypeScript AppHosts, determine how Aspire Polyglot integrations and environment references are represented, and specify route/resource manifest versioning so deployment adapters can consume either AppHost's output.
5. **Map cloud profiles by capability.** For AWS, Cloudflare, GCP, and Azure, map each portable capability to a recommended service topology, transaction and delivery guarantees, operational requirements, cost surface, and unsupported combinations. Avoid promising provider parity where semantics differ.
6. **Specify plugins across language/runtime boundaries.** Define plugin identity, versioning, metadata, lifecycle, capability registration, serialization boundary, security/trust model, and compatibility policy. Separate implemented C# NativeAOT WASM and TypeScript plugin targets from the future TypeScript-to-WASM bridge for Blazor WebAssembly.
7. **Set the frontend boundary.** Treat Blazor as a frontend runtime. Keep backend abstractions independent of Blazor and specify how C# WASM and TypeScript plugins are surfaced in Blazor and React without runtime-specific imports in tenant configuration.
8. **Preserve composability.** Classify packages as platform-neutral contracts, Omny opinionated defaults, or provider adapters. Define extension points and dependency direction so a derived factory can reuse libraries without adopting Omny's host, cloud, or product policies wholesale.

The handoff should be revised after these choices. Track the proofs separately: same domain scenarios on single-process SQLite and distributed hosts; C#/TypeScript AppHost equivalence; minimal host startup via conventions; and plugin execution in each supported backend/frontend runtime.

### Priority 0: stabilize shared composition and contracts

1. Define and implement the single-process SQLite profile, including portable capability contracts and deliberate delivery/transaction limits. Run existing domain scenarios unchanged against it.
2. Complete NativeAOT publish and run the published ASP.NET host. Remove reflection-based DI or serialization paths that fail trimming; add explicit factories/source-generated metadata where needed.
3. Add convention-driven host composition for ASP.NET Core and event hosts, with canonical environment configuration and minimal entrypoints. Evaluate analogous TypeScript composition helpers.
4. Establish C#/TypeScript Aspire Polyglot parity around integrations, environment references, routes, and resource manifests. Ensure either AppHost can compose mixed C#/TypeScript applications with similarly small configuration.
5. Add host-composition and cross-profile contract verification. Verify schema/migration behavior and that application/domain code needs no conditional provider paths.
6. Run all CI jobs on GitHub-hosted Ubuntu 26.04 and maintain the current Aspire stable-version policy.

### Priority 1: tenant plugins and access

1. Specify tenant definition precedence, fallback database behavior, cache/refresh semantics, validation, and failure behavior for tenant/domain/subtype lookups.
2. Define versioned capability IDs and plugin interfaces for policies, routes, roles, permissions, OIDC and frontend modules. Prefer explicit DI registration and generated/direct dispatch for AOT.
3. Add safe database-backed tenant/domain provisioning, domain ownership verification, owner transfer, role and permission management, audit history, and rollback.
4. Define language-neutral plugin metadata and capability contracts; implement C# and TypeScript plugin consumption in their supported backend/frontend runtimes. Track the TS-to-WASM bridge for Blazor as a future item.
5. Add policies that are editable through typed DB config and behavior that stays in compiled plugins. Test specificity: tenant > subtype > type > default; code > DB at equal scope.
6. Add tenant timezone and DST tests for scheduling, resource calendars, UI formatting, and timezone changes.

### Priority 2: portable SQL and event infrastructure

1. Review `ISql`, parameter types, transaction scope, cancellation, result mapping, and connection ownership for SQLite, PostgreSQL, D1, and Hyperdrive; include the capability guarantees required by GCP and Azure adapters.
2. Reduce dialect-specific SQL. Keep provider details in adapters; replace arrays with normalized/join tables or generic queries where that preserves semantics. Decide whether to retain SqlKata as a query-building API or drop it in favor of `SqlStatement`.
3. Split generic outbox claim/dispatch policy from PostgreSQL claim SQL; test concurrency and failure handling against each supported backend.
4. Implement D1 durable claims, retry/backoff, deduplication, consumer, and recovery behavior that is equivalent enough to the PostgreSQL/SQS contract.
5. Add configurable event-type-to-Lambda/queue mapping in AppHost/deployment and verify one-default-handler behavior, partial failure, DLQ, log-trigger recovery, and scheduled sweep.
6. Verify AWS free-tier/cost assumptions with current AWS rules before declaring the recovery path cost-free.

### Priority 3: API, auth, and frontend plugins

1. Expand generated route metadata and analyzer diagnostics for collision, unsupported parameter, authorization and OpenAPI metadata cases. Keep ASP.NET Core out of API libraries.
2. Decide generated OpenAPI artifact/client generation and whether TypeScript API metadata must match C#.
3. Complete production OIDC sign-in/out, cookie refresh/rotation, CSRF protections, issuer logout, revocation, and cross-language token compatibility.
4. Formalize frontend plugin interface for Blazor and React, dynamic import allowlists, asset release hash, cache headers, stale tab and rollback behavior. Tests must cover unknown plugin IDs and old/new cache interaction.
5. Keep the TypeScript Playwright harness as the required test system for every host and reuse scenario helpers for annotated screenshot/video demos.

### Priority 4: infrastructure and publishing

1. Make both AppHosts export the same route/resource manifest contract and enable a mixed C#/TypeScript API deployment with nested route precedence.
2. Expand Pulumi to multiple API origins and enforce CloudFront/Cloudflare route parity, disabled CloudFront caching, origin-secret protection, and environment-specific deployment rules.
3. Finish pre-existing PostgreSQL server support: DB creation where permitted, scripts/migrations, connection validation, readiness, isolation naming and rollback.
4. Decide how PostgreSQL, D1, Hyperdrive, Redis, DynamoDB and other integrations are selected and provisioned from C# or TypeScript AppHosts.
5. Publish NuGet/npm packages (or GitHub artifacts initially), define compatibility/version policy, and test consumers using pinned source/artifact refs. Verify clean install and NativeAOT/SharpFlare packaging.
6. Perform staged AWS/Cloudflare deployment, production smoke tests, recovery drill, observability verification, rollback and cost review.
7. Add GCP and Azure profiles after the capability map and single-process contract are stable; verify each against unchanged domain scenarios and each provider's intended distributed architecture.

## Open questions for the next planner

### Platform composition

- Should the host extension be one aggregate `AddOmnyAspNetCore` package or split into optional auth, SQL, events, telemetry, and OpenAPI packages? How should optional dependencies and minimal Worker references be expressed?
- Which options are AppHost-owned environment config, host code defaults, or per-tenant plugin settings? Which keys are public stable contract and how are they versioned?
- How should C#, TypeScript, and Pulumi share the ordered route manifest and validate overlapping route patterns across different hosts?
- Does TypeScript need an Omny host abstraction comparable to `IHttpEndpoints`, or is a thin Node adapter enough? Should the EventHost share composition helpers while keeping Lambda-specific bootstrap/serializer code?
- What canonical environment variable contract and precedence makes a host usable with convention defaults both inside and outside Aspire?
- What common resource/integration model and manifest version let C# and TypeScript AppHosts compose equivalent mixed-language applications through Aspire Polyglot?
- Which packages are portable primitives, Omny opinions, and provider adapters, and what dependency rules let a different software factory reuse them?

### Data and events

- Which exact SQL operations can all supported providers implement without dialect escape hatches? Is an `ISql` statement-based abstraction enough, or does it need named query/transaction helpers?
- Can PostgreSQL arrays be removed entirely through relation tables or generic serialized columns? Which current schema/query behavior depends on arrays?
- Should SqlKata be the query authoring layer, a compile-time-only generator, or removed? How will its compiled PostgreSQL and SQLite SQL remain AOT-safe and portable?
- Does the outbox require database-level claim locking on D1, a separate dispatcher/queue, or an alternate durable primitive? What exact delivery guarantees can be promised across providers?
- How are schema migrations versioned and rolled out across many tenant DBs, pre-existing databases, serverless cold starts, and rollback deployments?
- What exact guarantees should match between in-process SQLite and distributed database/event profiles? Which semantic gaps must be startup errors, explicit options, or accepted profile-specific behavior?
- What recommended AWS, Cloudflare, GCP, and Azure topologies satisfy each portable capability, and how are their operational and cost assumptions surfaced?

### Tenancy and plugins

- What is the precedence when a plugin defines a tenant profile but DB config defines a domain or vice versa? How are deleted/renamed plugin entries reconciled with persistent DB rows?
- Should tenant type/subtype and rules be snapshots on events so old events retain their original semantics, or should handlers always use current configuration?
- What capability-ID versioning and compatibility process is required across mixed deployments?
- What language-neutral plugin metadata, lifecycle, trust model, and invocation boundary support C# and TypeScript plugins across the intended backend/frontend runtimes? What will the future TS-to-WASM bridge expose to Blazor WebAssembly?
- Who can verify domains, create tenants, claim aliases, transfer ownership, edit role grants, and disable a tenant? What audit requirements apply?
- Should access checks support resource-level ownership in addition to tenant permission keys? How do an owner and explicit admin role interact with domain-specific issuer changes?

### Auth and public contracts

- Which OIDC providers and claim mappings must work identically in C# and TypeScript? How are key rotation, issuer changes, logout, and revocation handled?
- Should CSRF use a double-submit token, synchronizer token, origin-only guard, or a combination for all supported browser deployment topologies?
- Which optional OpenAPI parameter attributes are necessary and what subset of ASP.NET metadata should the portable generator support?

### Frontend, deployment and support

- What are the exact tenant frontend module ABI and lifecycle for both Blazor and React? Can C# plugins provide a module usable by either frontend, and what build artifact format enables that?
- How long do old immutable modules and worker versions remain available after release/rollback? What should offline clients do if their configured module disappears?
- What is the intended Cloudflare-only topology (Pages, Worker, D1, Hyperdrive, auth, events) and how does it compare with the AWS default?
- Which default limits, regions, VPC assumptions, DB isolation and cache policies are acceptable? What production resources can incur charges even when event processing is within a free allowance?
- What CI policy is needed for private forks, public upstream, credentials, test recordings, supported runtimes and package publishing?

## Guidance for restructuring

When planning a refactor, preserve these constraints unless a deliberate architecture decision changes them:

1. AppHost configures integrations and environment; application libraries express domain/API/event behavior; minimal hosts adapt runtime and environment through conventions.
2. Portable API, tenancy, SQL, and event abstractions do not reference ASP.NET Core, AWS, Cloudflare, or a concrete DB provider.
3. Prefer DI registrations and source-generated/direct wiring over constructing large object graphs in entrypoint `Program.cs` or using reflection at runtime.
4. Keep API and event business code in a library separate from ASP.NET Core, Lambda, and Worker executables.
5. Prefer generic/normalized SQL behavior; isolate unavoidable provider SQL in a small adapter and test both semantics and recovery behavior.
6. C# and TypeScript must share tenant/auth/schema contracts; Playwright in TypeScript is the cross-host acceptance harness.
7. Every AppHost should expose one `stack-ready` resource that does not report healthy until dependencies and DB migrations are usable.
8. Blazor is a frontend only; do not treat Blazor backend hosting as a target.
9. Update this document's status/roadmap/open questions after each meaningful architecture change, and keep implementation and deployment claims explicit about what has and has not been tested.
