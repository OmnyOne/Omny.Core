# Omny.Core

Omny.Core is a software factory for domain-focused applications, distinct from Omny.Brand. Infrastructure from code is a core platform principle: portable application contracts and replaceable host adapters let domain code focus on what the application does instead of how or where it runs. The target is to run the same core application code in a single process with SQLite and in-process services, or as a distributed system on AWS, Cloudflare, GCP, or Azure.

ASP.NET Core API and event hosts should be minimal and use convention-over-configuration defaults driven by environment variables. Aspire AppHosts should mostly compose integrations and pass resource configuration to hosts. C# and TypeScript AppHosts should express equivalent stacks through Aspire Polyglot, including applications that mix C# and TypeScript. Shared plugins may be written in either language: C# plugins can run in C# backends or either frontend as NativeAOT WASM; TypeScript plugins can run in TypeScript/JavaScript backends and frontends. A future WASM binding may bring TypeScript plugins to Blazor WebAssembly. Blazor is a frontend target only; Blazor backend hosting is not supported. The libraries should remain composable for factories with different goals.

The visit-book sample has a Blazor WebAssembly frontend and a separate ASP.NET Core API host. The SharpFlare Worker uses the same API library through Cloudflare bindings with D1. These demonstrate selected adapters; the SQLite single-process profile and GCP/Azure deployment profiles are future work.

## Core contribution contract

Omny.Core changes must remain reusable platform capabilities. When a downstream application motivates a change, name and describe the source, tests, samples, branches, commits, and documentation after the generic contract or integration primitive—not after the requesting application. Keep product-specific rules, data, UI, and assertions in that product. Core tests should use neutral fixtures that prove the portable behavior, and samples should demonstrate the framework API without embedding a consumer's identity or terminology.

## Run the sample

Use a current .NET 10 SDK or .NET 11, Aspire CLI 17.0.2 or the latest stable release, Node.js 24+, and Docker. Make sure the `aspire` on your PATH supports `start`, `wait`, and `stop`.

```sh
npm ci --prefix samples/TypeScript
OMNY_GATEWAY_PORT=5080 aspire run --apphost samples/AppHost/Omny.Sample.AppHost.csproj
```

Open `http://localhost:5080`. Aspire starts PostgreSQL and a local AWS service emulator, runs the SQL migrations, and routes the frontend and API through `stack-ready`. The sample sends outbox events through SQS. Floci currently provides the local Cognito, SQS, and DynamoDB endpoints. Local emulator endpoints default to HTTPS; AppHosts that need emulator calls from containers without the Aspire development CA can set `AwsEmulatorDefinition.UseHttpEndpoints` to use Floci's HTTP listener for this local-only integration (the option disables Floci TLS and skips HTTPS certificate wiring for its bootstrap process). The dashboard lists each resource and its logs. See the [sample AppHost](samples/AppHost/Program.cs).

The AppHost supplies the application list, environment values, and enabled options to `AddOmnyApplication`. That exported C# integration creates the local resources, migrations, references, health checks, telemetry, and YARP gateway. The TypeScript AppHost imports the SDK generated from the same integration project and calls the same method; it does not create a second Postgres, local AWS-service, or YARP graph. See the [C# AppHost](samples/AppHost/Program.cs), [TypeScript AppHost](samples/TypeScriptAppHost/apphost.mts), and [shared composition API](src/Omny.Core.Aspire/PolyglotAppHost.cs).

Set `OMNY_ENABLE_CACHES=1` to add Redis and expose DynamoDB through the local AWS-service emulator. The sample routes `/api/*` to ASP.NET Core and `/api/sample/*` to Node through the Aspire YARP resource. Both expose the C# tenant plugin's profile. Set `OMNY_ENABLE_TYPESCRIPT=0` for a C#-only local API. Use `OMNY_FRONTEND=react` after installing the React sample dependencies to select React.

The TypeScript AppHost uses the shared Polyglot composition API for the same mixed services and resources:

```sh
npm ci --prefix samples/React
OMNY_FRONTEND=react OMNY_GATEWAY_PORT=5080 aspire run --apphost samples/TypeScriptAppHost/apphost.mts
```

## Test

```sh
dotnet build src/Omny.Core.slnx
dotnet run --project tests/Omny.Core.Routing.Tests --no-build
dotnet run --project tests/Omny.Core.Postgres.Tests
npm ci --prefix samples/TypeScript
cd tests/e2e
npm ci
npx playwright install chromium
npm test
```

The runner starts an Aspire AppHost with its configured local ports, waits for `stack-ready`, discovers the gateway URL, and stops the AppHost on completion. The AppHost starts its local AWS-service emulator and bootstraps a Cognito user pool for Alice and Bob. The browser tests sign in through Cognito authorization code and PKCE. The visit-book sample verifies both the committed visit and its asynchronous outbox receipt.

Set `OMNY_VIDEO=all` to keep all browser recordings or `OMNY_VIDEO=failure` to keep failed recordings. Add `OMNY_DEMO=1` to create the annotated PNG and WebM alongside the test results. See [sample testing and packaging](docs/testing.md).

## Run the SharpFlare Worker locally

