# Platform roadmap

The first tenant-customization slice is in the scheduling sample. It uses the same C# API library on ASP.NET Core with PostgreSQL and SharpFlare with D1. The TypeScript library implements the same scope order and supports scoped handlers on exact method and path pairs.

## Tenant customization

The host resolves a trusted request domain to a tenant profile containing its stable ID and optional type and subtype. A subtype is qualified by its parent type. Domains that alias a tenant use the same profile. Keep the stable ID as the key for OIDC, data isolation, events, and tenant database lookup. Treat the profile as an input to feature selection.

Look up each feature independently in this order. The first row with a value wins.

| Priority | Scope key | Example |
| --- | --- | --- |
| 1 | `tenant/<id>` | A particular club uses a 75-minute slot and stays open year-round. |
| 2 | `subtype/<type>/<subtype>` | Seasonal tennis opens from April through October. |
| 3 | `type/<type>` | Tennis offers court previews and uses 60-minute slots. |
| 4 | `default` | Generic scheduling uses 30-minute slots. |

Scope components are case-sensitive. Both languages encode percent characters as `%25` and slashes as `%2F`. Within one scope, a configured value takes precedence over a code registration. A tenant-scoped code registration therefore beats a type-scoped database override. Each value is a complete policy. Missing scopes fall through, duplicate registrations are errors, and a failed configuration lookup propagates. The same rule applies to any typed feature, including availability, cancellation, or communication policy.

Use compiled plugins for behavior and typed database rows for editable settings. Compose plugins in the host or shared application library and register them by scope or by a stable capability ID. When the database needs to select executable behavior, resolve a policy containing a capability ID and look it up in a host-owned registry. Reject unrecognized IDs and invalid settings. This lets settings change independently of deployed binaries and keeps the execution path compatible with AOT. Store shared policy in the application's configuration database and query only the keys applicable to the resolved tenant. Tenant business queries still use the tenant's connection and tenant ID.

### Routes

Register one host route per method and template, with a single authentication requirement, then resolve the handler by tenant scope. In C#, use `TenantResolver<ApiHandler>` with `MapTenant`. In TypeScript, pass `scope` to `defineApi`; `createApi` groups registrations for the same method and exact path and rejects conflicting authorization settings. A route without an applicable handler returns 404 after applicable host authentication. Use a stable route with a configured capability ID when an operator needs to change its handler. Gateway and CDN routing continue to send the route to its application's origin. Tenant type and handler selection confer no access privileges.

The sample exposes two read-only endpoints:

- `GET /api/scheduling/rules` returns the effective rule and its scope for the resolved tenant.
- `GET /api/scheduling/courts/2027-01-15` dispatches the court preview to the tennis, seasonal, or customer handler. The same date is closed for seasonal tennis and open for the all-year and customer examples.

Through the Aspire gateway, use `localhost` for seasonal tennis, `127.0.0.1` for the customer override, `all-year.example.test` for all-year tennis, and `generic.example.test` for the generic policy. Set the request's `Host` header to exercise the example domains locally. Configure the ASP.NET Core sample with `Omny__Domains__<domain>=<id>` and `Omny__TenantProfiles__<id>__Type` / `Omny__TenantProfiles__<id>__Subtype`. Deployment entries in `OMNY_TENANTS_JSON` accept optional `type` and `subtype` fields. The sample's `003_scheduling.sql` migration creates the typed override table and seeds the customer policy. The Worker demonstrates the seasonal profile on its configured domain.

## Next work

| Order | Deliverable | Expected verification |
| --- | --- | --- |
| 1 | Add a trusted tenant profile directory and policy administration. Version schemas and capability IDs, validate writes, audit changes, and roll back by revision. Add a C# generator registration path for scoped handlers after settling the public API. | Cross-language tests for alias consistency, invalid scope and plugin IDs, host authorization, and safe rollout across mixed app versions. |
| 2 | Implement availability and booking with venue time zones, conflicts, cancellations, and retry-safe writes. Emit booking events in the same transaction. | Run equivalent scheduling scenarios on PostgreSQL and D1, with race tests for concurrent booking and tests around season and daylight-saving boundaries. |
| 3 | Reuse the durable event envelope and recovery semantics in TypeScript. Add a durable D1 consumer, retention and dead-letter procedures, and production checks for per-event Lambda mapping, retries, and X-Ray sampling. | Use Floci for local SQS flows and a deployed environment to verify Lambda event sources, recovery alarms, queue failures, and trace delivery. |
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
- **Deployment and support.** What are the CI environments, cost limits, production smoke tests, retention periods, and publication approvals? Which production OIDC flows and claims must each host support?
