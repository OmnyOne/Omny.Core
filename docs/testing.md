# Sample testing and packaging

Run the browser setup in the [README](../README.md). The sample owns its scenarios under `samples/Blazor/tests`, `samples/React/tests`, and `samples/TypeScript/tests`. The shared runner in `tests/e2e` selects them by path or Playwright's `--grep`, so you can exercise a single sample using the same Aspire lifecycle.

```sh
cd tests/e2e
npm test -- Blazor
npm test -- TypeScript
OMNY_APPHOST=../../samples/TypeScriptAppHost/apphost.mts OMNY_FRONTEND=react npm test
OMNY_VIDEO=failure npm test
OMNY_VIDEO=all OMNY_DEMO=1 npm test
```

Install the React sample dependencies with `npm ci --prefix samples/React` from the repository root before testing that frontend. The browser suite checks lazy tenant module loading, offline shell navigation, and that an updated service worker reloads an already controlled React tab exactly once into the new root.

Both AppHosts start the local AWS-service emulator and run the dependency-free [Cognito bootstrap](../samples/Cognito/bootstrap.mjs) before the APIs. Floci is the current emulator implementation. The runner checks the shared Postgres, migration, `aws-local`, Cognito bootstrap, C# API, TypeScript API, UI, and gateway resources in each running graph, including optional platform-database and cache resources when enabled. The bootstrap creates a local user pool, a public authorization-code app client, and Alice/Bob users with local-only credentials. Playwright covers managed-login authorization code with S256 PKCE and access-token validation through both C# and TypeScript. It also runs the production ASP.NET Core BFF callback: the API checks state, exchanges the code, creates an opaque session, refreshes the provider token, rotates the session cookie, verifies TypeScript can read the same session, then clears local state and follows Cognito hosted logout. This replaces the standalone local OIDC issuer.

The Blazor and React PWA update tests each verify that a newly installed worker claims an already controlled tab and reloads it exactly once into the new root. The demo calls the same visit-book actions as the browser test and uses `page.screencast` for the chapter card, action overlays, and video. It attaches the annotated PNG and WebM to the Playwright result. Browser recordings and demo artifacts go under `tests/e2e/test-results`.

The sample API integration test checks transaction rollback, delivery retry, sent state, consumer deduplication, and source correlation. Set `OMNY_DATABASE` to a migrated disposable PostgreSQL database and run `dotnet run --project samples/Api.Tests`. To verify SQS queue routing through the AWS SDK, set `OMNY_TEST_SQS_ENDPOINT` to the local AWS-service emulator endpoint shown in the Aspire dashboard. The browser suite sends the PostgreSQL outbox through SQS. A local consumer receives each message and runs the same durable sample handler as the production Lambda.

GitHub Actions defines parallel jobs for library checks, PostgreSQL and SQS integration through a local AWS-service emulator, the SharpFlare/D1 smoke test, and both AppHost/frontend combinations. Hosted run `52445492784` passed library, PostgreSQL/SQS, and Worker jobs; both sample AppHosts failed in `cognito-setup` with `DEPTH_ZERO_SELF_SIGNED_CERT`. Node executables now receive Aspire's certificate bundle through `NODE_EXTRA_CA_CERTS`; the system CA override that led OpenSSL to parse Aspire's combined certificate-directory path as one directory was removed. Run `52448607797` passed all five jobs, including C# AppHost/Blazor and TypeScript AppHost/React. The timeout reporter now also prints the one-shot bootstrap's logs. See the [workflow](../.github/workflows/tests.yml) and [source integration guide](integration.md). The SharpFlare job applies D1 migrations and exercises the Worker locally with Wrangler, including scheduled recovery, dead-letter replay, and retention tooling.

The deployment suite typechecks Pulumi configuration and tests Cognito pool/client/domain settings, route-origin validation, CloudFront API pattern-to-origin mapping, and the Neon dynamic resource's project/branch lifecycle against mocks. The library job also checks Pages cache headers for uncached roots and immutable fingerprinted assets. These checks do not verify a Neon account or create cloud resources. An AWS account preview is still needed to confirm provider behavior and hosted-domain availability. CloudWatch alarm definitions are typechecked but require a deployed AWS stack to confirm emitted metrics, thresholds, and SNS delivery.

