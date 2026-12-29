# Platform roadmap

The self-contained [architecture handoff](architecture-and-roadmap.md) consolidates the purpose, repository structure, integration choices, runtime contracts, current status, roadmap, and open questions for planning future restructures without inspecting the source tree. This file keeps the detailed tenant customization roadmap.

The first tenant-customization slice is in the scheduling sample. It uses the same C# API library on ASP.NET Core with PostgreSQL and SharpFlare with D1. The TypeScript library implements the same scope order and supports scoped handlers on exact method and path pairs.

## Current progress

The repository includes shared C# and TypeScript tenant profiles, browser sessions, authorization, scoped routing and sample SPAs. ASP.NET Core hosts use `AddOmnyAspNetCore` and `UseOmnyAspNetCore` from `Omny.Core.AspNet.Hosting`; the options callback exposes `IServiceCollection` so an application can register replacements before defaults are added. Generic browser session, tenant configuration, local outbox delivery, Floci queue delivery, and the public tenant profile route live in shared libraries. The API sample generates a development OpenAPI document. PostgreSQL outbox delivery and Floci SQS are exercised locally, and the Worker sample runs on SharpFlare with D1. Source integration and private CI access are described in the [integration guide](integration.md).

The GitHub Actions workflow has not yet been verified on GitHub-hosted runners. The PostgreSQL migrations and outbox integration suite passed locally against disposable PostgreSQL 18.3 and Floci 2.7.0 containers. The C# AppHost with Blazor passed 15 browser tests with 3 skipped; C# AppHost with React and TypeScript AppHost with React each passed 16 with 2 skipped. All three include Floci Cognito BFF callback, provider refresh, session rotation, logout, Blazor and React PWA update checks, and shared C#/TypeScript session coverage. D1 scheduled recovery and local replay/retention tooling are verified. AWS Lambda and SQS CloudWatch alarms are configured in Pulumi; live notification tuning and Cloudflare production monitoring remain open alongside live deployments and administrative tenant provisioning.

## Highest priority

| Area | Implementation | Next decisions |
| --- | --- | --- |
| CI and sample tests | GitHub Actions defines independent library, PostgreSQL/Floci event integration, SharpFlare/D1 smoke tests, and C#/Blazor and TypeScript/React sample jobs. Playwright is updated to 1.66.1, which supports Ubuntu 26.04. Hosted runs still need verification. | Verify hosted runs after publication, expand SharpFlare recovery coverage, and tune artifact retention and test sharding. |
| Tenant directory | Compiled C# plugins supply tenant profiles and domain bindings. An optional store answers missing bindings and profiles independently. PostgreSQL demonstrates fallback. | Decide who can create DB tenants, prove a domain belongs to a customer, assign types, and transfer ownership. Reserve plugin-owned keys at provisioning and account for stale DB rows when a plugin is removed. |
| Shared browser auth | Both Aspire AppHosts bootstrap Floci Cognito. Pulumi creates the default AWS Cognito pool/client/domain and sets the pool issuer and public client as the managed API's default tenant trust. The ASP.NET Core BFF uses authorization-code PKCE, validates callback state and access tokens, stores opaque sessions in PostgreSQL, refreshes provider credentials, rotates sessions, and clears local/provider sessions on logout. Blazor and React expose sign-in/sign-out controls; both production builds pass. The added UI assertions await an AppHost browser rerun because Aspire startup stalled before readiness in this shell. C# and TypeScript use the same PostgreSQL session contract and exact same-origin CSRF checks. | Verify a live AWS Cognito pool and hosted callback, rerun browser UI assertions, and finish hosted CI validation. |
| SQL conventions | Both languages use lowercase snake_case and plural names for new tables. The migration owns the storage names. | Decide if generated schemas should accept a configurable naming strategy, and how to migrate existing identifiers. |
| API documentation | Portable C# parameter attributes drive binding and the sample's ASP.NET Core OpenAPI document. | Decide on build-time artifacts, client generation, and TypeScript metadata parity. |
| Tenant access | Domain owners and the reserved `admin` role pass tenant permission checks. Other roles use the effective type/subtype permission catalog and code-first role grants. Use issuer plus subject from validated tenant OIDC credentials. | Define ownership transfer, role administration, auditing, and a recovery path when a tenant changes issuers. Decide how to represent resource-level access in addition to tenant permissions. |
| Mixed services | Aspire 17.0.2 uses its YARP integration to send `/api/sample/*` to TypeScript and `/api/*` to ASP.NET Core. Both C# and TypeScript AppHosts compose this layout and export ordered route manifests with matching origin/pattern declarations. The E2E runner checks the shared core resource names in both graphs. Pulumi maps route patterns to managed or configured HTTPS origins and can provision or reuse a Neon project/branch for the AWS API. | Verify parity for optional resources and run a live mixed-host/Neon deployment. |
| Tenant time zones | The C# plugin exposes an optional IANA time zone through the public same-origin tenant profile. ASP.NET Core, Node, Blazor, and React consume the same profile contract. | Define how to roll out a time-zone change for existing resources and how to represent ambiguous or missing wall times around DST. |
| SPA and PWA | Blazor and React fetch the profile and lazy-load a release asset selected by an allowlisted module ID. Cloudflare Pages handles asset caching and CloudFront uses CachingDisabled. Browser coverage verifies fingerprinted tenant modules, offline shell navigation, and exactly one reload of controlled tabs after both Blazor and React service-worker updates. | Verify deployed cache headers; define offline features, rollback support, and retention for previous immutable assets. |

