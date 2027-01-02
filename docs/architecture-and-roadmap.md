# Omny Platform Architecture and Roadmap

> **Authority & Maintenance:** This document is a self-contained architectural handoff for planning future changes to Omny. It defines the intended platform, repository topology, runtime contracts, SaaS factory capabilities, implementation status, and open design decisions. **Treat the source tree as the implementation authority** whenever this document and code disagree, and update this document whenever a structural decision changes.

## 1. Purpose and Design Goals

`Omny.Core` is a software factory for building domain-focused SaaS applications (distinct from `Omny` the brand). Built on the principle of **infrastructure from code**, the platform supplies portable application contracts, SaaS business primitives, host adapters, generators, and deployment conventions. This allows application code to describe pure domain behavior rather than how or where it runs.

### Core Architectural Tenets

* **Zero-Cost Low Scale & Horizontal Scalability:** A primary operational goal is costing virtually nothing at low scale (operating within cloud free tiers with zero idle compute/DB cost) while scaling horizontally as traffic grows. Architectures must actively minimize web requests and database roundtrips.

* **Consistent Relational Core, Portable Runtime:** Applications target **PostgreSQL** as the primary relational engine across environments—running in **local containers** (orchestrated by Aspire) for development and on **Neon Serverless Postgres (neon.com in AWS)** in production—while keeping application domain code decoupled from cloud-specific host and messaging runtimes.

  * **Tier-1 Targets:** **Local Aspire (Containerized Postgres + local AWS services)** for development/testing, and **AWS + Neon Serverless Postgres** for zero-idle-cost production. Floci is the current local AWS-service emulator.

  * **Tier-2 / Future-Validated Target:** **Cloudflare** (Workers, Hyperdrive/Postgres, D1, Pages). Enforcing NativeAOT, avoiding EF Core, and maintaining clean `ISql` boundaries ensure we do not paint ourselves into a corner that prevents future Cloudflare adoption. *(SQLite is only relevant for future local use and insofar as future Cloudflare D1 compatibility requires clean SQL boundaries, not as a Tier-1 primary target).*

  * **Deferred Targets:** Single-process desktop applications, GCP, and Azure remain future possibilities once the core SaaS factory is proven.

* **Instant Ephemeral Environments via Neon Branching:** Leverage **Neon database branching** so developers, CI pipelines, and isolated E2E test runs can spin up instant, copy-on-write database branches (with realistic baseline schema/seed data) without paying for idle database instances or waiting on slow full restores.

* **Split Control-Plane vs. Domain Databases:** Core platform data (tenants, sessions, domains, cross-app identity) may live in a shared **Platform Primary DB** across related applications (e.g., an overarching sports platform), while vertical/domain data (e.g., regional Tennis or Soccer services) lives in separate **Domain Primary DBs** orchestrated by their own AppHosts. Single-DB setups simply co-locate both logical roles.

* **Declarative Application Code:**

  * **APIs:** Libraries declare routes and request parameters; hosts map them without apps implementing HTTP transport details.

  * **Events & Jobs:** Libraries declare event contracts, handlers, and scheduled jobs; a single transaction writes business data and an outbox record together, while the runtime handles publishing and dispatch.

  * **Tenancy:** Plugins declare version-controlled domain ownership, tenant type/subtype, time zone, OIDC, feature policies, and role grants, with optional database fallback for editable policy.

* **Near-Term C# WASM Plugins & Polyglot Support:** Applications and AppHosts can be authored in C#, TypeScript, or both via Aspire Polyglot. Shared Aspire resources are composed by one exported C# integration; the TypeScript AppHost calls its generated SDK instead of implementing another resource graph.

  * **C# Plugins (Near-Term Priority):** Run natively in C# backends and compile to **NativeAOT WASM** to share rich, dynamic domain logic (validation, pricing, scheduling rules) directly with **React** (or Blazor) frontends—providing far more flexibility than static JSON configuration without extra API roundtrips.

  * **TypeScript Plugins:** Run in JS/TS backends and frontends. *(Cross-language TS-to-WASM bridges for Blazor are explicitly out of scope).*

  * *Boundary:* Blazor is supported strictly as a **frontend** target; Blazor backend hosting is out of scope.

* **Multi-Repo AI-Friendly Factory Workflow:** While the factory matures under solo development, product repositories live in **separate repos** that reference a locally cloned, commit-pinned copy of `Omny.Core`. This allows AI agents and developers to build usable SaaS products while simultaneously evolving the underlying factory before formal NuGet/npm publishing.

## 2. Repository Map

### Shared C# Libraries (`src/`)

