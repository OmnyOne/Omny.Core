using System.Runtime.InteropServices;

namespace Omny.Core.Aspire;

internal sealed record NativeBuildCommand(string Description, string FileName, string[] Arguments,
    IReadOnlyDictionary<string, string?>? Environment = null);

/// <summary>The build machine facts that decide how a Lambda binary is compiled.</summary>
internal sealed record NativeBuildHost(bool LinuxX64, string DotnetRoot, string PackagesRoot, string? User,
    bool LinuxArm64 = false)
{
    public static NativeBuildHost Current()
    {
        // <dotnet root>/shared/Microsoft.NETCore.App/<version>/
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "../../.."));
        var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget/packages");
        var linux = OperatingSystem.IsLinux();
        return new(linux && RuntimeInformation.OSArchitecture == Architecture.X64, dotnet, packages,
            linux ? $"{GetEffectiveUserId()}:{GetEffectiveGroupId()}" : null,
            linux && RuntimeInformation.OSArchitecture == Architecture.Arm64);
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    [DllImport("libc", EntryPoint = "getegid")]
    private static extern uint GetEffectiveGroupId();
}

/// <summary>
/// Plans Native AOT builds for the Lambda OS. Linux hosts, including common CI runners, restore themselves and
/// compile with their own SDK in a small image: x64 hosts cross-compile against an older glibc, and ARM64 hosts
/// compile for ARM64 on the Lambda OS. Other builds run inside the AWS build image for the target architecture.
/// </summary>
internal static class NativeBuild
{
    private const string LambdaImage = "public.ecr.aws/sam/build-dotnet10:latest";
    // Trimmed from Microsoft's cross-compile images by .github/workflows/native-cross-image.yml.
    // Built by .github/workflows/native-arm64-image.yml.
    private const string Arm64Image =
        "ghcr.io/omnyone/omny-native-cross@sha256:c851fd6f44c5fccd5ab003890c75c42600d583304a5cffc463a92a252c85ee58";
    private const string CrossImage = "ghcr.io/omnyone/omny-native-cross";
    private const string CrossArm64Digest = "sha256:2b22b8cd5ec0346b99edfd4c5241491c00c53293af0b16ee5fb97c9fe4697a85";
    private const string CrossX64Digest = "sha256:4c346e74d2db77acc554bebfede03a33252729adde1b4762f6fb04f77b301eeb";

    public static OmnyDeploymentArchitecture ResolveArchitecture(OmnyDeploymentArchitecture requested,
        OmnyDeploymentTarget target, NativeBuildHost host) =>
        requested != OmnyDeploymentArchitecture.Automatic ? requested
        : target == OmnyDeploymentTarget.Floci && host.LinuxX64 ? OmnyDeploymentArchitecture.X64
        : OmnyDeploymentArchitecture.Arm64;

    /// <summary>An ARM64 Linux host builds for its own architecture, with no cross-compiler.</summary>
    private static bool Direct(OmnyDeploymentArchitecture architecture, NativeBuildHost host) =>
        host.LinuxArm64 && architecture == OmnyDeploymentArchitecture.Arm64;

    private static string Image(OmnyDeploymentArchitecture architecture, NativeBuildHost host)
    {
        var arm = architecture == OmnyDeploymentArchitecture.Arm64;
        if (Direct(architecture, host)) return Arm64Image;
        return host.LinuxX64 ? $"{CrossImage}@{(arm ? CrossArm64Digest : CrossX64Digest)}" : $"{LambdaImage}-{(arm ? "arm64" : "x86_64")}";
    }

    private static string Platform(OmnyDeploymentArchitecture architecture, NativeBuildHost host) =>
        !host.LinuxX64 && architecture == OmnyDeploymentArchitecture.Arm64 ? "linux/arm64" : "linux/amd64";

    /// <summary>Finds an image that the machine already has, which needs no network access.</summary>
    public static NativeBuildCommand FindImageCommand(OmnyDeploymentArchitecture architecture, NativeBuildHost host) =>
        new($"Look for the {architecture} build image.", "docker",
            ["image", "ls", "--quiet", Image(architecture, host)]);

