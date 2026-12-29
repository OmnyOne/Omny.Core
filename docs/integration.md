# Integrating from source

Omny.Core is a software factory for domain-focused applications, distinct from Omny.Brand. Infrastructure from code is a core principle: application contracts are intended to stay independent of the host and deployment topology. The target includes a single-process SQLite profile and provider-appropriate distributed profiles; the current repository does not yet implement all of those profiles. Keep your application code and AppHost in a branch or repository under your control. Pin the Omny commit used by the application so local development and CI build the same source. Review upstream changes and merge them into your branch when you update.

Both sample AppHosts call `AddOmnyApplication`, the exported composition method in [`Omny.Core.Aspire`](../src/Omny.Core.Aspire/PolyglotAppHost.cs). The C# AppHost calls it directly. Aspire generates the TypeScript SDK from that same project, so the TypeScript AppHost passes the same resource and application definition to the same C# implementation. It does not separately create Postgres, local AWS services, migrations, application wiring, or YARP. The hosts select their frontend and supply environment-based options. The local AWS-service emulator is selected inside the Aspire adapter; Floci is its current implementation. The [API library](../samples/Api) keeps handlers and migrations separate from the [ASP.NET Core host](../samples/ApiHost) and [SharpFlare Worker](../samples/Worker). Use these as starting points for your own projects and tenant plugins.

Clone the public repository and create a branch for changes:

```sh
git clone <omny-repository-url> omny
cd omny
git switch -c my-application
npm ci --prefix samples/TypeScript
OMNY_GATEWAY_PORT=5080 aspire run --apphost samples/AppHost/Omny.Sample.AppHost.csproj
```

Follow the [README](../README.md) for prerequisites, the React and TypeScript AppHost variants, and tests. The [platform design](platform.md) and [roadmap](roadmap.md) describe the current extension points and outstanding work. See [deployment](deployment.md) before configuring cloud resources.

## CI access

A workflow running in the same repository can use `actions/checkout` with its default repository token. Once the upstream repository is public, a separate application repository can check out a pinned public commit without a private credential. When an application uses a private copy, its CI identity needs read access to that repository. On GitHub, configure a GitHub App installation token or a fine-grained repository token with access to the private repository, store credentials in the application's secrets, and use the token for the additional checkout. Pin the commit or a controlled release ref. Other CI systems need an equivalent scoped read credential or deploy key.

For example, in a trusted workflow in the application repository:

```yaml
- uses: actions/checkout@v4
- uses: actions/checkout@v4
  with:
    repository: your-org/private-omny
    ref: <pinned-commit-sha>
    path: vendor/omny
    token: ${{ secrets.OMNY_READ_TOKEN }}
```

Configure private credentials only in trusted contexts. Pull requests from forks generally cannot access repository secrets, so choose whether those checks use public upstream source or run after review in a trusted workflow. Keep application secrets out of the public upstream repository and its history. If hosting providers restrict private forks of public repositories, use a separately created private repository and verify your organization's repository and license requirements. [GitHub checkout action](https://github.com/actions/checkout), [GitHub Actions secrets](https://docs.github.com/en/actions/how-tos/write-workflows/choose-what-workflows-do/use-secrets)

The repository's [test workflow](../.github/workflows/tests.yml) runs library checks and two isolated sample configurations concurrently. It requires Linux runners with Docker and network access for package and container downloads. It uploads Playwright results when available. The sample runner creates an isolated database per run and stops its AppHost after the tests.