The Worker smoke test allows up to 180 seconds for Wrangler's cold build and local server startup. When `stack-ready` times out, the AppHost browser job reports resource names, states, health values, and exit codes, then prints Aspire logs for failed and waiting resources plus the one-shot Cognito bootstrap. The bootstrap retries transient errors while the local Cognito API and discovery endpoint become ready. Node executables receive Aspire's PEM bundle through `NODE_EXTRA_CA_CERTS`, preserving TLS validation while trusting the local developer certificate. The job also uploads Aspire CLI logs with the test artifact.

The Blazor and React account controls build successfully. The focused browser test with the control assertions passed in both AppHost/frontend combinations locally.

## Find excessive calls in traces

`tools/trace-audit` turns an existing browser suite into a performance check. It has no dependencies.

- `collector.mjs` receives OTLP/HTTP traces on loopback. Start the application with `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT` set to its `endpoint` and a sampling rate of `1`.
- `audit.mjs` groups every client span under the request or event that caused it. It reports the same statement or HTTP call repeated in one operation, the same read repeated with the same parameters, too many calls in total, large results, slow calls and operations, and server errors. Limits are in `defaultLimits`, and callers can override them.
- It also lists reads that keep repeating across requests. Those are candidates for a cache and do not count as findings.

The audit counts cache reads like any other call, so a request that reads the cache in a loop is reported.

The audit throws when nothing was captured or when a call's request is missing, so an incomplete capture cannot pass. Any client span counts. DynamoDB and other HTTP services are traced through `HttpClient`. A Redis client needs its OpenTelemetry instrumentation registered before its calls appear.

Seed enough data first. A query per row is invisible with two rows.

## Build distributable artifacts locally

```sh
dotnet pack src/Omny.Core.Events.Abstractions -c Release -o deploy/.work/packages
dotnet pack src/Omny.Core.Generators -c Release -o deploy/.work/packages
npm ci --prefix src/omny-typescript
(cd src/omny-typescript && npm pack --pack-destination ../../deploy/.work/packages)
```

Local `dotnet pack` and `npm pack` produce the NuGet and npm artifacts. The analyzer package places the generator under `analyzers/dotnet/cs`; the NuGet packages include the root README and repository metadata, and the npm manifest includes a description and repository path. The npm project stays private until release setup is ready. A GitHub build can upload these files and selected Playwright artifacts without publishing to a package registry. Before the first public release, choose the license, finalize package descriptions and compatibility policy for supported target frameworks and Node versions, review dependency versions and public APIs, and define release/versioning policy and registry credentials.

Run the Worker smoke test locally with `npm ci --prefix samples/Worker` followed by `npm test --prefix samples/Worker`. It uses a disposable local D1 database.

## Recorded demos

`src/omny-playwright/demo.ts` runs a page flow the way a person would and records it with Playwright's screencast.
A consumer writes each flow once against `Presenter`:

```ts
import { plain, record, type Presenter } from "<core>/src/omny-playwright/demo.ts";

export async function saveName(actor: Presenter, name: string) {
  await actor.say("Give it a name.");
  await actor.type(actor.page.getByLabel("Name"), name);
  await actor.click(actor.page.getByRole("button", { name: "Save" }));
}

// In a test: full speed, nothing drawn.
await saveName(plain(page), "Sample");

// In a demo.
const recording = await record(page, { video: "demo.webm" });
await saveName(recording, "Sample");
await recording.stop(); // demo.webm and demo.vtt
```

A recording draws a pointer that travels on a curved path to what it clicks, types key by key, and draws the choices of
a select, which the browser's own drop-down leaves out of a screencast. It clicks only once its target holds still. `chapter`, `say` and `note` add title cards,
captions and labels. A title card can cover the next page while it loads, and stays until the next action shows the page, and an `opening` card is up from the first frame. Cards take a color
theme, a short line above the title, and an image. What `say` is given is never drawn into the video: it is saved as WebVTT captions beside it, which a viewer can turn on.

Set `OMNY_DEMO_ANNOTATIONS=0`, or pass `annotations: false`, to record only the pages and the pointer.

The module imports only types from Playwright, so the consumer's installed version runs. Record with synthetic data
only. Recording needs Playwright's `chromium` and `ffmpeg`, which `npx playwright install chromium` provides.

Checks: `npm ci && npm run typecheck && npm test` in `src/omny-playwright`.
