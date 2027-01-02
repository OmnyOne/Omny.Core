using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Yarp;

namespace Omny.Core.Aspire;

public enum OmnyApplicationRuntime
{
    Dotnet,
    TypeScript
}

public enum OmnyDeploymentTarget
{
    Floci,
    Aws
}

public enum OmnyDeploymentProfile
{
    /// <summary>Private networking, API Gateway, and full alarms. Has a fixed monthly cost on AWS.</summary>
    Standard,
    /// <summary>Only services that scale to zero or stay within free allowances.</summary>
    MinimumCost
}

public enum OmnyDeploymentDatabaseMode
{
    /// <summary>Private PostgreSQL in its own network, with a NAT gateway for outbound calls. Has a fixed monthly cost on AWS.</summary>
    Managed,
    /// <summary>A connection string supplied by the host.</summary>
    External,
    None,
    /// <summary>A Neon project owned by the stack. Needs no private network and scales to zero.</summary>
    Neon
}

public enum OmnyDeploymentIdentityMode
{
    Managed,
    External,
    None
}

public enum OmnyDeploymentDns
{
    Manual,
    Cloudflare
}

public enum OmnyDeploymentSignUp
{
    /// <summary>Anyone can create an account.</summary>
    Open,
    /// <summary>Only people that the application invites can have one.</summary>
    Invitation
}

public enum OmnyDeploymentArchitecture
{
    /// <summary>ARM64, except on x64 hosts that deploy to a local emulator, which cannot run ARM64 functions.</summary>
    Automatic,
    Arm64,
    X64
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
public sealed class AwsBootstrapDefinition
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
public sealed class AwsEmulatorDefinition
{
    public AwsBootstrapDefinition? Bootstrap { get; init; }
    public bool UseHttpEndpoints { get; init; }
}

/// <summary>The look of the managed sign-in page. Colors are <c>#rrggbb</c>, and images are SVG files.</summary>
[AspireDto]
public sealed class OmnyLoginTheme
{
    public string Page { get; init; } = "";
    public string Button { get; init; } = "";
    public string ButtonText { get; init; } = "";
    public string Link { get; init; } = "";
    public string? LogoPath { get; init; }
    public string? IconPath { get; init; }
}

[AspireDto]
public sealed class OmnyDeploymentDefinition
{
    public OmnyDeploymentTarget Target { get; init; } = OmnyDeploymentTarget.Floci;
    /// <summary>When unset, the OMNY_DEPLOY_PROFILE setting selects it: "standard" (default) or "minimum-cost".</summary>
    public OmnyDeploymentProfile? Profile { get; init; }
    /// <summary>When unset, the profile selects it: managed, or Neon for a minimum-cost AWS deployment.</summary>
    public OmnyDeploymentDatabaseMode? DatabaseMode { get; init; }
    public OmnyDeploymentIdentityMode IdentityMode { get; init; } = OmnyDeploymentIdentityMode.External;
    public string? CognitoDomainPrefix { get; init; }
    /// <summary>The name that people see in sign-in emails.</summary>
    public string? DisplayName { get; init; }
    /// <summary>Who can create an account in the managed user pool. Google and Apple sign-in follow it too.</summary>
    public OmnyDeploymentSignUp SignUp { get; init; } = OmnyDeploymentSignUp.Open;
    /// <summary>When unset, the managed sign-in page keeps its plain look.</summary>
    public OmnyLoginTheme? LoginTheme { get; init; }
    /// <summary>
    /// The application's own domain, such as "app.example.com". It also serves every direct subdomain, so each tenant can
    /// have one. Leave it empty to use the distribution's address.
    /// </summary>
    public string? PublicDomain { get; init; }
    /// <summary>
    /// Who creates the records for <see cref="PublicDomain"/>. Cloudflare needs <c>CLOUDFLARE_API_TOKEN</c> and
    /// <c>CLOUDFLARE_ZONE_ID</c> in the environment that deploys.
    /// </summary>
    public OmnyDeploymentDns Dns { get; init; } = OmnyDeploymentDns.Manual;
    /// <summary>
    /// Also creates a CloudFront SaaS Manager distribution, so that the application can serve domains that its customers
    /// bring. Unset, OMNY_DEPLOY_CUSTOM_DOMAINS decides, and it is off by default. Only AWS deployments have it.
    /// </summary>
    public bool? CustomDomains { get; init; }
    public string Region { get; init; } = "ca-central-1";
    public string ApplicationRoot { get; init; } = "";
    public string CoreRoot { get; init; } = "";
    public string? StackName { get; init; }
    public int BackendMemoryMb { get; init; } = 1024;
    public int BackendTimeoutSeconds { get; init; } = 30;
    public bool InvariantGlobalization { get; init; } = true;
    public OmnyDeploymentArchitecture Architecture { get; init; } = OmnyDeploymentArchitecture.Automatic;
    /// <summary>Backend whose binary also consumes durable events. It must finish with RunOmnyAsync.</summary>
    public string? EventBackend { get; init; }
    /// <summary>Verified sender address. Leave empty to deploy without email delivery.</summary>
    public string? EmailFrom { get; init; }
    /// <summary>Region that holds the verified sender. Defaults to the deployment region.</summary>
    public string? EmailRegion { get; init; }
    /// <summary>Receives alarm notifications. AWS sends this address a confirmation link first.</summary>
    public string? AlertEmail { get; init; }
    public Dictionary<string, string> Environment { get; init; } = [];
    public Dictionary<string, string> EnvironmentReferences { get; init; } = [];
}

[AspireDto]
public sealed class OmnyAppHostDefinition
{
    public string? ApplicationName { get; init; }
    public string GatewayName { get; init; } = "stack-ready";
    public int? GatewayPort { get; init; }
    public double TraceSamplingRate { get; init; } = 0.1;
    public PostgresOptions? Postgres { get; init; }
    public CacheOptions? Cache { get; init; }
    public AwsEmulatorDefinition? AwsEmulator { get; init; }
    public OmnyDeploymentDefinition? Deployment { get; init; }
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
        if (definition.AwsEmulator is { } awsEmulator
            && (definition.Deployment is null || definition.Deployment.Target == OmnyDeploymentTarget.Floci))
            app.WithLocalAwsServices(awsEmulator.Bootstrap,
                definition.Deployment?.Region ?? awsEmulator.Bootstrap?.Region ?? "us-east-1", awsEmulator.UseHttpEndpoints);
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
                options.AdditionalScriptsDirectories = postgres.AdditionalScriptsDirectories;
            });

        var gatewayPort = definition.GatewayPort;
        if (gatewayPort is null)
            gatewayPort = int.TryParse(builder.Configuration["OMNY_GATEWAY_PORT"], out var configuredPort)
                ? configuredPort : 5080;
        var gateway = app.WithGateway(gatewayPort, definition.GatewayName);
        if (definition.Deployment is { } deployment)
        {
            if (string.IsNullOrWhiteSpace(definition.ApplicationName))
                throw new InvalidOperationException("ApplicationName is required when deployment is configured.");
            builder.AddOmnyDeployment(definition.ApplicationName, deployment, definition.Applications,
                builder.AppHostDirectory, definition.TraceSamplingRate, definition.Postgres,
                definition.Cache?.PersistentCache == CacheType.DynamoDB);
        }
        return gateway;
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
