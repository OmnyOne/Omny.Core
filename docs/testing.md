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

Both AppHosts start Floci and run the dependency-free [Cognito bootstrap](../samples/Cognito/bootstrap.mjs) before the APIs. It creates a local user pool, a public authorization-code app client, and Alice/Bob users with local-only credentials. Playwright uses the Cognito managed-login page, validates the returned state, redeems the authorization code with an S256 PKCE verifier, and presents the access token to protected C# and TypeScript APIs. This replaces the standalone local OIDC issuer; the same tenant authentication code validates Cognito access-token client IDs and standard OIDC audiences. The browser tests use a local intercepted callback URL, so no test callback is hosted by the API.

The demo calls the same visit-book actions as the browser test and uses `page.screencast` for the chapter card, action overlays, and video. It attaches the annotated PNG and WebM to the Playwright result. Browser recordings and demo artifacts go under `tests/e2e/test-results`.

The sample API integration test checks transaction rollback, delivery retry, sent state, consumer deduplication, and source correlation. Set `OMNY_DATABASE` to a migrated disposable PostgreSQL database and run `dotnet run --project samples/Api.Tests`. To verify SQS queue routing through the AWS SDK, set `OMNY_TEST_SQS_ENDPOINT` to the `floci` HTTP endpoint shown in the Aspire dashboard. The browser suite sends the PostgreSQL outbox through Floci SQS. A local consumer receives each message and runs the same durable sample handler as the production Lambda.

GitHub Actions defines parallel jobs for library checks, PostgreSQL and Floci event integration, and both AppHost/frontend combinations. Locally, the C# AppHost with Blazor passed 13 browser tests; its optional demo capture and two React-only tests were skipped. The C# AppHost with React and the TypeScript AppHost with React each passed 14 tests; the demo capture and Blazor-only module test were skipped. The runs include Floci Cognito sign-in and shared C#/TypeScript session tests. Hosted execution remains to be verified. See the [workflow](../.github/workflows/tests.yml) and [source integration guide](integration.md). The SharpFlare job applies D1 migrations and exercises the Worker locally with Wrangler, including scheduled recovery, dead-letter replay, and retention tooling.

The deployment suite typechecks Pulumi configuration and tests Cognito pool/client/domain settings, route-origin validation, and the Neon dynamic resource's project/branch lifecycle against mocks. It does not verify a Neon account or create cloud resources. An AWS account preview is still needed to confirm provider behavior and hosted-domain availability. CloudWatch alarm definitions are typechecked but require a deployed AWS stack to confirm emitted metrics, thresholds, and SNS delivery.

## Build distributable artifacts locally

```sh
dotnet pack src/Omny.Core.Events.Abstractions -c Release -o deploy/.work/packages
dotnet pack src/Omny.Core.Generators -c Release -o deploy/.work/packages
npm ci --prefix src/omny-typescript
(cd src/omny-typescript && npm pack --pack-destination ../../deploy/.work/packages)
```

The analyzer package places the generator under `analyzers/dotnet/cs`. The NPM tarball contains compiled JavaScript and type declarations. The NPM project stays private until release setup is ready. A GitHub build can upload these files and selected Playwright artifacts without publishing to a package registry. Before the first public release, define the supported target frameworks and Node versions, package dependency versions, public APIs, and the release/versioning policy.

Run the Worker smoke test locally with `npm ci --prefix samples/Worker` followed by `npm test --prefix samples/Worker`. It uses a disposable local D1 database.
