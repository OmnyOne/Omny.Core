using System.Diagnostics;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;

namespace Omny.Core.Aspire;

internal sealed class OmnyDeploymentResource(
    string name,
    string applicationName,
    OmnyDeploymentDefinition definition,
    OmnyApplicationDefinition[] applications,
    string appHostDirectory,
    double traceSamplingRate,
    PostgresOptions? postgres,
    OmnyDeploymentProfile profile,
    OmnyDeploymentDatabaseMode databaseMode) : Resource(name)
{
    public OmnyDeploymentProfile Profile { get; } = profile;
    public OmnyDeploymentDatabaseMode DatabaseMode { get; } = databaseMode;
    public string ApplicationName { get; } = applicationName;
    public OmnyDeploymentDefinition Definition { get; } = definition;
    public OmnyApplicationDefinition[] Applications { get; } = applications;
    public string AppHostDirectory { get; } = appHostDirectory;
    public double TraceSamplingRate { get; } = traceSamplingRate;
    public PostgresOptions? Postgres { get; } = postgres;
    public bool CacheTable { get; init; }
}

internal static class OmnyDeploymentPipeline
{
    public const string ProfileSetting = "OMNY_DEPLOY_PROFILE";

    public static OmnyDeploymentProfile ResolveProfile(OmnyDeploymentProfile? configured, string? setting) =>
        configured ?? setting?.Trim().ToLowerInvariant() switch
        {
            null or "" or "standard" => OmnyDeploymentProfile.Standard,
            "minimum-cost" => OmnyDeploymentProfile.MinimumCost,
            _ => throw new ArgumentException($"Unsupported {ProfileSetting} '{setting}'. Use 'standard' or 'minimum-cost'.")
        };

    public static OmnyDeploymentDatabaseMode ResolveDatabaseMode(OmnyDeploymentDatabaseMode? configured,
        OmnyDeploymentProfile profile, OmnyDeploymentTarget target) => configured
            ?? (profile == OmnyDeploymentProfile.MinimumCost && target == OmnyDeploymentTarget.Aws
                ? OmnyDeploymentDatabaseMode.Neon : OmnyDeploymentDatabaseMode.Managed);

    private static string ManifestName(OmnyDeploymentProfile profile) =>
        profile == OmnyDeploymentProfile.MinimumCost ? "minimum-cost" : "standard";