```sh
cd samples/Worker
dotnet build
npm ci
npx wrangler d1 migrations apply DB --local
npx wrangler dev
```

Use the printed localhost URL with `/api/status` and `/api/visits`. POST a plain-text name to record a visit. The checked-in D1 ID is a placeholder for local development. The [SharpFlare SDK](https://github.com/sebastienros/SharpFlare) builds the Wrangler bundle under `build/worker`. Check the upstream NetWasm license before distributing this target.

## Platform and deployment

`AddOmnyApplication` can register a generic Aspire deployment pipeline when the AppHost supplies an application name and deployment options. The current pipeline accepts exactly one publishable static frontend and one or more C# backends, publishes the frontend to a private S3 bucket, builds the backends as Linux ARM64 Native AOT Lambda bootstrap artifacts, and fronts the UI and backend routes with one CloudFront distribution. Backend memory, timeout, globalization mode, environment values, database mode, identity mode, environment references, and Cognito domain prefix are customizable by the consuming AppHost. Managed PostgreSQL is the default when the AppHost declares PostgreSQL: Core creates a private RDS instance and restricts its ingress to the backend security group. AWS uses private subnets with one NAT gateway for outbound OIDC and telemetry; Floci uses its local RDS and Lambda networking. Core packages the declared SQL migrations with each backend, and the shared PostgreSQL migration runner applies them transactionally with advisory locking and checksums before the API begins serving. External database strings remain an explicit alternative; `DatabaseMode.None` disables database provisioning and migration wiring. AWS `IdentityMode.Managed` provisions app-scoped Cognito resources and injects the generic Core OIDC settings; `IdentityMode.External` accepts consumer-provided identity settings and is suitable for local emulators. A fresh managed-identity deployment uses a non-production callback until CloudFront returns its generated hostname, then the Aspire deploy wrapper records that hostname in encrypted local stack configuration and automatically applies the exact Cognito callback in a second update. Generated database and bootstrap-token credentials are Pulumi secrets in the consumer's local encrypted stack configuration, not manifests or source. Native AOT uses invariant globalization by default for the minimal Lambda runtime; consumers requiring culture-aware behavior must supply ICU with their runtime. AWS deployments configure the ADOT Lambda extension to read the packaged collector config and export to X-Ray. The CloudFront request function rewrites extensionless UI routes to the SPA entrypoint while preserving API errors. Local Floci deployment uses the same resource graph through explicit provider endpoints and runs Lambda with each function's declared architecture. Floci stores but does not execute CloudFront Functions, so the deploy-smoke harness applies the equivalent route/header transformation locally. The API origin-secret guard runs in both AWS and Floci; the deterministic local secret is for integration coverage only, not a security boundary.

For the HTTP API Lambda hosting adapter, Native AOT consumers should register `SourceGeneratorLambdaJsonSerializer<OmnyLambdaHttpApiJsonSerializerContext>` as their assembly `LambdaSerializer`. Core supplies the reusable API Gateway v2 request/response context so the hosting adapter does not fall back to reflection.

The named `omny-oidc` client is used for discovery, signing keys, token exchange, refresh, and revocation. It honors `OMNY_OIDC_CONNECT_HOST` when an issuer URL must retain its public/TLS hostname while TCP connects through a different reachable host (for example, across a container boundary). The request URI and TLS hostname remain unchanged. Loopback HTTP provider and callback URLs are allowed in Development; production-like hosts must explicitly set `OMNY_OIDC_ALLOW_LOOPBACK_HTTP=true` to opt in. For a local HTTPS issuer with an untrusted development certificate, `OMNY_OIDC_ALLOW_LOOPBACK_TLS=true` opts into accepting a certificate only when the requested issuer hostname is `localhost` or a loopback IP; it is disabled by default and is not for production issuers.

Use `aspire do <application>-deployment-preview --apphost <path>` to preview, `aspire deploy --apphost <path>` to deploy, and `aspire do <application>-deployment-destroy-preview --apphost <path>` to review stack deletion. Destruction additionally requires `OMNY_DESTROY_CONFIRM` to exactly match the application name. Keep app identity, business routes and environment references in the consumer AppHost; Core owns only portable deployment mechanics. The local Floci provider refreshes Pulumi state before operations because its in-memory service state can be recreated with the AppHost.

- [Architecture handoff: purpose, code structure, integrations, runtime contracts, roadmap, and open questions](docs/architecture-and-roadmap.md)
- [Source integration and CI access](docs/integration.md)
- [Platform design, contracts, and open decisions](docs/platform.md)
- [Forms: versioned forms with C# and TypeScript backends and React and Blazor components](docs/forms.md)
- [SQL naming conventions](docs/sql-schema.md)
- [Shared browser sessions and OpenAPI](docs/auth-and-openapi.md)
- [Pulumi deployment and artifact setup](docs/deployment.md)

See the [platform roadmap](docs/roadmap.md) for tenant customization, planned work, and open decisions.

## License

Copyright (C) 2026-2027 Al Lamarre

Omny.Core is free software, licensed under the [GNU Affero General Public License, version 3 only](LICENSE) (`AGPL-3.0-only`). It comes with no warranty. Third-party dependencies keep their own licenses.