| Layer | Project | Responsibility and Architectural Boundary | 
| ----- | ----- | ----- | 
| **Contracts** | `Omny.Core.Web.Abstractions` | Portable HTTP request/response types, method/endpoint interfaces, parameter metadata, and tenant route helpers. **Zero ASP.NET Core dependencies.** | 
| **Contracts** | `Omny.Core.Tenancy` | Tenant profiles, domain ownership, plugin/DB resolution, scoped policy/RBAC evaluation, time-zone helpers, and framework-neutral OIDC/session contracts. | 
| **Contracts** | `Omny.Core.Sql.Abstractions` | Tenant- and role-aware `ISql`, `ITransactionalSql`, `SqlStatement`, and parameter/row contracts separating platform DB vs. domain DB access. | 
| **Contracts** | `Omny.Core.Events.Abstractions` | Event envelopes (carrying `TenantId`, user context, and root `TraceId`), contract/handler attributes, scheduled job contracts, in-process dispatch, and durable delivery types. | 
| **Contracts** | `Omny.Core.SaaS.Abstractions` *(Planned)* | Portable contracts for SaaS primitives: `IEntitlements` / `IUsageMeter`, `INotifier` (email/notifications), `IBlobStorage`, and `IAuditLogger`. | 
| **Core / Gen** | `Omny.Core` | Cross-host API mapping extensions over portable web contracts. | 
| **Core / Gen** | `Omny.Core.Generators` | Roslyn incremental generator for `[WebApi]` route maps, event subscriptions, and named event constants. Emits reflection-free, AOT-safe code. | 
| **Core / Gen** | `Omny.Core.Routing` | Reusable route-tree/template logic and independent routing test suite. | 
| **Core / Gen** | `Omny.Core.Events.Sql` | Generic SQL-backed outbox orchestration over `ITransactionalSql`. | 
| **Features** | `Omny.Core.Forms` | Versioned form contract, conditions, validation, edit rules, service, HTTP client and UI state. No web or UI dependency, so backends and WebAssembly share it. See [forms](forms.md). | 
| **Features** | `Omny.Core.Forms.Web` | Maps form routes onto `IHttpEndpoints`, for any host. | 
| **Features** | `Omny.Core.Forms.Blazor` | Form and form editor components for Blazor WebAssembly. | 
| **Adapters** | `Omny.Core.Sql.Dapper` | PostgreSQL `ISql` executor (with `Dapper.AOT`) plus PostgreSQL tenant and browser-session adapters. Designed to allow parallel D1/Hyperdrive implementations in the future. | 
| **Adapters** | `Omny.Core.Events.Postgres` | PostgreSQL outbox claim SQL (`FOR UPDATE SKIP LOCKED`). Boundary: owns only irreducible SQL dialect behavior. | 
| **Adapters** | `Omny.Core.Events.Sqs` | AWS SQS transport and Lambda outbox recovery signal parsing. | 
| **Hosts** | `Omny.Core.AspNet` | ASP.NET Core endpoint adapter, auth/session middleware (including strict `Origin`/`Sec-Fetch-Site` CSRF checks), request identity, and OpenAPI metadata translation. | 
| **Hosts** | `Omny.Core.AspNet.Hosting` | High-level ASP.NET Core composition (`AddOmnyAspNetCore` / `UseOmnyAspNetCore`), default DI, readiness checks, and local SQS/outbox adapter. |
| **Hosts** | `Omny.Core.SharpFlare` | Cloudflare Worker endpoint adapter (`OmnyWorker.RunAsync`) and D1 `ISql` implementation (maintained for future Cloudflare viability). | 
| **Infra / Ops** | `Omny.Core.Telemetry` | OpenTelemetry registration, ASP.NET/HTTP instrumentation, OTLP exporter, sampling config, and distributed event tracing helpers. | 
| **Infra / Ops** | `Omny.Core.Aspire` | Aspire composition facade: app/route patterns, containerized Postgres (or Neon branch connection) + migrations, local AWS services, optional caches, telemetry, YARP gateway, and route manifest export. Floci is isolated as the current emulator adapter. |
| **Infra / Ops** | `Omny.Core.Postgres` | Lightweight migration runner executable supporting separated `omny_*` core migrations and application domain migrations. | 

### Shared TypeScript, Samples, and Tooling

| Path | Role & Architectural Notes | 
| ----- | ----- | 
| `src/omny-typescript` | npm package providing TS tenant scope resolution, API dispatch, C# WASM plugin host bindings, time-zone helpers, and browser session contracts interoperable with C#. | 
| `src/omny-forms` | npm package with the TypeScript form contract and rules, plus optional `/server` and `/react` entry points. `tests/forms/conformance.json` holds it and `Omny.Core.Forms` to the same behavior. |
| `samples/Forms` | Program registration sample: TypeScript and C# backends, each usable with the React or Blazor frontend. |
| `samples/Api` | Portable domain/application library (visits, scheduling, SQL statements, event handlers, migrations) shared across multiple host runtimes. | 
| `samples/ApiHost` | Thin ASP.NET Core executable referencing `Omny.Core.AspNet.Hosting` and `samples/Api`. | 
| `samples/Worker` | SharpFlare Worker/WASM executable running `samples/Api` against Cloudflare D1 (validates AOT/WASM portability). | 
| `samples/EventHost` | AWS Lambda SQS/recovery executable using source-generated JSON, shared durable event types, PostgreSQL, and SQS. | 
| `samples/TypeScript` | Node API sample demonstrating shared C#/TS tenant profiles, sessions, permissions, and distributed tracing. | 
| `samples/AppHost` | C# Aspire AppHost composing frontends, C#/TS APIs, containerized Postgres (or Neon branch), migrations, local Cognito/SQS/DynamoDB services, optional Redis, telemetry, and YARP. |
| `samples/TypeScriptAppHost` | TypeScript Aspire AppHost passing the mixed-language application definitions to the shared `Omny.Core.Aspire` Polyglot composition method. |
| `samples/Blazor`, `React`, `Pwa` | Frontend SPA/PWA implementations (.NET 10+ Blazor WASM and React) with uncached root loaders, immutable content-hashed modules, and C# WASM plugin execution. | 
| `samples/Cognito` | Dependency-free local Cognito bootstrap creating the user pool, authorization-code client, and test users used by Playwright. |
| `tests/e2e` | TypeScript Playwright harness managing AppHost lifecycle, OIDC helpers, video/demo capture, and cross-host acceptance tests. | 
| `deploy` | Pulumi TypeScript definitions for AWS + Neon (and future Cloudflare) deployment (S3 state, CloudFront, Pages, Lambda, SQS, Neon project/branches, D1, Workers). | 
| `.github/workflows/tests.yml` | Parallel library, PostgreSQL/SQS, Worker, and AppHost sample jobs. Run `52445492784` exposed a Cognito bootstrap TLS trust failure (`DEPTH_ZERO_SELF_SIGNED_CERT`) in both AppHosts. Node resources now receive Aspire's PEM bundle through `NODE_EXTRA_CA_CERTS`, and the one-shot bootstrap's logs are printed on timeout. Run `52448607797` passed all five jobs, including both sample matrices. |

## 3. Technology Stack and Integration Boundaries