    [AspireExportIgnore(Reason = "Deployment resources are registered by the shared AddOmnyApplication composition entry point.")]
    public static IResourceBuilder<OmnyDeploymentResource> AddOmnyDeployment(
        this IDistributedApplicationBuilder builder,
        string applicationName,
        OmnyDeploymentDefinition definition,
        OmnyApplicationDefinition[] applications,
        string appHostDirectory,
        double traceSamplingRate,
        PostgresOptions? postgres,
        bool cacheTable = false)
    {
        var profile = ResolveProfile(definition.Profile, builder.Configuration[ProfileSetting]);
        var databaseMode = ResolveDatabaseMode(definition.DatabaseMode, profile, definition.Target);
        if (!System.Text.RegularExpressions.Regex.IsMatch(applicationName,
                "^[a-z0-9]+(?:-[a-z0-9]+)*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)
            || applicationName.Length > 48)
            throw new ArgumentException("ApplicationName must be a lowercase DNS-style name of at most 48 characters.", nameof(applicationName));
        if (definition.Region.Length is < 1 or > 32 || definition.Region.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character != '-'))
            throw new ArgumentException("Deployment Region must be a valid AWS-style region identifier.", nameof(definition));
        if (definition.BackendMemoryMb is < 128 or > 10240 || definition.BackendTimeoutSeconds is < 1 or > 900)
            throw new ArgumentOutOfRangeException(nameof(definition), "Backend memory must be 128–10240 MB and timeout 1–900 seconds.");
        foreach (var (key, source) in definition.EnvironmentReferences)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(key, "^[A-Za-z_][A-Za-z0-9_]*$",
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant)
                || !System.Text.RegularExpressions.Regex.IsMatch(source, "^[A-Za-z_][A-Za-z0-9_]*$",
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant))
                throw new ArgumentException("Deployment environment-reference keys and source names must be environment variable identifiers.", nameof(definition));
            if (definition.Environment.ContainsKey(key))
                throw new ArgumentException($"Deployment environment key '{key}' cannot be both a literal and a secret reference.", nameof(definition));
        }

        if (databaseMode != OmnyDeploymentDatabaseMode.None && postgres is null)
            throw new ArgumentException("PostgresOptions are required unless DatabaseMode is None.", nameof(postgres));
        if (databaseMode == OmnyDeploymentDatabaseMode.Neon && definition.Target != OmnyDeploymentTarget.Aws)
            throw new ArgumentException("Neon databases are available for AWS deployments; use a managed database for emulators.", nameof(definition));
        if (definition.IdentityMode == OmnyDeploymentIdentityMode.Managed && definition.Target != OmnyDeploymentTarget.Aws)
            throw new ArgumentException("Managed Cognito identity is available for AWS deployments; use an external identity for emulators.", nameof(definition));
        if (definition.CognitoDomainPrefix is { } domainPrefix
            && !System.Text.RegularExpressions.Regex.IsMatch(domainPrefix,
                "^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            throw new ArgumentException("CognitoDomainPrefix must be a lowercase DNS label of at most 63 characters.", nameof(definition));

        if (definition.PublicDomain is { } publicDomain
            && (publicDomain.Length > 253 || !System.Text.RegularExpressions.Regex.IsMatch(publicDomain,
                "^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\\.)+[a-z]{2,63}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)))
            throw new ArgumentException("PublicDomain must be a lowercase domain name without a scheme, port, or path.", nameof(definition));

        if (definition.EventBackend is { } eventBackend
            && !applications.Any(application => !application.IsFrontend && application.Name == eventBackend))
            throw new ArgumentException($"EventBackend '{eventBackend}' must name a configured backend.", nameof(definition));
        if (definition.EventBackend is not null && databaseMode == OmnyDeploymentDatabaseMode.None)
            throw new ArgumentException("EventBackend requires a deployment database.", nameof(definition));

        var resource = new OmnyDeploymentResource($"{applicationName}-deployment", applicationName,
            definition, applications, appHostDirectory, traceSamplingRate, postgres, profile, databaseMode)
            { CacheTable = cacheTable };
        var publishStep = $"{applicationName}-publish-deployment-assets";
        var previewStep = $"{applicationName}-deployment-preview";
        var deployStep = $"{applicationName}-deployment-apply";
        var destroyPreviewStep = $"{applicationName}-deployment-destroy-preview";
        var destroyStep = $"{applicationName}-deployment-destroy";

        return builder.AddResource(resource)
            .WithPipelineStepFactory(publishStep, context => PublishAsync(context, resource),
                requiredBy: [WellKnownPipelineSteps.Publish],
                description: "Build deployment artifacts for the configured application.")
            .WithPipelineStepFactory(previewStep, context => PulumiAsync(context, resource, "preview"),
                dependsOn: [publishStep],
                description: "Preview resources in the configured deployment target.")
            .WithPipelineStepFactory(deployStep, context => PulumiAsync(context, resource, "up"),
                dependsOn: [publishStep], requiredBy: [WellKnownPipelineSteps.Deploy],
                description: "Deploy the application to the configured target.")
            .WithPipelineStepFactory(destroyPreviewStep, context => PulumiAsync(context, resource, "destroy-preview"),
                description: "Show exactly which application resources a destroy would remove.")
            .WithPipelineStepFactory(destroyStep, context => PulumiAsync(context, resource, "destroy"),
                dependsOn: [destroyPreviewStep],
                description: "Delete only the resources owned by the configured deployment stack.");
    }

    private static async Task PublishAsync(PipelineStepContext context, OmnyDeploymentResource resource)
    {
        var frontends = resource.Applications.Where(application => application.IsFrontend).ToArray();
        var backends = resource.Applications.Where(application => !application.IsFrontend).ToArray();
        if (frontends.Length != 1)
            throw new InvalidOperationException("Deployment requires exactly one frontend application.");
        if (backends.Length == 0 || backends.Any(application => application.Runtime != OmnyApplicationRuntime.Dotnet))
            throw new InvalidOperationException("Deployment currently requires one or more C# backend applications.");

        var applicationRoot = ResolveRoot(resource.Definition.ApplicationRoot, resource.AppHostDirectory,
            Path.GetFullPath(Path.Combine(resource.AppHostDirectory, "../..")));
        var coreRoot = ResolveRoot(resource.Definition.CoreRoot, resource.AppHostDirectory,
            Environment.GetEnvironmentVariable("OMNY_CORE_ROOT") ??
            Path.GetFullPath(Path.Combine(resource.AppHostDirectory, "../../vendor/omny-core")));
        if (!Directory.Exists(coreRoot))
            throw new DirectoryNotFoundException($"The Omny.Core source checkout was not found at '{coreRoot}'.");

        var outputRoot = Path.Combine(applicationRoot, "artifacts", resource.ApplicationName, "deployment");
        var uiDirectory = Path.Combine(outputRoot, "ui");
        var apiArtifacts = Path.Combine(outputRoot, "backends");
        Directory.CreateDirectory(outputRoot);
        Directory.CreateDirectory(apiArtifacts);
        if (Directory.Exists(uiDirectory)) Directory.Delete(uiDirectory, recursive: true);

        var ui = frontends[0];
        if (ui.Runtime != OmnyApplicationRuntime.Dotnet || !ui.ProjectPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The frontend must be a publishable C# static-web project.");
        var uiProject = ResolveProject(ui.ProjectPath, resource.AppHostDirectory);
        var uiPublish = Path.Combine(outputRoot, "ui-publish");
        // Publish adds to this directory, so files from earlier builds would be uploaded again.
        if (Directory.Exists(uiPublish)) Directory.Delete(uiPublish, recursive: true);
        await RunAsync(context, "dotnet", ["publish", uiProject, "--configuration", "Release", "--output", uiPublish],
            applicationRoot, null, $"Publish frontend '{ui.Name}'.");
        var publishedUi = Path.Combine(uiPublish, "wwwroot");
        if (!Directory.Exists(publishedUi))
            throw new DirectoryNotFoundException($"The published frontend did not contain a wwwroot directory: {uiPublish}");
        CopyDirectory(publishedUi, uiDirectory);

        var architecture = NativeBuild.ResolveArchitecture(resource.Definition.Architecture, resource.Definition.Target,
            NativeBuildHost.Current());
        var backendOutputs = new List<DeploymentBackend>();
        var migrationFiles = resource.DatabaseMode != OmnyDeploymentDatabaseMode.None
            && resource.Postgres is { } postgres
            ? ResolveMigrationFiles(postgres, resource.AppHostDirectory)
            : [];
        foreach (var backend in backends)
        {
            if (!backend.ProjectPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Backend '{backend.Name}' must reference a C# project file.");
            var project = ResolveProject(backend.ProjectPath, resource.AppHostDirectory);
            var output = Path.Combine(apiArtifacts, backend.Name);
            if (Directory.Exists(output)) Directory.Delete(output, recursive: true);
            Directory.CreateDirectory(output);
            if (migrationFiles.Length > 0)
            {
                var migrationDirectory = Path.Combine(output, "migrations");
                Directory.CreateDirectory(migrationDirectory);
                foreach (var migration in migrationFiles)
                    File.Copy(migration, Path.Combine(migrationDirectory, Path.GetFileName(migration)), overwrite: true);
            }
            foreach (var command in NativeBuild.Commands(project, output, applicationRoot, coreRoot, architecture,
                         resource.Definition.InvariantGlobalization, NativeBuildHost.Current()))
                await RunAsync(context, command.FileName, command.Arguments, applicationRoot, command.Environment,
                    $"{command.Description} '{backend.Name}'.");
            var executable = Directory.EnumerateFiles(output, "*", SearchOption.TopDirectoryOnly)
                .FirstOrDefault(path => Path.GetFileName(path).Equals(
                    Path.GetFileNameWithoutExtension(project), StringComparison.OrdinalIgnoreCase));
            if (executable is null)
                throw new FileNotFoundException($"Native AOT publish did not produce the backend executable for '{backend.Name}'.");
            var bootstrap = Path.Combine(output, "bootstrap");
            File.Move(executable, bootstrap, overwrite: true);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(bootstrap, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            // Symbols can be larger than the executable, and the function never reads them.
            foreach (var symbols in Directory.EnumerateFiles(output).Where(path => Path.GetExtension(path) is ".dbg" or ".pdb"))
                File.Delete(symbols);
            File.Copy(Path.Combine(coreRoot, "deploy", "collector.yaml"),
                Path.Combine(output, "collector.yaml"), overwrite: true);
            backendOutputs.Add(new DeploymentBackend(backend.Name, backend.Patterns, output));
        }

        var routes = resource.Applications.SelectMany(application => application.Patterns.Select(pattern =>
            new DeploymentRoute(application.Name, pattern, application.IsFrontend))).ToArray();
        var manifest = new DeploymentManifest(resource.ApplicationName, resource.Definition.Region,
            resource.Definition.Target.ToString().ToLowerInvariant(), resource.TraceSamplingRate,
            uiDirectory, backendOutputs.ToArray(), routes, resource.Definition.BackendMemoryMb,
            resource.Definition.BackendTimeoutSeconds, resource.Definition.Environment,
            resource.Definition.EnvironmentReferences, resource.DatabaseMode.ToString().ToLowerInvariant(),
            resource.Postgres?.DbName ?? "app", migrationFiles.Select(Path.GetFileName).ToArray()!,
            resource.Definition.IdentityMode.ToString().ToLowerInvariant(), resource.Definition.CognitoDomainPrefix,
            architecture == OmnyDeploymentArchitecture.X64 ? "x86_64" : "arm64", resource.Definition.EventBackend,
            resource.Definition.EmailFrom, resource.Definition.EmailRegion, resource.Definition.AlertEmail,
            ManifestName(resource.Profile), resource.Definition.PublicDomain,
            resource.Definition.Dns.ToString().ToLowerInvariant(), resource.Definition.DisplayName,
            resource.Definition.SignUp.ToString().ToLowerInvariant(), resource.Definition.LoginTheme, resource.CacheTable);
        var manifestPath = Path.Combine(outputRoot, "manifest.json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest,
            new JsonSerializerOptions { WriteIndented = true }), context.CancellationToken);
        await using var task = await context.ReportingStep.CreateTaskAsync(
            $"Prepared {backendOutputs.Count} {architecture} backend(s) and one UI", context.CancellationToken);
        await task.SucceedAsync($"Deployment manifest: {manifestPath}", context.CancellationToken);
    }

    private static async Task PulumiAsync(PipelineStepContext context, OmnyDeploymentResource resource, string operation)
    {
        var applicationRoot = ResolveRoot(resource.Definition.ApplicationRoot, resource.AppHostDirectory,
            Path.GetFullPath(Path.Combine(resource.AppHostDirectory, "../..")));
        var coreRoot = ResolveRoot(resource.Definition.CoreRoot, resource.AppHostDirectory,
            Environment.GetEnvironmentVariable("OMNY_CORE_ROOT") ??
            Path.GetFullPath(Path.Combine(resource.AppHostDirectory, "../../vendor/omny-core")));
        var deployRoot = Path.Combine(coreRoot, "deploy");
        var manifestPath = Path.Combine(applicationRoot, "artifacts", resource.ApplicationName, "deployment", "manifest.json");
        if (!File.Exists(manifestPath) && operation is not ("destroy" or "destroy-preview"))
            throw new FileNotFoundException("Deployment artifacts are missing. Run the Aspire publish step first.", manifestPath);
        var stack = resource.Definition.StackName ??
            $"{resource.ApplicationName}-{(resource.Definition.Target == OmnyDeploymentTarget.Floci ? "local" : "aws")}";
        var stateDirectory = Path.Combine(applicationRoot, ".aspire-deployment-state");
        Directory.CreateDirectory(stateDirectory);
        var backend = new Uri(stateDirectory).AbsoluteUri;
        var passphraseFile = Path.Combine(stateDirectory, $"{resource.ApplicationName}.passphrase");
        var configFile = Path.Combine(stateDirectory,
            $"{resource.ApplicationName}-{(resource.Definition.Target == OmnyDeploymentTarget.Floci ? "local" : "aws")}.yaml");

        var environment = new Dictionary<string, string?>
        {
            ["OMNY_APPLICATION_NAME"] = resource.ApplicationName,
            ["OMNY_DEPLOY_TARGET"] = resource.Definition.Target == OmnyDeploymentTarget.Floci ? "floci" : "aws",
            ["OMNY_DEPLOY_REGION"] = resource.Definition.Region,
            ["OMNY_DEPLOY_MANIFEST"] = manifestPath,
            ["OMNY_PULUMI_STACK"] = stack,
            ["OMNY_PULUMI_PASSPHRASE_FILE"] = passphraseFile,
            ["OMNY_PULUMI_CONFIG_FILE"] = configFile,
            ["AWS_REGION"] = resource.Definition.Region,
            ["AWS_DEFAULT_REGION"] = resource.Definition.Region,
            ["OMNY_DEPLOY_DATABASE_MODE"] = resource.DatabaseMode.ToString().ToLowerInvariant(),
            ["OMNY_DEPLOY_IDENTITY_MODE"] = resource.Definition.IdentityMode.ToString().ToLowerInvariant()
        };
        // Emulator state is disposable and always local. Shared AWS stacks can keep state in S3 instead.
        if (resource.Definition.Target == OmnyDeploymentTarget.Floci
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMNY_PULUMI_STATE_BUCKET")))
            environment["OMNY_PULUMI_BACKEND"] = backend;
        if (resource.Definition.Target == OmnyDeploymentTarget.Floci)
        {
            environment["AWS_ENDPOINT_URL"] = "https://localhost:4566";
            environment["AWS_ACCESS_KEY_ID"] = "test";
            environment["AWS_SECRET_ACCESS_KEY"] = "test";
        }

        if (operation == "destroy" && !string.Equals(Environment.GetEnvironmentVariable("OMNY_DESTROY_CONFIRM"),
                resource.ApplicationName, StringComparison.Ordinal))
            throw new InvalidOperationException($"Set OMNY_DESTROY_CONFIRM={resource.ApplicationName} to delete this deployment stack.");

        await RunAsync(context, "npm", ["ci"], deployRoot, environment,
            "Install the pinned infrastructure tool dependencies.");
        await RunAsync(context, "node", ["run.mjs", operation], deployRoot, environment,
            $"Pulumi {operation} for stack '{stack}'.");
    }

    private static string ResolveProject(string path, string appHostDirectory) =>
        Path.GetFullPath(path, appHostDirectory);

    private static string[] ResolveMigrationFiles(PostgresOptions postgres, string appHostDirectory)
    {
        if (string.IsNullOrWhiteSpace(postgres.ScriptsDirectory))
            throw new InvalidOperationException("A deployment with PostgreSQL requires ScriptsDirectory for runtime migrations.");
        var directories = new[] { postgres.ScriptsDirectory }.Concat(postgres.AdditionalScriptsDirectories ?? [])
            .Select(path => Path.GetFullPath(path, appHostDirectory)).ToArray();
        foreach (var directory in directories)
            if (!Directory.Exists(directory)) throw new DirectoryNotFoundException($"Migration directory was not found: {directory}");
        var files = directories.SelectMany(directory => Directory.EnumerateFiles(directory, "*.sql"))
            .Distinct(StringComparer.Ordinal).OrderBy(Path.GetFileName, StringComparer.Ordinal).ToArray();
        var duplicate = files.GroupBy(Path.GetFileName, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"Migration filename '{duplicate.Key}' appears in multiple deployment directories.");
        if (files.Length == 0) throw new InvalidOperationException("A deployment with PostgreSQL requires at least one SQL migration.");
        return files;
    }

    private static string ResolveRoot(string configured, string baseDirectory, string fallback) =>
        string.IsNullOrWhiteSpace(configured) ? Path.GetFullPath(fallback) : Path.GetFullPath(configured, baseDirectory);

    private static async Task RunAsync(PipelineStepContext context, string command, IEnumerable<string> arguments,
        string workingDirectory, IReadOnlyDictionary<string, string?>? environment, string taskName)
    {
        await using var task = await context.ReportingStep.CreateTaskAsync(taskName, context.CancellationToken);
        var start = new ProcessStartInfo(command)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (environment is not null)
            foreach (var (name, value) in environment)
                if (value is not null) start.Environment[name] = value;
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Failed to start '{command}'.");
        var stdout = process.StandardOutput.ReadToEndAsync(context.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(context.CancellationToken);
        await process.WaitForExitAsync(context.CancellationToken);
        var output = await stdout;
        var error = await stderr;
        if (!string.IsNullOrWhiteSpace(output)) Console.Write(output);
        if (!string.IsNullOrWhiteSpace(error)) Console.Error.Write(error);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"'{command}' exited with code {process.ExitCode} while it tried to {taskName}.");
        await task.SucceedAsync("Completed.", context.CancellationToken);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        foreach (var directory in Directory.EnumerateDirectories(source))
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }

    private sealed record DeploymentManifest(string ApplicationName, string Region, string Target,
        double TraceSamplingRate, string UiDirectory, DeploymentBackend[] Backends, DeploymentRoute[] Routes,
        int BackendMemoryMb, int BackendTimeoutSeconds, Dictionary<string, string> Environment,
        Dictionary<string, string> EnvironmentReferences, string DatabaseMode, string DatabaseName, string[] DatabaseScripts,
        string IdentityMode, string? CognitoDomainPrefix, string Architecture, string? EventBackend,
        string? EmailFrom, string? EmailRegion, string? AlertEmail, string Profile, string? PublicDomain, string Dns,
        string? DisplayName, string SignUp, OmnyLoginTheme? LoginTheme, bool CacheTable);

    private sealed record DeploymentBackend(string Name, string[] Patterns, string ArtifactDirectory);

    private sealed record DeploymentRoute(string Origin, string Pattern, bool Frontend);
}
