using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Yarp;

namespace Omny.Core.Aspire;

public enum OmnyApplicationRuntime
{
    Dotnet,
    TypeScript
}

[AspireDto]
public sealed class OmnyApplicationDefinition
{
    public string Name { get; init; } = "";
    public OmnyApplicationRuntime Runtime { get; init; }
    public string[] Patterns { get; init; } = [];
    public string ProjectPath { get; init; } = "";
    public bool IsFrontend { get; init; }
    public bool UsesPlatformDatabase { get; init; }
    public string? HealthPath { get; init; }
    public Dictionary<string, string> Environment { get; init; } = [];
    public Dictionary<string, string> EnvironmentReferences { get; init; } = [];
}

[AspireDto]
public sealed class OmnyFlociExecutableDefinition
{
    public string Name { get; init; } = "";
    public string Command { get; init; } = "";
    public string WorkingDirectory { get; init; } = "";
    public string[] Arguments { get; init; } = [];
    public string Region { get; init; } = "us-east-1";
    public string? EndpointEnvironmentVariable { get; init; }
    public Dictionary<string, string> Environment { get; init; } = [];
    public Dictionary<string, string> EnvironmentReferences { get; init; } = [];
}

[AspireDto]
public sealed class OmnyFlociDefinition
{
    public OmnyFlociExecutableDefinition? Bootstrap { get; init; }
}

[AspireDto]
public sealed class OmnyAppHostDefinition
{
    public string GatewayName { get; init; } = "stack-ready";
    public int? GatewayPort { get; init; }
    public double TraceSamplingRate { get; init; } = 0.1;
    public PostgresOptions? Postgres { get; init; }
    public CacheOptions? Cache { get; init; }
    public OmnyFlociDefinition? Floci { get; init; }
    public OmnyApplicationDefinition[] Applications { get; init; } = [];
}

/// <summary>Composes an Omny AppHost graph through the shared .NET integration surface.</summary>
public static class PolyglotAppHostExtensions
{
    /// <summary>Adds the configured Omny resources and applications to the AppHost.</summary>
    /// <param name="builder">The Aspire distributed application builder.</param>
    /// <param name="definition">The resources, applications, and gateway to compose.</param>
    /// <returns>The configured gateway resource.</returns>
    [AspireExport]
    public static IResourceBuilder<YarpResource> AddOmnyApplication(
        this IDistributedApplicationBuilder builder, OmnyAppHostDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var app = builder.AddOmnyApp();
        if (definition.Floci is { } floci)
        {
            app.WithFlociAws(emulator => AddFlociBootstrap(builder, app, emulator, floci.Bootstrap));
        }
        if (definition.Cache is { } cache)
            app.WithCacheOptions(options =>
            {
                options.PersistentCache = cache.PersistentCache;
                options.TemporaryCache = cache.TemporaryCache;
            });
        app.WithTelemetryOptions(options => options.TraceSamplingRate = definition.TraceSamplingRate);

        foreach (var service in definition.Applications)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(service.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(service.ProjectPath);
            Action<WebApplicationOptions> configure = options => Configure(service, options, app);
            switch (service.Runtime)
            {
                case OmnyApplicationRuntime.Dotnet:
                    app.WithCSharpWebApplication(service.Name, service.Patterns, service.ProjectPath, configure);
                    break;
                case OmnyApplicationRuntime.TypeScript:
                    app.WithTypeScriptWebApplication(service.Name, service.Patterns, service.ProjectPath, configure);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(definition), service.Runtime,
                        $"Unsupported Omny application runtime '{service.Runtime}'.");
            }
        }

        if (definition.Postgres is { } postgres)
            app.WithPostgresOptions(options =>
            {
                options.DbName = postgres.DbName;
                options.PlatformDbName = postgres.PlatformDbName;
                options.DomainMigrationFiles = postgres.DomainMigrationFiles;
                options.PlatformMigrationFiles = postgres.PlatformMigrationFiles;
                options.TestDbNameApproach = postgres.TestDbNameApproach;
                options.MigrationProject = postgres.MigrationProject;
                options.ScriptsDirectory = postgres.ScriptsDirectory;
            });

        var gatewayPort = definition.GatewayPort;
        if (gatewayPort is null)
            gatewayPort = int.TryParse(builder.Configuration["OMNY_GATEWAY_PORT"], out var configuredPort)
                ? configuredPort : 5080;
        return app.WithGateway(gatewayPort, definition.GatewayName);
    }

    private static IResourceBuilder<ExecutableResource>? AddFlociBootstrap(
        IDistributedApplicationBuilder builder, OmnyApp app,
        IResourceBuilder<FlociAwsContainerResource> floci,
        OmnyFlociExecutableDefinition? definition)
    {
        if (definition is null)
            return null;
        var executable = builder.AddExecutable(definition.Name, definition.Command, definition.WorkingDirectory,
                definition.Arguments)
            .WithReference(floci)
            .WithEnvironment("AWS_REGION", definition.Region);
        foreach (var (name, value) in definition.Environment)
            executable.WithEnvironment(name, value);
        foreach (var (name, resourceName) in definition.EnvironmentReferences)
            executable.WithEnvironment(name, ReferenceExpression.Create($"{app.GetApplicationEndpoint(resourceName)}"));
        if (definition.EndpointEnvironmentVariable is { Length: > 0 } endpointVariable)
            executable.WithEnvironment(endpointVariable, ReferenceExpression.Create($"{floci.Resource.PrimaryEndpoint}"));
        return executable.WaitFor(floci);
    }

    private static void Configure(OmnyApplicationDefinition definition, WebApplicationOptions options, OmnyApp app)
    {
        options.IsFrontend = definition.IsFrontend;
        options.UsesPlatformDatabase = definition.UsesPlatformDatabase;
        options.HealthPath = definition.HealthPath;
        foreach (var (name, value) in definition.Environment)
            options.Environment[name] = value;
        foreach (var (name, resourceName) in definition.EnvironmentReferences)
            options.EnvironmentReferences[name] = ReferenceExpression.Create($"{app.GetApplicationEndpoint(resourceName)}");
    }
}