| Technology | Role | Architectural Boundary to Preserve | 
| ----- | ----- | ----- | 
| **.NET 10 & C#** | Core libraries, hosts, generators, AppHost, WASM plugins | Aspire pinned to `17.0.2` (policy: track latest stable). Keep application contracts free of ASP.NET types and fully NativeAOT-compatible. Leverages .NET 10+ Blazor WASM fingerprinted/content-hashed asset builds. | 
| **Roslyn Generators** | Compile-time API/event wiring & constants | Eliminates runtime reflection for NativeAOT and browser WASM payloads. Needs expanded diagnostics and route collision checks. | 
| **ASP.NET Core** | Web host & OpenAPI generation | Host adapter only. Translate portable parameter attributes into `Microsoft.AspNetCore.OpenApi` metadata. | 
| **NativeAOT WASM & SharpFlare** | Browser C# plugins & future Cloudflare Workers | Shared C# domain/plugin libraries must compile cleanly to WASM without reflection or unsupported OS APIs. | 
| **Dapper + Dapper.AOT** | PostgreSQL `ISql` executor | Direct SQL and compile-time mapping. Never leak `Npgsql` types above `ISql`. | 
| **SqlKata** | Experimental query builder in samples | Evaluate whether to share as a dialect-safe builder or remove in favor of raw `SqlStatement`. | 
| **PostgreSQL (Local Container & Neon on AWS)** | **Tier-1** primary relational persistence | Enforce plural lowercase `snake_case`. Avoid exotic Postgres-only extensions/types (e.g., array columns) in shared schemas so future Cloudflare D1/Hyperdrive compatibility remains straightforward. | 
| **Neon DB Branching** | Ephemeral dev, CI, and test environments | Copy-on-write database branches integrated into Aspire/CI/Pulumi workflows for fast isolated schema testing and preview stacks without idle DB cost. | 
| **Aspire & YARP** | Local orchestration & reverse proxy | Both AppHosts invoke the same exported `Omny.Core.Aspire` composition method. Its YARP resource routes nested paths (e.g., `/api/sample/*` -> TS, `/api/*` -> C#). |
| **Local AWS-service emulator** | Local development adapter | Provides Cognito, SQS, and optional DynamoDB endpoints to Aspire resources. Floci is the current provider and is isolated behind the `Omny.Core.Aspire` adapter. |
| **AWS (SQS/Lambda/S3/X-Ray)** | **Tier-1** production compute, async delivery & recovery | Outbox -> SQS -> Handler Lambda; CloudWatch log subscriptions trigger recovery Lambdas; ADOT exports traces to X-Ray. Architected for scale-to-zero free-tier efficiency. | 
| **Cloudflare** | **Tier-2 (Future)** Pages, Workers, Hyperdrive, D1 | Static UI on Pages; future C# WASM APIs on Workers; Hyperdrive (to Neon) or D1 for data. Kept viable via AOT and SQL boundaries. | 
| **TypeScript & Playwright** | TS runtime, AppHost, and E2E testing | Playwright is the mandatory acceptance harness across all hosts, gated by a single `stack-ready` health resource. | 
| **Pulumi** | Cloud infrastructure provisioning | Consumes exported route manifests. Provisions AWS free-tier serverless topologies and Neon projects/branches while preserving multi-origin flexibility. | 

> **Architectural Decision — Persistence Abstraction (Why not EF Core?):**
> EF Core is excluded as the primary persistence layer because target runtimes (NativeAOT, browser WASM plugins, future Cloudflare Workers) require a minimal, reflection-free execution footprint across PostgreSQL (Neon/containers) and potential future D1/Hyperdrive adapters. `ISql` + typed `SqlStatement` provides explicit SQL control, predictable query counts (critical for serverless Neon compute/connection efficiency and zero-cost low scale), and plain host-neutral SQL migrations.

## 4. Runtime Architecture

### Execution Profiles

Moving an application from local execution to cloud production swaps infrastructure wiring and environment endpoints while keeping PostgreSQL semantics consistent and domain handlers untouched:

| Profile | Tier | Topology & Dependencies | Acceptance Proof | 
| ----- | ----- | ----- | ----- | 
| **Local Development** | **Tier-1** | Aspire orchestrating local processes, **containerized PostgreSQL** (or an optional remote **Neon dev branch**), local AWS SQS/Cognito/DynamoDB services, local blob/timer adapters, and OTLP dashboard. | Start via `AppHost` and pass all domain E2E scenarios with zero cloud dependencies (or optionally linked to a Neon branch). |
| **AWS + Neon Production** | **Tier-1** | Horizontally scalable AWS Lambda APIs, SQS event consumers, EventBridge schedules, S3 blobs, X-Ray telemetry, and **Neon Serverless Postgres on AWS** (scale-to-zero compute + pooled connections). | Deploy the same application package within AWS/Neon free-tier bounds and pass identical domain contract tests. | 
| **Cloudflare Distributed** | **Tier-2** | Cloudflare Workers (NetWasm), Hyperdrive (connecting to Neon Postgres) or D1, Queues, R2, and Pages. | Validated incrementally via `samples/Worker` smoke tests so core contracts remain compatible for future full adoption. | 

### Neon Database Branching Workflow

To accelerate solo and AI-assisted development while keeping test runs isolated and cheap:

1. **Local Development:** Developers can run against a local containerized Postgres in Aspire by default, or point AppHost at a personal **Neon development branch** branched from a curated staging/seed branch.

2. **CI & E2E Isolation:** Pull requests and Playwright test suites can dynamically create an ephemeral **Neon branch** (or isolated database/schema locally), run pending `omny_*` and domain migrations, execute tests, and delete the branch upon completion.

3. **Preview / Staging Environments:** Pulumi deployment stacks can provision dedicated Neon branches per preview environment, benefiting from instant copy-on-write data and scale-to-zero billing.

### Database Topology: Platform Primary DB vs. Domain Primary DB

To support multi-product ecosystems (such as a shared sports platform hosting independent Tennis and Soccer applications) without duplicating identity or forcing monolithic databases, `ISql` distinguishes between two logical database roles:

1. **Platform Primary DB (`omny_*` tables):** Stores cross-application tenant registry, domain bindings, OIDC/browser sessions, global RBAC grants, and subscription entitlements. Multiple vertical applications (and separate AppHosts) can point to the same Platform DB so a single organization/user seamlessly accesses multiple apps.

2. **Domain Primary DB (App tables + local outbox):** Stores vertical-specific domain tables (e.g., regional Tennis bookings or Soccer leagues) alongside transactional outbox rows so domain mutations and events commit atomically in one transaction.

3. **Co-located Mode:** For standalone SaaS apps or local single-container Postgres setups, both logical connections resolve to the same physical database instance with zero code changes.

### Local AppHost Topology & Readiness

`OmnyApp` provisions local integrations, wires environment references (including Platform vs. Domain DB connections), and exports an ordered route manifest:

```
Browser ──▶ Aspire YARP Gateway (`stack-ready`)
             ├── UI (React or Blazor) ──────▶ /**
             ├── C# API (ASP.NET Core) ─────▶ /api/*, /auth/*
             └── TS API (Node) ─────────────▶ /api/sample/*, /typescript/*

Dependencies:
  • Platform DB & Domain DB (Postgres Container or Neon Branch) ──▶ Migration Runner ──▶ C# & TS APIs
  • C# API Outbox ──▶ Local SQS emulator ──▶ Local SQS Consumer
  • Local Cognito service ──▶ Managed Login / PKCE ──▶ ASP.NET Core BFF ──▶ PostgreSQL Session
  • C# and TypeScript APIs ──▶ Shared OIDC and browser-session contracts
  • OTLP ──▶ Aspire Telemetry Dashboard
```

* **Truthful Readiness:** YARP exposes a single `stack-ready` endpoint for Playwright. It remains unhealthy until core and domain migrations complete, SQL connections succeed, and configured local AWS queues respond.

### API Composition & Hosts

* **ASP.NET Core:** Configured via `builder.AddOmnyAspNetCore(...)` and `app.UseOmnyAspNetCore()`. Uses `TryAdd*` DI patterns so hosts can override defaults cleanly without referencing low-level internal packages.

* **Cloudflare Workers:** Uses `OmnyWorker.RunAsync` to handle per-request routing and correlation IDs over the exact same compiled `samples/Api` assembly.

* **Steady-State Goal:** Minimal entrypoints (`Program.cs`) where runtime behavior is driven by canonical environment variables injected by AppHost or cloud deployment.

### Tenancy, Policy Resolution, and RBAC

1. **Identity Resolution:** Incoming request hosts resolve to a domain binding and a stable `TenantId` (domain aliases map to the same `TenantId`), plus optional `TenantType`, `Subtype`, and IANA `TimeZone`.

2. **Precedence & Fallback:** Definitions are code-first via version-controlled plugins, with optional database fallback for turn-key tenant configuration. Database query failures must surface as errors—never silently masquerade as "tenant not found."

3. **Plugin Lifecycle & Data Deletion:** Persistent tenant and domain data is expected to be explicitly deleted (or migrated) **before** plugins are disassociated from that data or removed from code, avoiding orphaned persistent records pointing to missing plugin capabilities.

4. **Specificity Hierarchy:** Policies, route handlers, and scheduling rules resolve independently in strict order (code beats DB at equal scope):

   $$
   \text{tenant/}\langle\text{id}\rangle \;\succ\; \text{subtype/}\langle\text{type}\rangle/\langle\text{subtype}\rangle \;\succ\; \text{type/}\langle\text{type}\rangle \;\succ\; \text{default}
   $$

5. **Authorization:** Tenant-scoped RBAC. Every tenant has an implicit `admin` role; domain owners receive owner/admin grants upon valid OIDC authentication. Routes declare explicit permission keys enforced prior to execution. *Type/subtype/plugin selection alone never grants access.*

6. **Public Profile & Request Minimization:** `GET /api/tenant` returns non-sensitive metadata (`tenantId`, `type`, `subtype`, `timeZone`, `frontendModule`, and active plan/feature flags) in a single initial payload with `Cache-Control: no-store` to avoid chatty follow-up requests. All instants persist in UTC and convert to the tenant's IANA time zone at UI/calendar boundaries.

### Authentication & Sessions

* Pulumi creates AWS Cognito pool, public PKCE client, and hosted-login resources by default. Both Aspire AppHosts provision local Cognito for managed login through the AWS emulator adapter.

* ASP.NET Core hosts expose authorization-code/PKCE login and callback routes. The callback validates state, exchanges the code, verifies the access token against the tenant issuer/client, and creates an opaque PostgreSQL session. Provider refresh credentials use an HttpOnly, Secure cookie bound to that session; refresh rotates both credentials and rejects an identity change.

* C# and TypeScript services share trusted OIDC issuers/audiences and an identical Platform DB browser-session schema.

* Hosted logout removes the local session, attempts provider-token revocation, clears cookies, and redirects to Cognito's hosted logout.

* **Cookie Security & CSRF:** Browser sessions rely on secure, domain-bound rotating cookies (`SameSite=Lax`/`Strict` as appropriate). State-mutating requests enforce **strict `Origin` and `Sec-Fetch-Site` header validation** (rejecting cross-site requests without requiring extra CSRF token roundtrips or hidden form fields).

* **Support Impersonation (SaaS Day-2):** Session contracts should support audited "break-glass" operator impersonation with explicit UI indicators and strict audit logging.

### SaaS Factory Primitives (`Omny.Core.SaaS`)

To prevent every new SaaS product from rebuilding standard B2B/B2C infrastructure, the factory defines portable contracts with local Aspire and AWS free-tier adapters:

* **Billing, Plans & Entitlements (`IEntitlements` / `IUsageMeter`):** Declarative feature gates and quota checks resolved through the tenant specificity hierarchy, backed by webhook adapters (e.g., Stripe) that update tenant plan state in the Platform DB.

* **Tenant Onboarding & Member Lifecycle:** Built-in flows for user invitations, email verification, self-serve tenant provisioning, and account suspension/offboarding (including data deletion prior to plugin disassociation).

* **Scheduled Jobs (`IScheduledJob`):** Portable cron/recurring task contracts (for trial expirations, usage rollups, cleanup) mapped to in-process timers locally and AWS EventBridge Scheduler in production.

* **Transactional Notifications (`INotifier`):** Portable email/notification dispatch via the transactional outbox, mapped to local dev capture in Aspire and AWS SES in production.

* **Blob Storage (`IBlobStorage`):** Tenant-prefixed object storage with pre-signed upload/download URLs (minimizing API compute/bandwidth), mapped to local storage/MinIO in Aspire and AWS S3 in production.

* **Structured Business Audit Log (`IAuditLogger`):** Append-only tenant-visible activity records (role changes, exports, billing updates), distinct from developer OpenTelemetry traces.

### Transactional Outbox & Observability

* **Atomic Writes & Event Context:** Business state changes and durable outbox envelopes commit in a single Domain DB SQL transaction. Envelopes carry **`TenantId`**, **user/actor context**, and the **root `TraceId`**. Because most applications operate on a single tenant type, event handlers receive `TenantId` and dynamically resolve any additional tenant metadata or rules through registered plugins without bloating envelopes with full policy snapshots.

* **At-Least-Once Delivery & Recovery:** Dispatchers claim rows (`FOR UPDATE SKIP LOCKED`), publish to SQS (or the local SQS emulator), and mark sent. Consumers persist deduplication/inbox keys transactionally with side effects. API and handler Lambdas flush pending events post-invocation; CloudWatch log triggers and scheduled sweeps invoke a recovery Lambda to retry stalled messages by source ID.

* **Distributed Tracing:** OpenTelemetry sampling rates propagate via environment variables. Root `TraceId` and trace context embed directly into durable event envelopes, correlating HTTP requests, outbox flushes, SQS deliveries, and TS services in Aspire OTLP or AWS X-Ray (via ADOT).

### Frontend Modules, C# WASM Plugins & Caching Strategy

* **Default Caching Strategy (Uncached Root + Immutable Fingerprinted Modules):**
  * **Root Loader Logic (`index.html`, boot manifest, service-worker registration):** Must **never be cached** (`Cache-Control: no-store` / `no-cache, must-revalidate`) so clients always load the latest release entrypoints immediately upon deployment or rollback.
  * **Application & Plugin Modules:** Builds produce unique content-hashed/fingerprinted identifiers for all JS bundles, `.NET 10+` Blazor WebAssembly assets, and C# NativeAOT WASM plugins, allowing them to be served as **immutable** (`Cache-Control: public, max-age=31536000, immutable`). This works consistently across both **.NET 10+ Blazor WASM** and **React**.

* **C# NativeAOT WASM Plugins in React/Blazor:** Domain plugins compiled to NativeAOT WASM execute directly inside React (via clean TS interop wrappers) and Blazor frontends. This lets a single C# rule engine drive both backend validation and rich interactive client behavior without duplicating logic in TypeScript or resorting to rigid JSON schemas.

* **Dynamic Tenant UI Allowlist:** SPAs/PWAs fetch `/api/tenant` (`Cache-Control: no-store`) and resolve `frontendModule` against a **build-time allowlist** to lazy-load fingerprinted JS/WASM assets (preventing arbitrary dynamic import injection).

* **Deployment Pipeline:** Pulumi consumes the AppHost route manifest to provision CloudFront (with caching disabled on dynamic API routes and uncached root loaders, while caching fingerprinted immutable assets), static UI hosting, AWS Lambda, SQS, and Neon Postgres projects/branches—designed to scale horizontally from zero idle cost.

## 5. Current Implementation Status

### Verified & Working

* **Core Abstractions & Generators:** Roslyn source generator for routes/events, portable HTTP/tenancy/SQL/event contracts, and OpenAPI document generation.

* **Multi-Host Execution:** Shared `samples/Api` running on both ASP.NET Core (`Omny.Core.AspNet.Hosting`) and SharpFlare Workers (`OmnyWorker.RunAsync` + D1 smoke test).

* **Data & Messaging:** Containerized PostgreSQL + `Dapper.AOT`, SQL migration runner, transactional Postgres outbox, local SQS emulation, and Lambda event/recovery hosts.

* **Polyglot & E2E Suite:** C# and TypeScript Aspire AppHosts, YARP nested routing, shared C#/TS browser sessions and RBAC, local Cognito OIDC, and Blazor/React PWA frontends.

* **Recent Verification:** API and both AppHost builds pass without warnings. C# AppHost with Blazor passes 15 browser tests with 3 skipped; C# AppHost with React and TypeScript AppHost with React each pass 16 with 2 skipped. All combinations exercise the local Cognito BFF callback, provider refresh, application-session rotation, logout, Blazor and React PWA update recovery, and C#/TypeScript session parity. The SharpFlare Worker D1 smoke test passes.

* **Own Domain & Tenant Subdomains:** An AWS deployment can set `PublicDomain` to serve a domain and its direct subdomains with a certificate that AWS renews. It can create the DNS records in Cloudflare. Tenant hosts share one sign-in callback and one logout URL in the ASP.NET Core host. Checked with `npm run typecheck` and `npm test` in `deploy` (32 pass, including one that builds the AWS stack with mocked resources), and with `dotnet run --project tests/Omny.Core.AspNet.Tests`. It has not been deployed to AWS. The TypeScript host does not have the shared callback.

### Incomplete or Unproven

* **NativeAOT Publish & Browser WASM Plugins:** Local NativeAOT publish of `ApiHost` stalled prior to artifact emission (blocked offline by NuGet vulnerability metadata lookup); full AOT trimming compatibility and the React C# WASM plugin bridge remain unproven.

* **Neon Serverless & Branching Integration:** Pooled/direct Neon connection handling (e.g., running migrations over direct connections vs. pooled Lambda connections) and automated Neon branch creation/teardown in Aspire/CI/Pulumi are not yet implemented.

* **Split Platform vs. Domain DB Wiring:** Both AppHosts can provision separate domain and platform databases with independent migrations, and the TypeScript session store uses the platform connection when configured. The local split-database plus Redis/DynamoDB profile now passes under both AppHosts. External separate-platform connection URIs and hosted deployment verification remain open.

* **SaaS Factory Primitives:** Entitlements/billing, scheduled jobs, notifications, blob storage, audit logs, and self-serve onboarding/invitations are not yet abstracted.

* **Live Cloud & CI Execution:** Hosted GitHub Actions has run. Library, PostgreSQL/SQS, and Worker jobs pass, while both sample jobs currently time out before API readiness. The runner now prints logs for failed and waiting resources so the hosted startup exception can be diagnosed. Live AWS + Neon Pulumi deployments (including Cognito hosted-domain availability, callback, and free-tier cost verification) remain unverified.

* **Host Ergonomics & Governance:** TypeScript and `EventHost` still require more boilerplate than ASP.NET Core; DB tenant provisioning/deletion UI, domain ownership verification, and strict `Origin`/`Sec-Fetch-Site` middleware parity across C#/TS remain unbuilt or partially implemented.

## 6. Roadmap and Sequencing

### Architectural Prerequisites (Before Expanding SaaS Products)

Lock down these core contracts to support multi-repo SaaS development and zero-cost horizontal scaling:

1. **Application & SaaS Portability Contract:** Inventory core and SaaS capabilities (transactions, events, scheduled jobs, cache, blobs, entitlements, notifications, audit logs, identity, tenancy, config, telemetry) and define behavior when a host lacks a capability.

2. **PostgreSQL & Neon Branching Spec:** Define connection pooling vs. direct migration connection conventions (crucial for Neon + AWS Lambda), and specify how Aspire, CI, and Pulumi provision/clean up ephemeral Neon database branches.

3. **Platform vs. Domain DB Contract:** Define how `ISql` and AppHost distinguish Platform Primary DB connections from Domain Primary DB connections (with seamless co-location by default).

4. **Canonical Host Configuration:** Standardize environment variable keys, precedence (defaults vs. env vs. AppHost vs. secrets), and startup validation so hosts run identically outside Aspire.

5. **AppHost Resource & Manifest Parity:** Keep resource creation in the shared exported `Omny.Core.Aspire` composition method used by both C# and TypeScript AppHosts; version the route/resource manifest consumed by Pulumi.

6. **Near-Term C# WASM Plugin Spec:** Formalize plugin identity, versioning, lifecycle, serialization ABI, and TS/React mounting so C# domain logic runs cleanly in both ASP.NET Core and React.

7. **AWS + Neon Free-Tier & Future Cloudflare Capability Map:** Map AWS + Neon (Tier-1) and Cloudflare (Tier-2) topologies against the portability contract, verifying zero-idle-cost behavior and request/DB efficiency.

8. **Multi-Repo Reference & Package Layering:** Enforce strict dependency direction between neutral primitives, Omny opinions, and provider adapters so external product repos referencing a pinned clone of `Omny.Core` upgrade cleanly.

### Prioritized Execution Plan

#### Priority 0: Stabilize Core Composition, AOT, and Split Postgres/Neon Setup

1. Complete **NativeAOT publishing** for `ApiHost`; eliminate any reflection-based DI or serialization paths uncovered by trimming.

2. Separate **Platform Primary DB** (`omny_*` embedded/core migrations) from **Domain Primary DB** (`ISql` connection resolution) so separate vertical AppHosts can share a main platform database, supporting both pooled runtime connections and direct migration connections for Neon.

3. Add **Neon DB branching hooks** for local Aspire overrides, CI test runs, and Pulumi preview stacks.

4. Introduce convention-driven composition helpers and canonical environment config for ASP.NET Core, `EventHost`, and TypeScript hosts.

5. Achieve **C# / TypeScript Aspire Polyglot parity** with identical resource graphs and versioned route manifests.

6. Validate all CI workflows on GitHub-hosted runners and enforce the latest stable Aspire version policy.

**Priority 0 progress**

| Item | Progress |
| --- | --- |
| 1. NativeAOT | A no-restore macOS ARM64 publish was attempted. It produced no artifact before the local process stalled and was stopped. Native artifact verification remains open. |
| 2. Database split | ASP.NET Core accepts `OMNY_PLATFORM_DATABASE` and defaults to co-location. Both Aspire AppHosts now have an opt-in `OMNY_PLATFORM_DB_NAME` path with separate migrations and API readiness dependencies. The PostgreSQL runner accepts `OMNY_MIGRATION_DATABASE` for a direct migration connection and `OMNY_DB_MIGRATIONS` for validated file selection. The Aspire library, API host, and C# AppHost builds pass. With Node.js 26.13.0 from nvm, the TypeScript AppHost typecheck and route-manifest tests pass. See [deployment](deployment.md#separate-postgresql-connections). |
| 3. Neon branching | External PostgreSQL and per-run database naming are supported. Neon branch creation and cleanup hooks remain open. |
| 4. Host conventions | Existing environment-based host defaults remain. A cross-host configuration contract and smaller EventHost/TypeScript composition helpers remain open. |
| 5. AppHost parity | Both AppHosts now invoke `AddOmnyApplication` from `Omny.Core.Aspire`; Aspire generates the TypeScript SDK from that C# integration, so Postgres, local AWS services, migrations, service wiring, telemetry, and YARP are created by one implementation. The integration and C# AppHost build cleanly, the TypeScript AppHost typechecks, and the focused Cognito callback browser test passes under both AppHosts. The E2E runner checks the common resource names. The separate-platform-database plus Redis/DynamoDB profile also passes under both; external PostgreSQL combinations, a versioned route/resource manifest, and hosted CI verification remain open. |
| 6. Hosted CI and Aspire policy | The local Aspire CLI is 17.0.2 and the GitHub workflow pins the same version. Hosted CI passes library, PostgreSQL/SQS, and Worker jobs; both sample matrices currently time out with backend resources in `FailedToStart`. Per-resource log output is added to the timeout path, and the next step is to resolve the reported startup exception. Track future stable Aspire versions after the sample jobs pass. |

#### Priority 1: Near-Term C# WASM Plugins, Tenancy, and Access

1. Implement **C# NativeAOT WASM plugin compilation and React/Blazor JS interop**, enabling shared domain rules/plugins between ASP.NET Core and React frontends.

2. Specify precedence, caching/invalidation (minimizing DB/HTTP hits), and error semantics for plugin vs. database tenant/domain/subtype lookups, enforcing that persistent tenant data is deleted before disassociating plugins.

3. Build safe DB-backed tenant provisioning, offboarding/deletion, domain ownership verification, ownership transfer, RBAC management, and operator impersonation.

4. Add automated test suites for specificity resolution (`tenant > subtype > type > default`; database rule > plugin rule at the same scope) and tenant time-zone/DST boundaries.

**Priority 1 progress**

| Item | Progress |
| --- | --- |
| 1. C# WASM plugins | Open. The repository has no NativeAOT WASM plugin artifact or React interop loader. |
| 2. Tenant precedence and lifecycle | Resolver behavior is documented and covered for domain normalization, plugin-first bindings and profiles, plugin precedence at equal policy scope, database overrides at more specific scopes, invalid stored definitions, and store failures. Resolution is currently uncached. Plugin removal/offboarding enforcement remains open. |
| 3. Tenant administration | Open. The repository has no provisioning, domain verification, transfer, deletion, or impersonation write APIs. |
| 4. Tenant contracts | Added four executable C# checks for tenant scope and directory behavior. Tenant timezone/DST boundaries and broader cross-language parity remain open. |

#### Priority 2: SaaS Factory Primitives (`Omny.Core.SaaS`)

1. Implement **`IScheduledJob`** with in-process timers for local Aspire mode and AWS EventBridge Scheduler adapters for production.

2. Implement **`IEntitlements` / `IUsageMeter`** and Stripe webhook ingestion into the Platform DB so apps can gate features and quotas declaratively.

3. Implement **`IBlobStorage`** (local Aspire storage + AWS S3 pre-signed URLs) and **`INotifier`** (local Aspire capture + AWS SES via outbox).

4. Implement **`IAuditLogger`** for tenant-facing compliance/activity history and standard user invitation/onboarding flows.

**Priority 2 progress**

All four primitives remain open. No `Omny.Core.SaaS` project, scheduled job contract, entitlement or usage meter, blob adapter, notifier, audit logger, or onboarding flow exists yet.

#### Priority 3: Portable SQL Discipline, Durable Events, and AWS/Neon Verification

1. Audit `ISql` and `ITransactionalSql` to keep shared schemas clean and normalized (avoiding Postgres-only column types like arrays so future Cloudflare Hyperdrive/D1 paths remain unblocked), and decide SqlKata's fate.

2. Standardize durable event envelopes to carry `TenantId`, user context, and root `TraceId`, and extract generic outbox claim/dispatch orchestration into `Events.Sql` (isolating only dialect-specific locking SQL in provider adapters).

3. Support configurable event-type-to-queue routing in AppHost/Pulumi and verify partial-batch failures, DLQs, log recovery, and scheduled sweeps.

4. Validate actual **AWS + Neon free-tier limits**, zero-idle-cost behavior, cold-start connection pooling, CloudWatch log retention costs, and alerting thresholds in live accounts.

**Priority 3 progress**

| Item | Progress |
| --- | --- |
| 1. SQL portability | Open. No new schema portability audit has been completed. |
| 2. Event context and dispatcher | Event envelopes now optionally carry issuer/subject user context and a root trace ID. Existing envelope JSON can omit these fields. Generic claim/dispatch orchestration extraction remains open. |
| 3. Event routing | Pulumi supports event-to-queue mappings through `OMNY_EVENT_HANDLERS`. AppHost configuration and live failure-path verification remain open. |
| 4. AWS and Neon verification | Open. No live provider account verification was run. |

#### Priority 4: API Tooling, Production Auth, and Multi-Origin Deployment

1. Expand Roslyn analyzer diagnostics for route collisions, unsupported parameter types, auth attributes, and OpenAPI metadata.

2. Implement tenant-configured production OIDC authorization-code/PKCE sign-in and upstream provider logout, refresh, and revocation, preserving rotating session cookies, strict `Origin`/`Sec-Fetch-Site` CSRF enforcement, local session revocation, and C#/TS token parity.

3. Enforce uncached root loading logic paired with fingerprinted, immutable asset builds across **.NET 10+ Blazor WASM** and **React**, verifying cache headers and stale-tab recovery.

4. Enable mixed C#/TS API deployments in Pulumi using the unified route manifest, enforcing multi-origin CloudFront routing, origin-secret protection, and Neon project/branch provisioning.

5. Keep future **Cloudflare** (Workers, Hyperdrive to Neon, D1 outbox recovery) validated via smoke tests, and publish formal NuGet/npm packages once multi-repo clone workflows stabilize.

**Priority 4 progress**

| Item | Progress |
| --- | --- |
| 1. API diagnostics | Added `OMNY002` for same-type route collisions, `OMNY003` for blank or duplicate OpenAPI metadata, and `OMNY004` for ASP.NET authorization attributes that bypass the portable endpoint contract. `OMNY001` covers unsupported handlers and parameters. A Roslyn generator fixture verifies each diagnostic and a clean route. |
| 2. Production auth | Complete locally at the BFF and provider-flow level. Pulumi creates the default AWS Cognito pool, public PKCE client, and hosted-login domain and injects issuer, client, callback, login, and logout settings into Lambda. The ASP.NET Core BFF validates state and access tokens, creates opaque PostgreSQL sessions, refreshes provider credentials, rotates session cookies, and clears local/provider state on logout. Blazor and React expose sign-in/sign-out controls and both production builds pass. All three AppHost/frontend browser combinations pass locally, including managed login, BFF callback, refresh, logout, C#/TypeScript session checks, and the account controls. Run `52445492784` identified a Node TLS trust failure in the one-shot local Cognito bootstrap; Node executables now receive Aspire's certificate bundle through `NODE_EXTRA_CA_CERTS`. Run `52448607797` passed both sample jobs. Live AWS hosted-domain/callback verification remains open. |
| 3. Asset caching | The shared Pages headers mark all paths `no-store`, then mark `assets/*` and `tenant-ui/*` immutable; a Node test checks those rules. React and tenant modules are fingerprinted. The Blazor Release publish hook verifies the index references existing fingerprinted tenant and bootstrap scripts and rejects any unhashed `_framework` asset. Browser coverage verifies fingerprinted tenant modules and exactly one reload of controlled tabs after both Blazor and React worker updates. Live Pages and CloudFront header checks remain open. |
| 4. Multi-origin deployment | AWS CloudFront maps each API route-manifest origin to the managed C# API or an HTTPS endpoint from `OMNY_API_ORIGINS_JSON`, adding the shared secret to each origin. The TypeScript sample validates that credential and the gateway tenant-domain header. AppHost route declarations are inputs to the same `AddOmnyApplication` integration, which materializes YARP and exports the Pulumi manifest shape. Fixtures verify ordered route origins and patterns match the C# graph, and verify CloudFront maps each API pattern to its named origin. The E2E runner asserts the shared Postgres, migration, local AWS emulator, Cognito bootstrap, C# API, TypeScript API, UI, and gateway resource graph in both AppHosts; the focused Cognito callback browser test passes on both after the Polyglot refactor. The separate-platform-database plus Redis/DynamoDB profile also passes under both AppHosts. Pulumi can create or reuse a Neon project and branch, wait for provisioning, and pass a pooled connection URI to Lambda and event delivery as a secret. External PostgreSQL combinations and live mixed-host/Neon deployment remain open. |
| 5. Cloudflare and publishing | The Worker drains pending D1 outbox events on a five-minute scheduled trigger, retries bad rows up to five times, and marks exhausted rows dead-lettered. A Wrangler-backed operator CLI lists pending/dead-lettered rows, requeues one selected UUID, and purges only completed/dead-lettered rows past a bounded retention age. The local smoke test verifies scheduled receipt delivery, dead-lettering, replay, and retention. AWS Pulumi creates CloudWatch alarms for Lambda failures, throttles, high duration, SQS age, and visible dead-letter messages, with optional SNS actions. NuGet packages and the npm tarball build locally. NuGet packages now carry the root README and repository metadata, and the npm manifest has a package description and repository path. Publication remains open pending a license decision, final compatibility/versioning policy, and registry credentials. C# AppHost with Blazor passes 15 browser tests with 3 skipped; C# AppHost with React and TypeScript AppHost with React each pass 16 with 2 skipped. Hosted run `52448607797` passes all sample jobs. Live alarm/notification tuning and Cloudflare production monitoring also remain open. |

## 7. Open Architectural Questions

### Database Topology, Neon Branching & Multi-Repo Workflow

* How should `ISql` distinguish Platform DB vs. Domain DB queries at the API/attribute level (e.g., separate injected interfaces `IPlatformSql` vs. `ISql`, or scoped repository attributes) while keeping single-DB deployments trivial?

* How should configuration represent **pooled** (PgBouncer/Neon pooler for Lambda) vs. **direct** (DDL/migration runner) PostgreSQL connection strings cleanly across Aspire and Pulumi?

* What CLI/API lifecycle should govern **Neon branch creation, seed-parent selection, and garbage collection** for local dev, PR CI jobs, and ephemeral Playwright runs?

* How should core `omny_*` migrations version and run independently from vertical application migrations when multiple AppHosts share one Platform Primary DB?

* What repo layout and MSBuild/tsconfig conventions make it easiest for external product repos (and AI coding agents) to reference a pinned clone of `Omny.Core` without merge friction?

### C# WASM Plugins & Polyglot Hosts

* What exact serialization ABI (e.g., source-generated JSON over WASM exports) gives the lowest bundle size and fastest startup when mounting C# NativeAOT WASM plugins inside React?

* Which configuration keys form the versioned public host contract versus AppHost-internal wiring or per-tenant plugin settings?

* What exact manifest schema allows C# AppHost, TypeScript AppHost, and Pulumi to validate overlapping route patterns across mixed-language origins?

### Persistence, Messaging & Cost Efficiency

* Can PostgreSQL arrays be completely replaced by normalized join tables or serialized columns without degrading query ergonomics (preserving future D1/Hyperdrive portability)?

* Should SqlKata be standardized as a compile-time/AOT-safe query builder or removed in favor of `SqlStatement`?

* Which caching strategy (in-memory per-instance with TTL/invalidation events vs. optional Redis) best minimizes DB roundtrips and Neon compute wake-ups for tenant/entitlement lookups without adding idle AWS infrastructure costs?

* Which baseline AWS or Neon resources risk incurring fixed idle charges even when traffic stays within serverless free tiers?

### Tenancy, Auth & Frontend Lifecycle

* What safe deletion/offboarding workflow guarantees persistent tenant data is purged before a plugin is disassociated or retired?

* How should the user/actor context and root `TraceId` on event envelopes be represented so system-initiated/scheduled jobs and user-initiated actions share a uniform contract across C# and TypeScript?

* What graceful fallback/missing-header behavior should the strict `Origin`/`Sec-Fetch-Site` CSRF guard apply for non-browser API clients (e.g., bearer-token/API-key requests vs. cookie-authenticated browser sessions)?

* How long must previous fingerprinted immutable modules remain live in object/CDN storage during rolling deployments so active tabs mid-session can finish lazy-loading chunks before reloading the uncached root?

## 8. Non-Negotiable Constraints for Future Changes

When planning or executing refactors, preserve these invariants unless an explicit architectural decision supersedes them:

 1. **Separation of Concerns:** AppHosts configure integrations and environment; libraries express domain/API/event logic; minimal hosts adapt runtime and environment via conventions.

 2. **Pure Abstractions:** Portable API, tenancy, SQL, SaaS, and event contracts must never reference ASP.NET Core, AWS, Cloudflare, or concrete database drivers.

 3. **AOT & WASM First:** Prefer DI registrations and Roslyn source generation over large manual object graphs in `Program.cs` or runtime reflection, preserving NativeAOT and browser WASM compatibility.

 4. **Zero-Cost Low Scale:** Favor serverless, scale-to-zero primitives (AWS Lambda/SQS/S3 + Neon Serverless Postgres), pre-signed direct-to-storage URLs, and batched/cached metadata lookups to minimize web requests, DB wake-ups, and idle cloud spend.

 5. **Executable Isolation:** Keep all business logic in libraries separate from ASP.NET Core, Lambda, and Worker entrypoints.

 6. **Dialect Isolation:** Default to portable, normalized PostgreSQL schemas; isolate unavoidable provider SQL in small adapters backed by concurrency and recovery tests.

 7. **Cross-Language Parity:** C# and TypeScript must share tenant, auth, and schema contracts; TypeScript Playwright is the single cross-host acceptance harness.

 8. **Truthful Readiness:** Every AppHost must expose one `stack-ready` resource that stays unhealthy until database migrations and dependencies are operational.

 9. **Frontend-Only Blazor:** Treat Blazor strictly as a client runtime; never design backend hosting around Blazor.

10. **Living Documentation:** Update this document's status, roadmap, and open questions after every structural change, keeping tested capabilities strictly separate from aspirational ones.
