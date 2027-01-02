using System.Text.Json;
using System.Globalization;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using Npgsql;
using Aspire.Hosting.Yarp;
using Aspire.Hosting.Yarp.Transforms;

namespace Omny.Core.Aspire;

public enum TestDbNameApproach { ConfiguredName, Test_Prefix_Then_Per_Run_Guid }
public enum CacheType { None, DynamoDB, Redis }

[AspireDto]
public sealed class PostgresOptions
{
    public string DbName { get; set; } = "app";
    public string? PlatformDbName { get; set; }
    public string[]? DomainMigrationFiles { get; set; }
    public string[]? PlatformMigrationFiles { get; set; }
    public TestDbNameApproach TestDbNameApproach { get; set; }
    public string? MigrationProject { get; set; }
    public string? ScriptsDirectory { get; set; }
    public string[]? AdditionalScriptsDirectories { get; set; }
}

[AspireDto]
public sealed class CacheOptions
{
    public CacheType PersistentCache { get; set; }
    public CacheType TemporaryCache { get; set; }
}

public sealed class TelemetryOptions
{
    public double TraceSamplingRate { get; set; } = 0.1;
}

public sealed class WebApplicationOptions
{
    public bool IsFrontend { get; set; }
    public bool UsesPlatformDatabase { get; set; }
    public string? HealthPath { get; set; }
    public IDictionary<string, ReferenceExpression> EnvironmentReferences { get; } =
        new Dictionary<string, ReferenceExpression>(StringComparer.Ordinal);
    public IDictionary<string, string> Environment { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

public static class OmnyAppExtensions
{
    [AspireExportIgnore(Reason = "Polyglot AppHosts use AddOmnyApplication as the shared graph composition entry point.")]
    public static OmnyApp AddOmnyApp(this IDistributedApplicationBuilder builder) => new(builder);
}

public sealed class OmnyApp(IDistributedApplicationBuilder builder)
{
    private readonly List<Application> applications = [];
    private PostgresOptions? postgres;
    private CacheOptions? cache;
    private bool emulateAws;
    private string awsRegion = "us-east-1";
    private AwsBootstrapDefinition? localAwsBootstrap;
    private bool localAwsUseHttpEndpoints;
    private TelemetryOptions telemetry = new();
    private IResourceBuilder<IResourceWithConnectionString>? externalUri;
    private IResourceBuilder<IResourceWithConnectionString>? platformExternalUri;

    public OmnyApp WithCSharpWebApplication(string name, string[] patterns, string projectPath,
        Action<WebApplicationOptions>? configure = null)
    {
        var options = Configure(configure);
        var app = builder.AddDotnetProject(name, ProjectPath(projectPath), project => project.ExcludeLaunchProfile = true);
        if (builder.ExecutionContext.IsRunMode)
            app.WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development");
        var endpoint = app.WithHttpEndpoint(name: "http", env: "ASPNETCORE_HTTP_PORTS").GetEndpoint("http");
        AddApplication(name, patterns, options, endpoint, app,
            (database, environment) => app.WithReference(database, database.Resource.Name).WithEnvironment(environment, database),
            migration => app.WaitForCompletion(migration));
        return this;
    }

    public OmnyApp WithTypeScriptWebApplication(string name, string[] patterns, string directory,
        Action<WebApplicationOptions>? configure = null)
    {
        var options = Configure(configure);
        var app = builder.AddExecutable(name, "npm", ProjectPath(directory), "run", "dev")
            .WithCertificateTrustConfiguration(context =>
            {
                context.EnvironmentVariables["NODE_EXTRA_CA_CERTS"] = context.CertificateBundlePath;
                return Task.CompletedTask;
            });
        var endpoint = app.WithHttpEndpoint(name: "http", env: "PORT").GetEndpoint("http");
        AddApplication(name, patterns, options, endpoint, app,
            (database, environment) =>
            {
                var connectionEnvironment = environment == "OMNY_PLATFORM_DATABASE"
                    ? "OMNY_PLATFORM_DATABASE_URL"
                    : "OMNY_DATABASE_URL";
                if (database.Resource is PostgresDatabaseResource managed)
                    app.WithEnvironment(connectionEnvironment, managed.UriExpression);
                else if (environment == "OMNY_PLATFORM_DATABASE")
                    app.WithEnvironment(connectionEnvironment, platformExternalUri
                        ?? throw new InvalidOperationException(
                            "TypeScript with a separate external platform database requires OMNY_POSTGRES_EXTERNAL_URL."));
                else
                    app.WithEnvironment(connectionEnvironment, externalUri
                        ?? throw new InvalidOperationException(
                            "TypeScript with external PostgreSQL requires OMNY_POSTGRES_EXTERNAL_URL."));
            },
            migration => app.WaitForCompletion(migration));
        return this;
    }

    public OmnyApp WithPostgresOptions(Action<PostgresOptions> configure)
    {
        postgres = new();
        configure(postgres);
        return this;
    }

    public OmnyApp WithCacheOptions(Action<CacheOptions> configure)
    {
        cache = new();
        configure(cache);
        return this;
    }

    public OmnyApp WithLocalAwsServices(AwsBootstrapDefinition? bootstrap = null, string region = "us-east-1",
        bool useHttpEndpoints = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(region);
        emulateAws = true;
        awsRegion = region;
        localAwsBootstrap = bootstrap;
        localAwsUseHttpEndpoints = useHttpEndpoints;
        return this;
    }

    public OmnyApp WithTelemetryOptions(Action<TelemetryOptions> configure)
    {
        var options = new TelemetryOptions();
        configure(options);
        if (!double.IsFinite(options.TraceSamplingRate) || options.TraceSamplingRate is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(configure), "The trace sampling rate must be between 0 and 1.");
        telemetry = options;
        return this;
    }

    public EndpointReference GetApplicationEndpoint(string name) =>
        applications.Single(app => app.Name == name).Endpoint;

    public IResourceBuilder<YarpResource> WithGateway(int? port = null, string name = "stack-ready")
    {
        var routes = OrderedRoutes();
        var sampling = telemetry.TraceSamplingRate.ToString(CultureInfo.InvariantCulture);
        foreach (var app in applications.Where(app => !app.IsFrontend))
            app.ConfigureTracing(sampling);
        var readiness = applications.FirstOrDefault(app => !app.IsFrontend) ?? applications[0];
        var gateway = builder.AddYarp(name).WithExternalHttpEndpoints()
            .WithConfiguration(proxy =>
            {
                var clusters = applications.ToDictionary(app => app.Name, app => proxy.AddCluster(app.Endpoint));
                proxy.AddRoute("/_omny/ready", clusters[readiness.Name]).WithOrder(-1)
                    .WithTransformPathSet(readiness.HealthPath);
                for (var i = 0; i < routes.Length; i++)
                {
                    var route = routes[i];
                    var path = route.Pattern == "/**" ? "/{**remaining}" :
                        route.Pattern.EndsWith("/*", StringComparison.Ordinal) ? route.Pattern[..^1] + "{**remaining}" : route.Pattern;
                    proxy.AddRoute(path, clusters[route.Origin]).WithOrder(i).WithTransformUseOriginalHostHeader();
                }
            })
            .WithHttpHealthCheck("/_omny/ready", endpointName: "http");
        if (port is { } hostPort)
            gateway.WithHostPort(hostPort);
        foreach (var app in applications)
            app.AddGatewayWait(gateway);
        ConfigurePostgres();
        ConfigureLocalServices(gateway);
        if (builder.Configuration["OMNY_ROUTE_MANIFEST"] is { Length: > 0 } manifest)
            File.WriteAllText(ProjectPath(manifest), JsonSerializer.Serialize(new DeploymentManifest(routes, telemetry.TraceSamplingRate)));
        return gateway;
    }

    private void ConfigurePostgres()
    {
        if (postgres is null)
            return;
        var testRun = builder.Configuration["OMNY_TEST_RUN_ID"];
        var name = ResolveDatabaseName(postgres.DbName, testRun);
        var platformName = postgres.PlatformDbName is null ? null : ResolveDatabaseName(postgres.PlatformDbName, testRun);
        if (platformName == name)
            throw new InvalidOperationException("PlatformDbName must differ from DbName when configuring separate databases.");
        var external = builder.Configuration["OMNY_POSTGRES_EXTERNAL"] ?? builder.Configuration["ConnectionStrings:omny-external"];
        var admin = builder.Configuration["OMNY_POSTGRES_ADMIN"] ?? builder.Configuration["ConnectionStrings:omny-admin"];
        if (external is null && admin is not null)
            throw new InvalidOperationException("Configure OMNY_POSTGRES_EXTERNAL with the target database connection.");
        if ((postgres.MigrationProject is null) != (postgres.ScriptsDirectory is null) || (admin is not null && postgres.MigrationProject is null))
            throw new InvalidOperationException("Configure both the migration project and the scripts directory to provision or migrate a database.");

        IResourceBuilder<IResourceWithConnectionString> database;
        IResourceBuilder<IResourceWithConnectionString>? platformDatabase = null;
        IResourceBuilder<PostgresServerResource>? server = null;
        if (external is null)
        {
            server = builder.AddPostgres("postgres").WithImageTag("19");
            database = server.AddDatabase("omny-db", name);
            if (platformName is not null)
                platformDatabase = server.AddDatabase("omny-platform-db", platformName);
        }
        else
        {
            var target = new NpgsqlConnectionStringBuilder(external);
            if (testRun is not null && postgres.TestDbNameApproach == TestDbNameApproach.Test_Prefix_Then_Per_Run_Guid)
            {
                if (admin is null)
                    throw new InvalidOperationException("External per-run test databases require OMNY_POSTGRES_ADMIN.");
                target.Database = name;
            }
            if (target.Database != name)
                throw new InvalidOperationException("The external connection's Database must match DbName.");
            database = SecretConnection("omny-db", target.ConnectionString);
            if (platformName is not null)
            {
                var platformTarget = new NpgsqlConnectionStringBuilder(target.ConnectionString) { Database = platformName };
                platformDatabase = SecretConnection("omny-platform-db", platformTarget.ConnectionString);
            }
            if ((builder.Configuration["OMNY_POSTGRES_EXTERNAL_URL"] ?? builder.Configuration["ConnectionStrings:omny-external-url"]) is { } url)
            {
                var targetUri = new UriBuilder(url);
                if (targetUri.Scheme is not ("postgres" or "postgresql"))
                    throw new InvalidOperationException("omny-external-url must use the postgres or postgresql scheme.");
                targetUri.Path = "/" + name;
                externalUri = SecretConnection("omny-db-uri", targetUri.Uri.AbsoluteUri);
                if (platformName is not null)
                {
                    var platformTargetUri = new UriBuilder(url) { Path = "/" + platformName };
                    platformExternalUri = SecretConnection("omny-platform-db-uri", platformTargetUri.Uri.AbsoluteUri);
                }
            }
        }

        IResourceBuilder<DotnetProjectResource>? migration = null;
        if (postgres.MigrationProject is { } project && postgres.ScriptsDirectory is { } scripts)
        {
            if (platformDatabase is not null && postgres.DomainMigrationFiles is not { Length: > 0 })
                throw new InvalidOperationException("DomainMigrationFiles is required when PlatformDbName is configured.");
            migration = builder.AddDotnetProject("db-init", ProjectPath(project), options => options.ExcludeLaunchProfile = true)
                .WithEnvironment("OMNY_DB_NAME", name)
                .WithEnvironment("OMNY_DB_SCRIPTS", string.Join(Path.PathSeparator,
                    new[] { scripts }.Concat(postgres.AdditionalScriptsDirectories ?? [])
                        .Select(ProjectPath)))
                .WithEnvironment("OMNY_DATABASE", database);
            if (platformDatabase is not null)
                migration.WithEnvironment("OMNY_DB_MIGRATIONS", string.Join(',', postgres.DomainMigrationFiles!));
            if (server is not null)
                migration.WaitFor(database);
            if (admin is not null)
                migration.WithEnvironment("OMNY_POSTGRES_ADMIN", SecretConnection("omny-admin", admin));
        }
        IResourceBuilder<DotnetProjectResource>? platformMigration = null;
        if (platformDatabase is not null && postgres.MigrationProject is { } platformProject
            && postgres.ScriptsDirectory is { } platformScripts)
        {
            if (postgres.PlatformMigrationFiles is not { Length: > 0 })
                throw new InvalidOperationException("PlatformMigrationFiles is required when PlatformDbName is configured.");
            platformMigration = builder.AddDotnetProject("platform-db-init", ProjectPath(platformProject),
                    options => options.ExcludeLaunchProfile = true)
                .WithEnvironment("OMNY_DB_NAME", platformName!)
                .WithEnvironment("OMNY_DB_SCRIPTS", string.Join(Path.PathSeparator,
                    new[] { platformScripts }.Concat(postgres.AdditionalScriptsDirectories ?? [])
                        .Select(ProjectPath)))
                .WithEnvironment("OMNY_DB_MIGRATIONS", string.Join(',', postgres.PlatformMigrationFiles))
                .WithEnvironment("OMNY_DATABASE", platformDatabase);
            if (server is not null)
                platformMigration.WaitFor(platformDatabase);
            if (admin is not null)
                platformMigration.WithEnvironment("OMNY_POSTGRES_ADMIN", SecretConnection("omny-admin", admin));
        }
        foreach (var app in applications.Where(app => !app.IsFrontend))
        {
            app.Connect(database, "OMNY_DATABASE");
            if (platformDatabase is not null && app.UsesPlatformDatabase)
            {
                app.Connect(platformDatabase, "OMNY_PLATFORM_DATABASE");
                if (platformMigration is not null)
                    app.WaitForMigration(platformMigration);
            }
            if (migration is not null)
                app.WaitForMigration(migration);
        }
    }

    private string ResolveDatabaseName(string configuredName, string? testRun)
    {
        var name = postgres?.TestDbNameApproach == TestDbNameApproach.Test_Prefix_Then_Per_Run_Guid && testRun is not null
            ? $"test_{configuredName}_{Guid.Parse(testRun):N}" : configuredName;
        if (name.Length is < 1 or > 63 || !(char.IsAsciiLetter(name[0]) || name[0] == '_')
            || name.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
            throw new InvalidOperationException("The configured PostgreSQL database name must be an ASCII SQL identifier of at most 63 characters.");
        return name;
    }

    private void ConfigureLocalServices(IResourceBuilder<YarpResource> gateway)
    {
        var serverApps = applications.Where(app => !app.IsFrontend).ToArray();
        var enabled = new[] { cache?.PersistentCache, cache?.TemporaryCache };
        if (enabled.Contains(CacheType.Redis))
        {
            var redis = builder.AddRedis("redis");
            gateway.WaitFor(redis);
            foreach (var app in serverApps)
                app.SetEnvironment("OMNY_REDIS", redis.Resource.UriExpression);
        }

        var usesDynamo = enabled.Contains(CacheType.DynamoDB);
        if (emulateAws || (builder.ExecutionContext.IsRunMode && usesDynamo))
        {
            var emulator = builder.AddFlociAws("aws-local", port: 4566, defaultRegion: awsRegion).WithImageTag("2.7.0")
                .WithDockerSocket()
                .WithHostPort(4566);
            var endpointScheme = localAwsUseHttpEndpoints ? "http" : "https";
            emulator.WithEnvironment("FLOCI_BASE_URL", $"{endpointScheme}://localhost:4566")
                .WithEnvironment("FLOCI_HOSTNAME", "localhost")
                .WithEnvironment("FLOCI_SERVICES_LAMBDA_HONOUR_ARCHITECTURES", "true")
                .WithEnvironment("FLOCI_SERVICES_RDS_ENDPOINTS_IN_VPC", "true");
            if (localAwsUseHttpEndpoints)
                emulator.WithEnvironment("FLOCI_TLS_ENABLED", "false");
            var completionDependency = AddAwsBootstrap(emulator);
            gateway.WaitFor(emulator);
            foreach (var app in serverApps)
            {
                app.ConnectAws(emulator);
                if (completionDependency is not null)
                    app.WaitForCompletion(completionDependency);
                if (usesDynamo)
                    app.SetEnvironment("OMNY_DYNAMODB_ENDPOINT", ReferenceExpression.Create($"{emulator.Resource.PrimaryEndpoint}"));
                if (cache?.PersistentCache == CacheType.DynamoDB)
                    app.SetEnvironment("OMNY_CACHE_TABLE", ReferenceExpression.Create($"omny-cache"));
            }
        }
    }

    private IResourceBuilder<ExecutableResource>? AddAwsBootstrap(
        IResourceBuilder<FlociAwsContainerResource> emulator)
    {
        if (localAwsBootstrap is not { } definition)
            return null;
        var executable = builder.AddExecutable(definition.Name, definition.Command, definition.WorkingDirectory,
            definition.Arguments);
        if (!localAwsUseHttpEndpoints)
            executable.WithCertificateTrustConfiguration(context =>
            {
                context.EnvironmentVariables["NODE_EXTRA_CA_CERTS"] = context.CertificateBundlePath;
                return Task.CompletedTask;
            });
        executable.WithReference(emulator)
            .WithEnvironment("AWS_REGION", definition.Region);
        foreach (var (name, value) in definition.Environment)
            executable.WithEnvironment(name, value);
        foreach (var (name, resourceName) in definition.EnvironmentReferences)
            executable.WithEnvironment(name, ReferenceExpression.Create($"{GetApplicationEndpoint(resourceName)}"));
        if (definition.EndpointEnvironmentVariable is { Length: > 0 } endpointVariable)
            executable.WithEnvironment(endpointVariable, ReferenceExpression.Create($"{(localAwsUseHttpEndpoints ? "http" : "https")}://localhost:4566"));
        return executable.WaitFor(emulator);
    }

    private Route[] OrderedRoutes()
    {
        var routes = applications.SelectMany(app => app.Patterns.Select(pattern => new Route(app.Name, pattern, app.IsFrontend))).ToArray();
        if (routes.Count(route => route.Pattern == "/**" && route.Frontend) != 1
            || routes.Count(route => route.Pattern == "/**") != 1)
            throw new InvalidOperationException("One frontend must own the /** fallback route.");
        if (routes.Select(route => route.Pattern).Distinct(StringComparer.OrdinalIgnoreCase).Count() != routes.Length)
            throw new InvalidOperationException("Gateway patterns must be unique.");
        return routes.OrderBy(route => route.Pattern == "/**")
            .ThenByDescending(route => route.Pattern.TrimEnd('*').Length)
            .ThenBy(route => route.Pattern, StringComparer.Ordinal).ToArray();
    }

    private void AddApplication<T>(string name, string[] patterns, WebApplicationOptions options,
        EndpointReference endpoint, IResourceBuilder<T> resource,
        Action<IResourceBuilder<IResourceWithConnectionString>, string> connect,
        Action<IResourceBuilder<DotnetProjectResource>> waitForMigration)
        where T : class, IResourceWithEnvironment, IResourceWithEndpoints, IResourceWithWaitSupport
    {
        var health = options.HealthPath ?? (options.IsFrontend ? "/" : "/health/ready");
        foreach (var (key, value) in options.Environment)
            resource.WithEnvironment(key, value);
        foreach (var (key, value) in options.EnvironmentReferences)
            resource.WithEnvironment(key, value);
        resource.WithHttpHealthCheck(health, endpointName: "http");
        var normalized = patterns.Select(pattern => "/" + pattern.TrimStart('/')).ToArray();
        if (normalized.Length == 0 || normalized.Any(pattern => pattern != "/**"
            && (pattern.Contains("//", StringComparison.Ordinal)
                || pattern.TrimEnd('*').Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('/' or '-' or '_' or '.'))
                || (pattern.Contains('*') && (!pattern.EndsWith("/*", StringComparison.Ordinal) || pattern.Count(c => c == '*') != 1)))))
            throw new ArgumentException("Use literal routes, prefix routes ending in /*, or /**.", nameof(patterns));
        applications.Add(new(name, normalized, options.IsFrontend, options.UsesPlatformDatabase, health, endpoint, gateway => gateway.WaitFor(resource), connect, waitForMigration,
            (key, value) => resource.WithEnvironment(key, value),
            emulator => resource.WithReference(emulator).WithEnvironment("AWS_REGION", awsRegion)
                .WaitFor(emulator),
            prerequisite => resource.WaitForCompletion(prerequisite),
            sampling => resource.WithEnvironment("OMNY_TRACE_SAMPLING_RATE", sampling)
                .WithEnvironment("OTEL_SERVICE_NAME", name)
                .WithOtlpExporterIfEndpointAvailable(OtlpProtocol.HttpProtobuf)));
    }

    private IResourceBuilder<IResourceWithConnectionString> SecretConnection(string name, string value)
    {
        var parameter = builder.AddParameter($"{name}-value", value, publishValueAsDefault: false, secret: true);
        return builder.AddConnectionString(name, ReferenceExpression.Create($"{parameter}"));
    }

    private string ProjectPath(string path) => Path.GetFullPath(path, builder.AppHostDirectory);

    private static WebApplicationOptions Configure(Action<WebApplicationOptions>? configure)
    {
        var options = new WebApplicationOptions();
        configure?.Invoke(options);
        return options;
    }

    private sealed record Application(string Name, string[] Patterns, bool IsFrontend, bool UsesPlatformDatabase, string HealthPath, EndpointReference Endpoint,
        Action<IResourceBuilder<YarpResource>> AddGatewayWait, Action<IResourceBuilder<IResourceWithConnectionString>, string> Connect,
        Action<IResourceBuilder<DotnetProjectResource>> WaitForMigration, Action<string, ReferenceExpression> SetEnvironment,
        Action<IResourceBuilder<FlociAwsContainerResource>> ConnectAws,
        Action<IResourceBuilder<ExecutableResource>> WaitForCompletion, Action<string> ConfigureTracing);

    private sealed record DeploymentManifest(Route[] Routes, double TraceSamplingRate);

    public sealed record Route(string Origin, string Pattern, bool Frontend);
}
