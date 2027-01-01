# Agent instructions

Omny.Core is a reusable application framework. Keep all changes generic and useful to multiple consumers.

- Name code, tests, migrations, samples, branches, commits, and docs for the framework capability or integration contract—not for a downstream product that motivated the work.
- Do not add a consumer's product name, domain vocabulary, routes, schemas, fixtures, or acceptance criteria to Core. Keep product-specific behavior and data in the consuming repository.
- Use neutral sample fixtures to prove framework behavior. A sample can exercise an integration contract, but should not become a shadow implementation of a consumer application.
- Prefer the smallest portable contract and a matching Core-owned regression test. Keep consumer tests focused on consumer behavior; do not move product rules into Core to make a framework abstraction appear generic.
- Before committing, inspect the full diff and search new/changed files for consumer-specific names or concepts. Branch and commit messages must describe the generic capability.
- Aspire deployment primitives belong here only when they express a reusable contract: one static frontend, routed backend artifacts, target selection, region, generic environment references, and resource lifecycle. Application identity, project paths, business routes, OIDC/database values and product-specific deployment choices must be supplied by the consumer AppHost. Keep provider details generic and test with neutral fixtures.
- Deployment database support must be consumer-configurable and generic. Managed PostgreSQL resources use app-derived identifiers, private networking, encrypted local Pulumi secret inputs, and only backend security-group ingress; external connections must stay an explicit secret environment reference. Package and apply ordered SQL migrations through Core's shared runner with locking/checksum behavior, and test that contract in Core and the target emulator.
- Deployment identity support must be consumer-configurable and generic. Managed AWS identity uses app-scoped Cognito resources and Core's OIDC environment contract; external identity values stay consumer-owned secret references. A generated CloudFront callback requires a two-phase deploy that first creates the distribution and then applies its exact callback URL. Keep first-tenant/product bootstrap logic in the consumer.
- Floci Lambda tests must run functions using their declared architecture so locally published artifacts exercise the same CPU architecture as the configured deployment target.
- Native AOT artifacts use invariant globalization by default to run in the minimal Lambda OS image. If a consumer opts out, they must provide the ICU libraries/config needed by the runtime and verify that path locally.
- AWS ADOT deployment must set `OPENTELEMETRY_COLLECTOR_CONFIG_URI` to the packaged collector configuration and retain X-Ray exporter permissions/tracing.
- CloudFront must route extensionless UI paths to the SPA entrypoint without converting API 403/404 responses into successful HTML. Floci stores but does not execute CloudFront Functions; local deployment demos must explicitly emulate only those edge request rewrites/headers. The API origin-secret guard is AWS-only, so Floci is not a security boundary.
- Native AOT HTTP API hosts must register the source-generated API Gateway v2 serializer context; do not rely on reflection-based event serialization.
- OIDC TLS validation must remain enabled by default. Any local-emulator certificate exception must be explicit, narrowly restricted to loopback issuer hostnames, and documented as unsuitable for production.
- Run the affected Core checks and record exact commands and results in the handoff. Do not claim unavailable checks passed.
- Do not publish, deploy, or change shared external resources unless the user explicitly authorizes that action.
