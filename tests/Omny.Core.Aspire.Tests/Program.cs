using Omny.Core.Aspire;

var linux = new NativeBuildHost(true, "/usr/share/dotnet", "/home/build/.nuget/packages", "1001:1001");
var other = new NativeBuildHost(false, "/usr/local/share/dotnet", "/Users/build/.nuget/packages", null);

Check(NativeBuild.ResolveArchitecture(OmnyDeploymentArchitecture.Automatic, OmnyDeploymentTarget.Floci, linux) == OmnyDeploymentArchitecture.X64,
    "A local deployment on Linux x64 needs CPU emulation.");
Check(NativeBuild.ResolveArchitecture(OmnyDeploymentArchitecture.Automatic, OmnyDeploymentTarget.Floci, other) == OmnyDeploymentArchitecture.Arm64
    && NativeBuild.ResolveArchitecture(OmnyDeploymentArchitecture.Automatic, OmnyDeploymentTarget.Aws, linux) == OmnyDeploymentArchitecture.Arm64,
    "The default architecture is not ARM64.");
Check(NativeBuild.ResolveArchitecture(OmnyDeploymentArchitecture.Arm64, OmnyDeploymentTarget.Floci, linux) == OmnyDeploymentArchitecture.Arm64,
    "An explicit architecture was ignored.");
Console.WriteLine("PASS architecture selection");

var cross = Plan(OmnyDeploymentArchitecture.Arm64, linux);
Check(cross.Length == 2 && cross[0].FileName == "dotnet" && cross[0].Arguments[0] == "restore", "Packages are not restored on the host.");
Check(Has(cross[1], "--network", "none") && Has(cross[1], "--user", "1001:1001") && Has(cross[1], "--env", "HOME=/tmp") && cross[1].Arguments.Contains("--no-restore"),
    "The cross-compile step can use the network or writes files as another user.");
Check(cross[1].Arguments.Contains("linux-arm64") && cross[1].Arguments.Contains("-p:SysRoot=/crossrootfs/arm64"),
    "The ARM64 build does not use the ARM64 system root.");
Check(Has(cross[1], "--volume", "/usr/share/dotnet:/usr/share/dotnet:ro"), "The host SDK is writable in the build container.");
Check(Plan(OmnyDeploymentArchitecture.X64, linux)[1].Arguments.Contains("-p:SysRoot=/crossrootfs/x64"), "The x64 build uses the wrong system root.");
Console.WriteLine("PASS cross-compile plan");

var emulated = Plan(OmnyDeploymentArchitecture.Arm64, other);
Check(emulated.Length == 1 && Has(emulated[0], "--platform", "linux/arm64")
    && emulated[0].Arguments.Contains("/workspace/application/src/Api/Api.csproj"), "Other hosts do not build in the target container.");
var armLinux = Plan(OmnyDeploymentArchitecture.Arm64, new NativeBuildHost(false, "/usr/share/dotnet", "/home/build/.nuget/packages", "1001:1001"));
Check(Has(armLinux[0], "--user", "1001:1001") && Has(armLinux[0], "--env", "HOME=/tmp"),
    "A Linux host's container build writes files as another user.");
Console.WriteLine("PASS container build plan");

// Concurrent builds share referenced projects, so every command must keep its intermediate files to itself.
Check(cross.All(command => Has(command, "--artifacts-path", "/work/app/artifacts/build/api"))
    && Has(emulated[0], "--artifacts-path", "/workspace/application/artifacts/build/api"),
    "A backend build shares intermediate directories with other builds.");
foreach (var host in new[] { linux, other })
{
    var pulled = NativeBuild.PullCommand(OmnyDeploymentArchitecture.Arm64, host).Arguments[^1];
    Check(Plan(OmnyDeploymentArchitecture.Arm64, host)[^1].Arguments.Contains(pulled),
        "The pulled image is not the one the build runs.");
}
Console.WriteLine("PASS concurrent build plan");

Check(OmnyDeploymentPipeline.ResolveProfile(null, null) == OmnyDeploymentProfile.Standard
    && OmnyDeploymentPipeline.ResolveProfile(null, "Minimum-Cost") == OmnyDeploymentProfile.MinimumCost
    && OmnyDeploymentPipeline.ResolveProfile(OmnyDeploymentProfile.Standard, "minimum-cost") == OmnyDeploymentProfile.Standard,
    "The deployment profile does not follow its setting.");
try
{
    OmnyDeploymentPipeline.ResolveProfile(null, "cheap");
    throw new InvalidOperationException("An unknown profile was accepted.");
}
catch (ArgumentException) { }
Check(Database(null, OmnyDeploymentProfile.MinimumCost, OmnyDeploymentTarget.Aws) == OmnyDeploymentDatabaseMode.Neon
    && Database(null, OmnyDeploymentProfile.MinimumCost, OmnyDeploymentTarget.Floci) == OmnyDeploymentDatabaseMode.Managed
    && Database(null, OmnyDeploymentProfile.Standard, OmnyDeploymentTarget.Aws) == OmnyDeploymentDatabaseMode.Managed
    && Database(OmnyDeploymentDatabaseMode.External, OmnyDeploymentProfile.MinimumCost, OmnyDeploymentTarget.Aws)
        == OmnyDeploymentDatabaseMode.External, "The profile selects the wrong database.");
Console.WriteLine("PASS deployment profile");

static OmnyDeploymentDatabaseMode Database(OmnyDeploymentDatabaseMode? configured, OmnyDeploymentProfile profile,
    OmnyDeploymentTarget target) => OmnyDeploymentPipeline.ResolveDatabaseMode(configured, profile, target);

static NativeBuildCommand[] Plan(OmnyDeploymentArchitecture architecture, NativeBuildHost host) =>
    NativeBuild.Commands("/work/app/src/Api/Api.csproj", "/work/app/artifacts/api", "/work/app/artifacts/build/api",
        "/work/app", "/work/core", architecture, true, host).ToArray();

static bool Has(NativeBuildCommand command, string option, string value) =>
    command.Arguments.Zip(command.Arguments.Skip(1)).Contains((option, value));

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