### Tenant directory and authorization contracts

Use `ITenantDefinitions` for compiled or stored tenant definitions. A domain binding contains the normalized domain, the stable tenant ID, and its owner identity. The separately keyed profile contains the type, subtype, and optional IANA time-zone ID. A code-defined domain wins over a DB definition of the same domain. A code-defined profile governs all of its aliases, including a binding supplied by the DB. A failed store call propagates. Use a complete profile per source. Provisioning and domain-ownership verification are future write-side work. The sample includes a read adapter and seed data.

An owner acts as an administrator when making authenticated requests through the owned domain. An explicit tenant `admin` role applies across that tenant's aliases. Both checks still require credentials from the tenant's trusted issuer. An owner from one domain gains no ownership on another. The sample assigns different owners to `localhost` and its alias `club.example.test`. The tenant role provider returns a full assignment for an authenticated issuer and subject. A missing code assignment allows a DB lookup, and an explicit empty assignment denies those roles. Scoped permission catalogs define the vocabulary for regular roles. A named code role's grants take precedence over DB grants for the same role. A handler explicitly requests the permission matching its action. The server applies permissions before doing the work. [OWASP authorization guidance](https://cheatsheetseries.owasp.org/cheatsheets/Authorization_Cheat_Sheet.html)

The public `GET /api/tenant` endpoint returns `id`, `type`, `subtype`, `timeZone`, and `frontendModule` with `Cache-Control: no-store`. Node resolves it through the configured C# service using the original domain. The browser uses its current origin. The public contract exposes no owner identifiers, grants, or secrets. One configured time zone applies to every resource in a tenant. Keep stored instants in UTC and use the tenant's zone for wall-clock dates. With no zone, take an explicit business time zone or use operations defined in UTC. The sample's preview accepts a calendar date already expressed in the tenant's local calendar.

### SPA and PWA release contract

Both SPAs select a packaged module by the public profile's module ID and the deployed UI's static allowlist. The shared module interface mounts into a frontend-owned element. A missing or unrecognized module ID leaves the generic view. A build hashes module bytes into immutable paths. The app shell, release marker, module manifest, and worker revalidate. The service worker versions its shell cache by release, fetches the shell using the network while online, caches immutable modules on demand, and excludes tenant API and authentication traffic. Offline navigation uses the installed generic shell. The next release activates after the previous worker's clients close.