    /// <summary>Downloads the build image, so that it arrives while the host restores and publishes.</summary>
    public static NativeBuildCommand PullCommand(OmnyDeploymentArchitecture architecture, NativeBuildHost host) =>
        new($"Pull the {architecture} build image.", "docker",
            ["pull", "--quiet", "--platform", Platform(architecture, host), Image(architecture, host)]);

    /// <param name="intermediate">Holds obj and bin files, so that concurrent builds of shared projects stay apart.</param>
    public static IEnumerable<NativeBuildCommand> Commands(string project, string output, string intermediate,
        string applicationRoot, string coreRoot, OmnyDeploymentArchitecture architecture, bool invariantGlobalization, NativeBuildHost host)
    {
        var arm = architecture == OmnyDeploymentArchitecture.Arm64;
        var runtime = arm ? "linux-arm64" : "linux-x64";
        string[] settings = ["--runtime", runtime, "-p:SelfContained=true", "-p:PublishAot=true",
            $"-p:InvariantGlobalization={(invariantGlobalization ? "true" : "false")}"];
        var direct = Direct(architecture, host);
        if (!host.LinuxX64 && !direct)
        {
            const string application = "/workspace/application";
            const string core = "/workspace/core";
            string Mounted(string path) =>
                $"{application}/{Path.GetRelativePath(applicationRoot, path).Replace(Path.DirectorySeparatorChar, '/')}";
            yield return new($"Build {architecture} Native AOT backend", "docker", [
                "run", "--rm", "--platform", Platform(architecture, host),
                // Without this, a Linux host gets output owned by root, which the publish step cannot change.
                .. host.User is { } owner ? new[] { "--user", owner, "--env", "HOME=/tmp" } : [],
                "--volume", $"{applicationRoot}:{application}", "--volume", $"{coreRoot}:{core}",
                "--workdir", application, "--env", $"OMNY_CORE_ROOT={core}", "--env", "DOTNET_CLI_HOME=/tmp/dotnet-cli",
                Image(architecture, host),
                "dotnet", "publish", Mounted(project), "--configuration", "Release", .. settings,
                "-p:StripSymbols=true", "--output", Mounted(output), "--artifacts-path", Mounted(intermediate)]);
            yield break;
        }

        // Restore on the host and keep every path identical in the container, which then needs no network access.
        yield return new($"Restore {architecture} Native AOT backend", "dotnet",
            ["restore", project, .. settings, "-p:Configuration=Release", "--artifacts-path", intermediate],
            new Dictionary<string, string?> { ["OMNY_CORE_ROOT"] = coreRoot });
        var mounts = new[] { applicationRoot, coreRoot, host.PackagesRoot }.Distinct(StringComparer.Ordinal)
            .SelectMany(path => new[] { "--volume", $"{path}:{path}" });
        string[] cross = direct ? [] : [$"-p:SysRoot=/crossrootfs/{(arm ? "arm64" : "x64")}", "-p:LinkerFlavor=lld",
            "-p:ObjCopyName=llvm-objcopy"];
        yield return new($"{(direct ? "Compile" : "Cross-compile")} {architecture} Native AOT backend", "docker", [
            "run", "--rm", "--platform", Platform(architecture, host), "--network", "none",
            .. host.User is { } user ? new[] { "--user", user } : [],
            .. mounts, "--volume", $"{host.DotnetRoot}:{host.DotnetRoot}:ro",
            "--workdir", applicationRoot, "--env", $"OMNY_CORE_ROOT={coreRoot}", "--env", "DOTNET_CLI_HOME=/tmp/dotnet-cli",
            // The host user has no home directory in the image, and .NET keeps its lock files there.
            "--env", "HOME=/tmp", "--env", $"NUGET_PACKAGES={host.PackagesRoot}",
            Image(architecture, host),
            $"{host.DotnetRoot}/dotnet", "publish", project, "--no-restore", "--configuration", "Release", .. settings,
            "-p:StripSymbols=true", .. cross, "--output", output, "--artifacts-path", intermediate]);
    }
}
