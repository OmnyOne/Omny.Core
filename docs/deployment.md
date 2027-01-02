# Deployment

## Aspire application pipeline

`AddOmnyApplication` can register a provider-neutral Aspire pipeline for one publishable static C# frontend and one or more C# HTTP backends. The consumer AppHost supplies the application name, application/Core source roots, region, target (`floci` or `aws`), database and identity modes, optional Cognito domain prefix, backend memory/timeout, globalization choice, literal environment, and a map of backend environment names to secret source names. The application name prefixes managed resources and the generated stack name. Keep product routes, project paths, external database values, and tenant/product bootstrap data in the consumer AppHost or its deployment secret inputs; Core accepts only generic OIDC settings.

The pipeline publishes the UI once, compiles each backend with .NET Native AOT for the selected Lambda architecture, renames the executable to `bootstrap`, leaves debug symbols out, uploads one package per backend to a private S3 bucket, packages declared SQL migrations and the collector config, and writes an ignored deployment manifest. `DatabaseMode.Managed` provisions a fresh, private PostgreSQL instance, a dedicated VPC, private DB/backend subnets, security groups that allow PostgreSQL only from backend Lambdas, and one NAT gateway for AWS backend outbound OIDC/telemetry traffic. Floci provisions a local RDS PostgreSQL engine and attaches the Lambda and database to its local VPC network. Generated database passwords are stored as Pulumi encrypted stack secrets in the consumer's ignored local state directory. Before an API serves traffic, the Core PostgreSQL migration runner applies the packaged Core/product scripts using a transaction advisory lock and per-file checksums. `DatabaseMode.Neon` creates a Neon project and stack branch instead, with no VPC, NAT gateway, or RDS instance; see [Neon](#neon). `DatabaseMode.External` takes `OMNY_DATABASE` from the configured secret environment reference and still packages/applies declared migrations; `DatabaseMode.None` creates no database and supplies no migrations. Pulumi creates private S3 storage with CloudFront origin access control, API Gateway HTTP API/Lambda origins, and one CloudFront distribution for the UI and every backend route. AWS uses the ARM64 `provided.al2023` Lambda runtime, active tracing, the ADOT Lambda layer, and the packaged collector config that exports sampled spans to X-Ray. Build memory/timeout and environment references come from the AppHost definition. The graph creates new resources from app-derived identifiers; it does not look up or adopt same-named database/VPC resources, and Lambda functions get generated suffixes so they cannot collide with functions another stack owns.

`IdentityMode.Managed` provisions an app-scoped Cognito user pool, public PKCE client, and hosted-login domain for AWS, then injects the issuer, audience, client ID, callback, login, and logout settings expected by Core's BFF. `SignUp`, `DisplayName`, and `LoginTheme` control who can join and how the sign-in page looks; see [Sign-up and the sign-in page](#sign-up-and-the-sign-in-page). The default domain prefix combines app, stack, and AWS account identifiers; `CognitoDomainPrefix` can override it when a global collision exists. Since Cognito needs the callback URL before CloudFront's generated hostname exists, the deploy wrapper first creates the stack with a non-production placeholder, reads the CloudFront hostname, stores it as local stack config, and applies the exact callback in a second update. This is automatic for `up`; the first fresh-stack preview necessarily shows the placeholder. `IdentityMode.External` leaves issuer/client values to the consumer and is the mode for local identity emulators; `IdentityMode.None` disables managed identity injection. A random one-time bootstrap token is stored as a Pulumi secret and passed only to the backend when configured by the consumer's initial setup route; the consumer owns the initial tenant/profile/user transaction. After bootstrap, set `OMNY_DEPLOY_BOOTSTRAP_ENABLED=false` for one deploy; the wrapper persistently disables the route and removes the encrypted token from stack config. Setting the variable to `true` explicitly re-enables token creation.

Pipeline steps that don't depend on each other run at the same time:

| Step | Waits for |
|---|---|
| `<application>-publish-frontend` | nothing |
| `<application>-pull-build-image` | nothing |
| `<application>-deployment-tools` (`npm ci`) | nothing |
| `<application>-restore-backend-<name>`, one for each backend | nothing |
| `<application>-publish-backend-<name>`, one for each backend | its restore and the build image |
| `<application>-publish-deployment-assets` (writes the manifest) | the frontend and every backend |
| `<application>-deployment-preview` and `-apply` | the manifest and the tools |

Applications usually share referenced projects, so each one builds with its own `--artifacts-path` under `artifacts/<application>/deployment/build/`. When a build fails, Aspire lets the other running builds finish, then fails the pipeline without deploying. Every backend compiles at once, so a machine needs memory for that many Native AOT compilers.