CloudFront uses the managed CachingDisabled policy for UI and API routes. The Pages build emits headers for the release marker, manifest, worker, and fingerprinted assets. Upload the entire published web root as one Pages release. [CloudFront managed cache policies](https://docs.aws.amazon.com/AmazonCloudFront/latest/DeveloperGuide/using-managed-cache-policies.html), [Cloudflare Pages headers](https://developers.cloudflare.com/pages/configuration/headers/)

### Aspire version policy

Use the latest stable Aspire release for both AppHosts, integration packages, and the CLI. This iteration pins 17.0.2. Run `aspire update` for each AppHost when stable releases are available and verify the gateway, database migrations, and Playwright tests before merging. The Aspire dashboard and Playwright wait on the YARP `stack-ready` resource. It waits for each origin's declared health dependency before starting. Its HTTP readiness route checks the main API, which checks the DB migration ledger and the local SQS queue when enabled. [Aspire upgrade guide](https://aspire.dev/whats-new/upgrade-aspire/), [Aspire YARP integration](https://aspire.dev/integrations/reverse-proxies/yarp/)

## Tenant customization

The host resolves a trusted request domain to a tenant profile containing its stable ID and optional type and subtype. A subtype is qualified by its parent type. Domains that alias a tenant use the same profile. Keep the stable ID as the key for OIDC, data isolation, events, and tenant database lookup. Treat the profile as an input to feature selection.

Look up each feature independently in this order. The first row with a value wins.

| Priority | Scope key | Example |
| --- | --- | --- |
| 1 | `tenant/<id>` | A particular club uses a 75-minute slot and stays open year-round. |
| 2 | `subtype/<type>/<subtype>` | Seasonal tennis opens from April through October. |
| 3 | `type/<type>` | Tennis offers court previews and uses 60-minute slots. |
| 4 | `default` | Generic scheduling uses 30-minute slots. |

Scope components are case-sensitive. Both languages encode percent characters as `%25` and slashes as `%2F`. Within one scope, a code registration takes precedence over a database value. A database value at a more specific scope beats a code registration at a less specific scope. Each value is a complete policy. Missing scopes fall through, duplicate registrations are errors, and a failed configuration lookup propagates. The same rule applies to any typed feature, including availability, cancellation, or communication policy.

Use compiled plugins for behavior and typed database rows for editable settings. Compose plugins in the host or shared application library and register them by scope or by a stable capability ID. When the database needs to select executable behavior, resolve a policy containing a capability ID and look it up in a host-owned registry. Reject unrecognized IDs and invalid settings. This lets settings change independently of deployed binaries and keeps the execution path compatible with AOT. Store shared policy in the application's configuration database and query only the keys applicable to the resolved tenant. Tenant business queries still use the tenant's connection and tenant ID.

### Routes

Register one host route per method and template, with a single authentication requirement, then resolve the handler by tenant scope. In C#, use `TenantResolver<ApiHandler>` with `MapTenant`. In TypeScript, pass `scope` to `defineApi`; `createApi` groups registrations for the same method and exact path and rejects conflicting authorization settings. A route without an applicable handler returns 404 after applicable host authentication. Use a stable route with a configured capability ID when an operator needs to change its handler. Gateway and CDN routing continue to send the route to its application's origin. Tenant type and handler selection confer no access privileges.

The sample exposes two read-only endpoints:

- `GET /api/scheduling/rules` returns the effective rule and its scope for the resolved tenant.
- `GET /api/scheduling/courts/2027-01-15` dispatches the court preview to the tennis, seasonal, or customer handler. The same date is closed for seasonal tennis and open for the all-year and customer examples.

Through the Aspire gateway, use `localhost` for seasonal tennis, `127.0.0.1` for the customer override, `all-year.example.test` for all-year tennis, and `generic.example.test` for the generic policy. Set the request's `Host` header to exercise the example domains locally. The C# sample defines the tennis profiles in `SampleTenantPlugin` and seeds the generic profile in PostgreSQL. For deployment, entries in `OMNY_TENANTS_JSON` accept `id`, owner identity, and optional `type`, `subtype`, `timeZone`, `issuer`, and `audience`. A domain entry requires `ownerSubject` and either `ownerIssuer` or `issuer`. The sample's `003_scheduling.sql` migration creates the typed override table and seeds the customer policy. The Worker demonstrates the seasonal profile on its configured domain.

## Next work

| Order | Deliverable | Expected verification |
| --- | --- | --- |
| 1 | Add trusted tenant provisioning and policy administration. Version schemas and capability IDs, validate writes, audit changes, and roll back by revision. Add a C# generator registration path for scoped handlers after settling the public API. | Cross-language tests for alias consistency, invalid scope and plugin IDs, host authorization, and safe rollout across mixed app versions. |
| 2 | Implement availability and booking with venue time zones, conflicts, cancellations, and retry-safe writes. Emit booking events in the same transaction. | Run equivalent scheduling scenarios on PostgreSQL and D1, with race tests for concurrent booking and tests around season and daylight-saving boundaries. |
| 3 | Implement a D1-compatible durable claim and reuse the shared outbox orchestration where D1 transaction semantics allow. Reuse the durable event envelope and recovery semantics in TypeScript. The Worker has scheduled recovery plus local replay and retention procedures. Production checks for retries, monitoring, and trace delivery remain. | Use Floci for local SQS flows and a deployed environment to verify Lambda event sources, recovery alarms, queue failures, and trace delivery. |
| 4 | Complete PostgreSQL execution through Hyperdrive, tenant database provisioning and migrations, and tests for the managed and pre-existing Postgres paths. | Exercise readiness with credentials, migrations, test DB isolation, and per-tenant database overrides on each host. |
| 5 | Extend Pulumi routing to multiple origins and complete the Cloudflare-only path. Define environment promotion, migration sequencing, and rollback for Pages, CloudFront, Lambda, and Workers. | Compare deployed route behavior with Aspire for precedence, known and unknown domains, and Origin protection. |
| 6 | Establish release and compatibility checks for C# NativeAOT, SharpFlare, Blazor, and TypeScript. Package NuGet and npm libraries and publish Playwright recordings and annotated demos as CI artifacts. | Install packages in clean consumers and run contract tests and each sample against its supported host. |

## Open questions

- **Profile ownership.** Who can assign a type or subtype, and which changes require approval? How do alias ownership, customer moves between types, and domain retirement affect OIDC configuration and in-flight events?
- **Rule lifecycle.** What needs audit and approval, and how quickly must an edit reach every instance? Should future versions support explicit disabling, scheduled activation, or partial field overrides? The current resolver uses whole values and treats absence as inheritance.
- **Plugin contract.** How are capability IDs versioned and retired when older service versions are still running? Which customer customizations warrant a new compiled plugin and which fit a validated policy schema?
- **Route contract.** Should disabled features return 404 or a domain-specific error? How should generated route collisions be diagnosed across templates, and which template constraints can all target hosts honor? Which auth and permission rules are shared across variants?
- **Scheduling semantics.** Which time zone defines a venue's calendar? How are partial seasons, exceptions, DST, lead times, shared resources, and cancellations represented? Which concurrency guarantees can the PostgreSQL and D1 implementations share?
- **Data placement.** Which customers get isolated databases, how are their schemas migrated as a fleet, and what isolation protections apply in shared storage? Can one published policy revision be used across requests and asynchronous event deliveries?
- **CI and integration.** Which checks should gate merges, which private repositories and runners need access to source, and how long should test recordings be retained? How should reusable CI and version pinning evolve when packages are published?
- **Deployment and support.** What are the CI environments, cost limits, production smoke tests, retention periods, and publication approvals? Which production OIDC flows and claims must each host support?