Set `PublicDomain` to serve an AWS deployment from its own domain and every direct subdomain of it, one for each tenant. Core requests a certificate for both names, adds them to the distribution, moves the sign-in URLs there, and gives the backend `OMNY_PUBLIC_DOMAIN`. With `Dns = OmnyDeploymentDns.Cloudflare`, the deployment also creates the DNS records, and needs `CLOUDFLARE_ZONE_ID` and a `CLOUDFLARE_API_TOKEN` with the DNS Edit permission for that zone. It takes over a `CNAME` that points at CloudFront or ACM. Any other record with one of the names stops the deployment before it changes anything, and stays. The default, `Manual`, works with DNS anywhere. Three `CNAME` records are needed, and the `dnsRecords` stack output lists them: the domain and its wildcard point at the distribution, and a validation record proves ownership. With manual DNS, add the validation record before the deployment, or the update waits 15 minutes for it and stops. The distribution and sign-in settings wait for the certificate, so the running site keeps working when that happens. ACM uses the same validation record for every certificate of one domain in one account, and renews the certificate while the record exists. A DNS provider's own proxy must be off for these records. Leave `PublicDomain` empty to keep the distribution's address. The Floci target passes the domain to the backend only.

### Customers' own domains

Set `OMNY_DEPLOY_CUSTOM_DOMAINS=on` in the environment that deploys, or `CustomDomains = true` on the deployment, to also serve domains that customers bring. Core adds a [CloudFront SaaS Manager](https://docs.aws.amazon.com/AmazonCloudFront/latest/DeveloperGuide/distribution-config-options.html) multi-tenant distribution and its connection group, with the same origins, cache behaviors and viewer function as the main distribution, which keeps serving `PublicDomain` and its subdomains. It publishes the IDs to the SSM parameter that `OMNY_CUSTOM_DOMAINS_PARAMETER` names, and lets the backends manage tenants there. The Floci target ignores the setting. AWS prices distribution tenants separately beyond a free allowance.

The application adds domains while it runs, with `Omny.Core.CustomDomains`:

```csharp
var domains = CloudFrontDomainEdge.FromEnvironment(); // null when the deployment has no custom domains
var name = CustomDomainName.Normalize(input, publicDomain);
var records = await domains.RecordsAsync(name, token, cancellationToken); // a TXT and a CNAME for the owner to add
var state = await domains.AdvanceAsync(name, token, cancellationToken);   // call again until it is Live
```

Store a random token for each tenant and domain. Every tenant shares one routing name, so a `CNAME` to it proves nothing about who asked; `AdvanceAsync` does nothing until the caller's token is in the domain's `TXT` record. Bind the domain to the tenant only once the state is `Live`, and call `RemoveAsync` until it returns true. Nothing runs in the background: a domain moves on only when the application calls, including the step that attaches the issued certificate, without which the domain has no HTTPS. Domains need a `CNAME`, so a bare apex such as `customer.com` works only at a DNS provider that answers a `CNAME` query for it.

Turning the setting off deletes the distribution. Remove every tenant first: CloudFront refuses to delete a distribution that has tenants.

Run `aspire deploy --apphost <apphost.csproj>` to publish and apply. Run `aspire do <application>-deployment-preview --apphost <apphost.csproj>` to apply no changes and review the Pulumi preview. `aspire do <application>-deployment-destroy-preview --apphost <apphost.csproj>` is also non-destructive and enumerates the complete stack deletion. For an actual deletion, first check the active AWS account and region, save/review the entire destroy preview, then set `OMNY_DESTROY_CONFIRM` to exactly the consumer's application name and run `aspire do <application>-deployment-destroy --apphost <apphost.csproj>`. The confirmation guard does not replace review of the preview. Pulumi state, generated manifests, binaries, and local passphrases live under the consumer's ignored `.aspire-deployment-state/` or `artifacts/<application>/deployment/` directories; preserve their recovery value and never commit them.

The `floci` target routes the AWS provider to the local Floci endpoint and refreshes Pulumi state before operations because Floci service data is memory-backed and can disappear when its container is recreated. Floci runs ARM64 Lambda artifacts with their declared architecture. It stores CloudFront Function associations but does not execute them; a consumer's local browser demo must apply the exact needed viewer-request transformations in a test proxy while still sending requests through the distribution. Deployed functions reach the emulator through its Docker network alias, `aws-local`, because `localhost` and `host.docker.internal` do not work from containers on every host; an emulated identity provider needs `OMNY_OIDC_CONNECT_HOST=aws-local` for the same reason. Floci also does not round-trip some empty CloudFront origin defaults. Core ignores only those response-only fields for the Floci provider; AWS continues to manage the complete origin configuration. The local origin secret is deterministic and exists to exercise request/header wiring, not to create a security boundary.

### Lambda architecture and build hosts

`Architecture` selects ARM64 or x64. The default is ARM64, except for a Floci deployment from a Linux x64 host, which uses x64 so that Lambda containers run without CPU emulation. Linux x64 hosts, including common CI runners, restore on the host and cross-compile against an older glibc in a trimmed copy of Microsoft's .NET build image, which holds only clang, lld, llvm-objcopy and the target's root file system; the compile step has no network access. Linux ARM64 hosts building ARM64 also restore on the host and compile with no network access, in Amazon Linux 2023 with only clang, binutils and zlib added. Other builds run inside the AWS build image for the target architecture. The .NET SDK that a Linux host mounts must be Microsoft's build; one packaged by a newer distribution needs a newer glibc than the image has. Both paths produce a `bootstrap` executable for `provided.al2023`.

The `native-cross-image.yml` workflow builds the trimmed images from [deploy/native-cross](../deploy/native-cross), checks that each produces the same binary as its source image, and publishes them to `ghcr.io/omnyone/omny-native-cross`. Deployments pin them by digest. To take Microsoft's updates, change the source digests in the workflow, run it, and copy the published digests into `NativeBuild.cs`. The ARM64 host image works the same way, through `native-arm64-image.yml` and [deploy/native-arm64](../deploy/native-arm64).

### Background events

Set `EventBackend` to the name of one backend to deliver durable events after deployment. The pipeline deploys the same package a second time as an SQS consumer and as a recovery function, selected by `OMNY_EVENT_CONSUMER`. A backend opts in by ending `Program.cs` with `await app.RunOmnyAsync()`, which serves HTTP by default and handles queue batches or recovery sweeps in those functions. The deployment adds the queue, its dead-letter queue, log-driven recovery, a daily sweep, and alarms. Leave `EventBackend` unset for applications without events. See [Durable events](#durable-events) for delivery guarantees.

### Deployment profiles

Set `OMNY_DEPLOY_PROFILE` for the AppHost, or `Profile` in the deployment definition, which wins. An explicit `DatabaseMode` also overrides the profile.

| | `standard` (default) | `minimum-cost` |
| --- | --- | --- |
| Database on AWS | Private RDS with 7-day backups, deletion protection, and a final snapshot | Neon project that scales to zero |
| Network | VPC with private subnets and a NAT gateway | None |
| API origin | API Gateway | Lambda function URL |
| Alarms | Errors, throttles, and latency for every function; queue age and dead letters; sweep finds | API errors, recovery errors, dead letters, and sweep finds |
| Fixed cost | Roughly $50 a month, mostly NAT and RDS | None within the AWS and Neon free allowances |

Both profiles sweep the outbox once a day. The sweep is a backstop, so running it more often would only hide faults and keep the database awake.

A function URL is public, like an API Gateway endpoint. CloudFront adds the origin secret and the application rejects requests without it, but such requests still count as Lambda invocations. What `minimum-cost` gives up is API Gateway's request throttling, a private database network, and early-warning alarms. An RDS instance's deletion protection must be turned off before its stack can be destroyed.

### Neon

`DatabaseMode.Neon` needs no private network. Set `NEON_API_KEY` and `OMNY_NEON_ORG_ID`. `OMNY_NEON_PROJECT` defaults to the application name and `OMNY_NEON_REGION_ID` to `aws-<region>`. `OMNY_NEON_PG_VERSION` defaults to 19, the same major version that Aspire runs locally. Neon cannot upgrade a project in place, so changing the version later replaces the database; move the data first. Functions connect over TLS through Neon's pooler and run outside a VPC. The database resource is protected, so a stack cannot delete it until `protectNeonProject` is set to `false`.

A second stack can run on a copy of the first one's data. Give it the same `OMNY_NEON_PROJECT` and set `OMNY_NEON_PARENT_BRANCH_ID` to the branch to copy. Core branches once, when the stack is created; restore the branch from its parent to refresh the copy. Set `OMNY_DEPLOY_APPLICATION_EMAIL=off` so that the copy cannot email the people in the data. The application then gets no sender and cannot add sign-in accounts, while Cognito still sends sign-in codes.

Set `AlertEmail` to send alarms to an address through SNS; AWS first emails it a confirmation link. CloudWatch's free allowance covers ten standard alarms per account. With `minimum-cost` and low traffic, S3 storage and requests are what remains outside the free allowances.

### Email

`IEmailSender` in `Omny.Core.Email` separates messages from the provider. Development captures messages without sending them. For AWS, set `EmailFrom` to an address or domain identity already verified in SES and, if it is in another region, `EmailRegion`; the pipeline then grants the functions permission to send only from that identity. The deployment does not create or change an SES identity. When a deployed application has no sender configured, sending fails with a clear configuration error instead of silently dropping mail. `EmailRejectedException` means that the provider will never accept the message; retry any other failure.

### Shared deployment state

State is stored on the local machine by default, which suits Floci and one-person previews. For AWS deployments from CI or several machines, set `OMNY_PULUMI_STATE_BUCKET` and, when it differs from the deployment region, `OMNY_PULUMI_STATE_REGION`. Run `node run.mjs init-state` in `deploy/` once to create the private, versioned bucket. The first stack operation, including a preview, then stores a random passphrase in an SSM `SecureString` parameter named `/omny/<application>/<stack>/pulumi-passphrase`, and later operations read it from there. To preview without writing anything to AWS, leave the bucket unset and use local state. Losing the parameter makes the stack's encrypted values unreadable, so do not delete it while the stack exists.

The Aspire pipeline is separate from the route-manifest sample below, which documents the older Cloudflare Pages/Neon deployment adapter. Do not confuse its outputs or prerequisites with the AppHost deployment profile.

The current Pulumi sample reads an AppHost route manifest and creates a Cloudflare Pages project, an AWS API Gateway HTTP API backed by Lambda, and a CloudFront distribution that fronts both. Each API origin in the manifest can target that managed C# API or an HTTPS endpoint configured in `OMNY_API_ORIGINS_JSON`. This is one implemented deployment adapter within the Omny.Core software factory; it does not define the full target cloud surface. The factory direction is to preserve core application code while selecting a provider-appropriate distributed topology on AWS, Cloudflare, GCP, or Azure. GCP and Azure profiles and the single-process SQLite profile remain planned work. Pulumi provisions cloud resources. Wrangler uploads the frontend and, for the Cloudflare target, the Worker. Run the database migration as a release step before directing traffic to the new API.


## Sign-up and the sign-in page

These settings of `OmnyDeploymentDefinition` apply to `IdentityMode.Managed`. They change the existing user pool in place.

| Setting | Effect |
| --- | --- |
| `SignUp` | `Open` (default) lets anyone create an account. `Invitation` leaves that to the application, and needs `EmailFrom`. |
| `DisplayName` | The name in the subject, text, and sender of sign-in emails. |
| `LoginTheme` | Turns on managed login with your colors and optional SVG logo and icon. Google and Apple come before the email form. |
| `EmailFrom` | Cognito sends its emails through SES, and people can sign in with a code from their email instead of a password. The sender's domain must be a verified SES identity. |

With `EmailFrom`, backends get `OMNY_USER_POOL_ID` and permission to create accounts. Call `ISignInAccounts.EnsureAsync` when the application invites someone. It creates an account without a password, so the first sign-in is a code sent to that address. It does nothing for a tenant with its own identity provider.

To add a provider, set all of its values when you deploy. Leave them all out to do without it.

| Provider | Environment variables | Return URL to register |
| --- | --- | --- |
| Google | `OMNY_GOOGLE_CLIENT_ID`, `OMNY_GOOGLE_CLIENT_SECRET` | `<cognitoLoginUrl>/oauth2/idpresponse` |
| Apple | `OMNY_APPLE_SERVICES_ID`, `OMNY_APPLE_TEAM_ID`, `OMNY_APPLE_KEY_ID`, `OMNY_APPLE_PRIVATE_KEY` | `<cognitoLoginUrl>/oauth2/idpresponse` |

Cognito's own sign-up setting covers only accounts with a password or code: it would still create an account for anyone who arrives from Google or Apple. So with a provider, `pre-sign-up.mjs` runs as a Cognito trigger. It refuses an address that the provider has not verified, adds the provider to an account that already has the address, and otherwise follows `SignUp`. Cognito reports an error the first time it adds a provider to an account, and the browser callback answers it by starting the sign-in once more.

Set `RequireVerifiedEmail` in `AddOmnyAspNetCore` to refuse a browser session unless the ID token has `email_verified`. It applies to every tenant's provider. Cognito never signs in a person whose address is unconfirmed, and keeps the old address until a changed one is confirmed.

## Export the AppHost routes

From the repository root:

```sh
mkdir -p deploy/.work
export OMNY_ROUTE_MANIFEST="$PWD/deploy/.work/routes.json"
OMNY_EXPORT_ROUTES_ONLY=1 OMNY_EXPORT_TYPESCRIPT=1 dotnet run --project samples/AppHost
```

The manifest contains ordered paths, origin names, and the frontend flag. Set `OMNY_EXPORT_TYPESCRIPT=1` to include TypeScript API routes in the C# AppHost export without starting that process. Omit it for the managed C# API only; `OMNY_ENABLE_TYPESCRIPT=0` also disables the TypeScript service during a normal local run. The TypeScript AppHost exports the same route-manifest shape from its route declarations:

```sh
export OMNY_ROUTE_MANIFEST="$PWD/deploy/.work/routes-typescript.json"
npm run export-routes --prefix samples/TypeScriptAppHost
```

Both manifests can be used as Pulumi's `OMNY_ROUTE_MANIFEST`. The route fixture verifies that the TypeScript export has the same ordered origins and patterns as the current mixed C# AppHost graph.

## Default AWS and Pages target

Set `OMNY_PULUMI_STATE_BUCKET` to an existing private S3 bucket. The wrapper uses its `s3://` backend by default. Set `OMNY_PULUMI_BACKEND` to override it and `OMNY_PULUMI_STACK` to select a stack. Use AWS and Cloudflare provider credentials, `AWS_REGION`, `CLOUDFLARE_ACCOUNT_ID`, `OMNY_PAGES_PROJECT`, `OMNY_PUBLIC_DOMAIN`, and `OMNY_ACM_CERTIFICATE_ARN` (an ACM certificate for the public domain in us-east-1). The PostgreSQL connection needs to be reachable from Lambda. For a private database, set comma-separated `OMNY_VPC_SUBNET_IDS` and `OMNY_VPC_SECURITY_GROUP_IDS` for an existing VPC with database access and any outbound access OIDC needs.

The managed C# API origin is named `api` by default. Every other API origin name in the route manifest requires a corresponding HTTPS base URL in `OMNY_API_ORIGINS_JSON`, for example `{"typescript":"https://typescript-api.example.com"}`. URLs may include a base path, but must use a DNS hostname on HTTPS without credentials, a nonstandard port, query, or fragment. Set `OMNY_MANAGED_API_ORIGIN` only when the managed C# API has a different name in the manifest. On AWS, Pulumi adds the encrypted `originSecret` as a custom header to each API origin. Configure each external API's `OMNY_ORIGIN_SECRET` runtime setting with the same value; the sample TypeScript host checks it and the CloudFront supplied tenant-domain header, then sends both to internal C# API calls. Mixed C#/TypeScript CloudFront routing is covered by local configuration checks but still needs a live deployment test. The current Aspire deployment pipeline is documented separately in the [README](../README.md); Floci stores but does not execute CloudFront Functions, so a local browser demo must emulate their request header and SPA path rewrites.

Publish the API host for a Linux ARM64 environment compatible with Amazon Linux 2023. The ZIP must contain the executable `Omny.Sample.ApiHost`, its publish output, and the executable [run.sh](../deploy/run.sh) at its root. Use the Lambda Web Adapter ARM64 layer ARN for the selected region in `OMNY_LAMBDA_ADAPTER_LAYER_ARN` and pass the archive path in `OMNY_LAMBDA_ZIP`. [Lambda Web Adapter ZIP configuration](https://github.com/aws/aws-lambda-web-adapter#zip-packages)

```sh
# Run the publish on a compatible Linux ARM64 build agent with the AOT toolchain.
dotnet publish samples/ApiHost -c Release -r linux-arm64 -p:PublishAot=true -p:RuntimeFrameworkVersion=10.0.16 -o deploy/.work/lambda
cp deploy/run.sh deploy/collector.yaml deploy/.work/lambda/
(cd deploy/.work/lambda && zip -qr ../lambda.zip .)
export OMNY_LAMBDA_ZIP="$PWD/deploy/.work/lambda.zip"

cd deploy
npm ci
pulumi login "s3://$OMNY_PULUMI_STATE_BUCKET"
pulumi stack init "$OMNY_PULUMI_STACK"    # first deployment only
# Either use an externally managed database:
pulumi config set database --secret      # prompt for the Npgsql connection string
# Or omit database and configure a Neon project/branch below.
pulumi config set originSecret --secret  # prompt for a high-entropy shared secret
npm run plan
npm run deploy
```

For Pulumi-managed Neon on the AWS target, omit the `database` setting and set encrypted `neonApiKey` plus `neonOrgId`, `neonRegionId`, and `neonProjectName`. The branch defaults to `omny-<stack>` and can be set with `neonBranchName`. Optional settings are `neonDatabaseName` (`neondb`), `neonRoleName` (`neondb_owner`), `neonMinCu` (`0.25`), `neonMaxCu` (`2`), `neonSuspendTimeoutSeconds` (`300`), and `deleteNeonProjectOnDestroy` (`true`). The resource reuses a single exact-name project and matching branch when present, waits for Neon operations, and exports `neonProjectId` and `neonBranchId`. Its pooled connection URI flows to Lambda and event delivery as a Pulumi secret. Production and prod stacks are protected from accidental resource deletion by default; set `protectNeonProject` explicitly to override that behavior. A resource deletes a branch or project only when it created that resource. The AWS route-manifest deployment and Neon provisioning still need a live-account preview and deployment.

Pulumi also provisions a Cognito user pool, a public OAuth authorization-code app client, and a managed-login domain for either deployment target. The client is configured for `openid`, `email`, and `profile` scopes and an exact `https://<OMNY_PUBLIC_DOMAIN>/auth/oidc/callback` callback and `/` logout URL. The public client has no secret and uses PKCE. `cognitoDomainPrefix` can override the default prefix derived from `OMNY_PAGES_PROJECT` and the Pulumi stack; Cognito requires this prefix to be globally available. Outputs include `cognitoUserPoolId`, `cognitoClientId`, `cognitoIssuer`, and `cognitoLoginUrl`. AWS Lambda receives the issuer, client ID, callback, hosted-login URL, and logout URL through its environment; per-tenant issuer/audience and OAuth settings can override these defaults. The ASP.NET Core host implements the authorization-code callback/BFF, provider refresh, local session rotation, and hosted logout. An AWS account preview, hosted-domain availability, and live callback sign-in still need verification.

AWS deploys also create CloudWatch alarms for Lambda errors and throttles, duration above 80% of the function timeout, SQS messages older than five minutes, and visible dead-letter messages. Set optional `alarmTopicArn` to an SNS topic ARN in the same AWS region to send alarm actions. Without it, alarm state is available in CloudWatch but no notification is sent. `alarmNames` is exported for operator setup. Validate these thresholds and confirm SNS delivery in a deployed account.

Set encrypted Pulumi config `tenants` to a JSON object keyed by public domain when supplying tenant mappings through deployment configuration. Each entry requires `id`, `ownerSubject`, and an `ownerIssuer` or `issuer`. Include `issuer` and `audience` to override the default Cognito trust for a tenant, and optional `type`, `subtype`, and IANA `timeZone` for features. With no configured mapping the API looks for the domain in the tenant configuration database. CloudFront overwrites the tenant header, injects the API origin credential for each API route, and disables caches for both UI and API paths. Configure DNS to point to the `dnsTarget` output.

Build one frontend and deploy its entire PWA web root to Pages. Use Node.js 24 or later for the release asset generator. Both builds emit revalidation headers and immutable paths for tenant modules. A Release publish of the Blazor sample runs a validation hook that checks its generated index references existing fingerprinted tenant loader and Blazor bootstrap files and that every published `_framework` asset has a content fingerprint; this check is also run by `dotnet publish` below.

When a new service worker installs, it calls `skipWaiting`, then claims clients. Existing controlled tabs reload once on `controllerchange` and load the new uncached root and fingerprinted shell. Blazor and React Playwright tests check this update behavior against successive release responses; deployed Pages and CloudFront cache headers still need live verification.

```sh
dotnet publish samples/Blazor -c Release
npx wrangler pages deploy samples/Blazor/bin/Release/net10.0/publish/wwwroot --project-name "$OMNY_PAGES_PROJECT" --branch main
```

```sh
npm ci --prefix samples/React
npm run build --prefix samples/React
npx wrangler pages deploy samples/React/dist --project-name "$OMNY_PAGES_PROJECT" --branch main
```

Run the PostgreSQL migration project with `OMNY_DB_NAME=visits`, `OMNY_DB_SCRIPTS` set to the absolute path to `samples/Api/migrations`, and `OMNY_DATABASE` supplied by the release environment. Add `OMNY_POSTGRES_ADMIN` to create the database when needed. Provisioning VPCs, production cache resources, and automatic release migrations are follow-up work.

### Separate PostgreSQL connections

The ASP.NET Core host reads domain data and its outbox through `OMNY_DATABASE`. Set `OMNY_PLATFORM_DATABASE` on that host to point tenant definitions, role grants, and browser sessions to an existing shared PostgreSQL database. With the setting omitted, those tables use the domain primary connection.

For a split visit-book installation, give the platform migration run scripts `004_tenants.sql` through `007_revoke_auth_sessions.sql`, and give the domain run scripts `001_visits.sql` through `003_scheduling.sql`. Keep the original filenames and contents so migration checksums remain valid. The standard sample runs all seven scripts against one database. The TypeScript sample still uses its existing shared database configuration.

Both runs can use the original scripts directory. Set `OMNY_DB_MIGRATIONS` to a comma separated list of filenames for each run:

| Database | `OMNY_DB_MIGRATIONS` |
| --- | --- |
| Platform | `004_tenants.sql,005_auth_sessions.sql,006_session_cleanup.sql,007_revoke_auth_sessions.sql` |
| Domain | `001_visits.sql,002_outbox.sql,003_scheduling.sql` |

Omit the variable to apply the entire directory. The runner validates the selection before connecting and applies selected files in filename order.

For either checked-in Aspire AppHost, set `OMNY_PLATFORM_DB_NAME=omny_platform` to create a second database on the configured PostgreSQL server, run platform and domain migrations separately, pass `OMNY_PLATFORM_DATABASE` to the C# API, and make readiness wait for both migration resources. The C# AppHost applies the same connection and migration model. When unset, each AppHost runs all six migrations against the original shared database. External PostgreSQL test runs create both databases with the same per-run suffix when the admin connection is configured.

For an existing database, the migration runner uses `OMNY_MIGRATION_DATABASE` when supplied, falling back to `OMNY_DATABASE`. This lets a deployment use a direct PostgreSQL connection for migrations and a pooled connection for runtime traffic. `OMNY_POSTGRES_ADMIN` continues to select the database creation path and takes precedence when set.

## Cloudflare target

Set `OMNY_DEPLOY_TARGET=cloudflare`, `OMNY_D1_DATABASE`, `OMNY_PUBLIC_DOMAIN`, and `CLOUDFLARE_ZONE_ID`, alongside the Pages and state backend settings. First deploy without `OMNY_WORKER_NAME` to provision Pages and D1. Deploy the published Blazor files as above.

Make a deployment copy of the Worker's Wrangler configuration beside the sample configuration. Replace the D1 placeholder ID with the `databaseId` stack output, set its database name to `OMNY_D1_DATABASE`, set the Worker name, and set `OMNY_TENANT_DOMAIN` to the public domain. Apply migrations with `wrangler d1 migrations apply DB --remote --config <deployment-config>` and deploy with `wrangler deploy --config <deployment-config>`. Set `OMNY_WORKER_NAME` to that deployed script name and run Pulumi again to add the Worker routes. Keep credentials in provider configuration rather than Wrangler vars.

The Worker configuration schedules D1 outbox recovery every five minutes. Local smoke tests use Wrangler's scheduled-event test route to verify receipt delivery and dead-lettering after five failed attempts, then exercise the operator CLI's replay and retention commands. With the deployed Wrangler config selected in `OMNY_WRANGLER_CONFIG`, inspect rows, replay one dead-lettered UUID, or purge rows older than the chosen age:

```sh
export OMNY_WRANGLER_CONFIG="$PWD/deploy/.work/wrangler.production.jsonc"
node samples/Worker/tools/outbox.mjs list --remote
node samples/Worker/tools/outbox.mjs replay <dead-lettered-event-uuid> --remote
node samples/Worker/tools/outbox.mjs purge 90 --remote
```

Replay resets the selected dead-letter row for the next scheduled attempt. Purge removes only rows older than the requested 1–3650 days that are already sent or dead-lettered; pending events are retained. Production monitoring and full-topology verification remain open.

These deployment definitions are intended for preview and iteration. No live cloud deployment has been performed for the sample.

## Durable events

On the same Linux ARM64 build agent, publish the event runtime and package it separately.

```sh
dotnet publish samples/EventHost -c Release -r linux-arm64 -p:PublishAot=true -p:RuntimeFrameworkVersion=10.0.16 -o deploy/.work/events
mv deploy/.work/events/Omny.Sample.EventHost deploy/.work/events/bootstrap
cp deploy/collector.yaml deploy/.work/events/
(cd deploy/.work/events && zip -qr ../events.zip .)
export OMNY_EVENT_LAMBDA_ZIP="$PWD/deploy/.work/events.zip"
```

Pulumi creates a default SQS queue and consumer Lambda, a dead-letter queue, and a recovery Lambda with a daily sweep. To route named events to separate consumers, set `OMNY_EVENT_HANDLERS`, for example `{"receipts":{"events":["visits.recorded.v1"]}}`. Each mapping creates one queue, one dead-letter queue, and one event-source mapping with partial batch failure reporting. A handler entry can select a different ZIP using `zip`. With no mappings configured, every event goes to the default handler. An event maps to at most one queue. Subscribers registered within that handler can fan out inside its transaction.

A visit and its outbox row commit together. The API Lambda flushes after the request handler completes. An SQS consumer also flushes after its batch, including follow-up events committed by successful handlers in a partially failed batch. A successful send is recorded in the same transaction that claimed the outbox row. Delivery is at least once because a process can fail between the SQS send and the PostgreSQL update. The consumer inbox deduplicates by consumer and envelope ID in the same transaction as handler writes. Non-transactional side effects still need an idempotency key. The D1 sample writes the visit and D1 outbox row atomically and processes its receipt locally. The AWS recovery job drains PostgreSQL only.

Requests return `X-Request-ID`. Local events use that ID as their source. In Lambda, the web adapter-supplied invocation ID is the source, and handlers receive their Lambda invocation ID in `EventDelivery` for follow-up events. Use a current Lambda Web Adapter with the `x-amzn-lambda-context` header. The event envelope's own ID is stable across delivery attempts and distinct from the request or invocation ID.

### Recovery triggers and cost

When publication fails, a flush is interrupted, or an invocation still has pending rows, the Lambda logs `OMNY_OUTBOX_RECOVERY_REQUIRED source_id=<Lambda request ID> reason=<reason>`. API 5xx responses, request exceptions, and SQS handler failures also emit the signal. Individual SQS handler failures log `OMNY_EVENT_HANDLER_FAILED` with the invocation and SQS message IDs.

CloudWatch Logs subscriptions on the API and consumer log groups invoke the recovery Lambda for this marker or a Lambda text `REPORT` with an error or timeout. The invocation parses and deduplicates the source IDs and queries only committed pending rows for those IDs. It retries if targeted work remains. The recovery Lambda's own log group is excluded from subscriptions. EventBridge Scheduler runs one sweep a day (09:00 UTC) as a backstop if a signal is missing or retries run out. A healthy system leaves the sweep nothing to do. When it does publish events, it logs `OMNY_OUTBOX_SWEEP_RECOVERED count=<n>`, and a metric filter raises an alarm so that the cause is investigated. The sweep fails, and raises the error alarm, when it cannot send everything it finds. A 5xx generated outside the Lambda has no application log, so recovery in that case relies on the Lambda report or the sweep. Set `OMNY_OUTBOX_LOG_RECOVERY=0` to keep the sweep without the log subscriptions.

The trigger can run at no incremental charge within AWS's monthly free allowances. A daily sweep invokes Lambda about 30 times a month, and lets a scale-to-zero database stay idle. AWS lists 14 million monthly EventBridge Scheduler invocations, 1 million Lambda requests and 400,000 GB-seconds, 5 GB for CloudWatch Logs, and 1 million SQS requests in its free allowances. An idle queue still receives about 260,000 polls a month from its consumer. Log ingestion, Lambda execution and retries, SQS usage, and infrastructure such as NAT or PostgreSQL can incur charges. The deployment retains these Lambda logs for seven days. [EventBridge pricing](https://aws.amazon.com/eventbridge/pricing/) · [Lambda pricing](https://aws.amazon.com/lambda/pricing/) · [CloudWatch pricing](https://aws.amazon.com/cloudwatch/pricing/) · [SQS free allowance](https://aws.amazon.com/sqs/faqs/)

## OpenTelemetry

The AppHost sets the root trace sampling rate through `WithTelemetryOptions`. In the sample, `OMNY_TRACE_SAMPLING_RATE` overrides the default of `0.1`. The local .NET and Node servers use the Aspire dashboard's OTLP endpoint and parent-based ratio sampling. The exported manifest carries the same rate to Pulumi. The outbox stores W3C trace context for correlation across dispatch and consumption. `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT` sends traces somewhere other than the shared endpoint.

Statements run through `ISql` add a client span to the current trace, with the query text, the number of rows returned, and a hash of the parameters. The hash uses a key that each process generates, so it can show that a query repeated but not what its values were. Statements outside a trace, such as outbox polling, add none. Lambda hosts leave these spans out, because they export each span as it ends. Put values in parameters, because the query text is exported.

AWS defaults to the ARM64 ADOT collector extension and exports sampled spans to X-Ray. Include [collector.yaml](../deploy/collector.yaml) at the root of both Lambda ZIPs. Both functions use the local OTLP HTTP receiver, and the deployment grants the X-Ray exporter write permissions. Set `OMNY_ADOT_COLLECTOR_LAYER_ARN` when using a different collector version or account/partition. Lambda tracing requires outbound connectivity to X-Ray, including from a VPC. The Worker uses Cloudflare's observability configuration independently of AWS.
