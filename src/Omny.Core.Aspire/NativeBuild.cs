using System.Runtime.InteropServices;

namespace Omny.Core.Aspire;

internal sealed record NativeBuildCommand(string Description, string FileName, string[] Arguments,
    IReadOnlyDictionary<string, string?>? Environment = null);

/// <summary>The build machine facts that decide how a Lambda binary is compiled.</summary>
internal sealed record NativeBuildHost(bool LinuxX64, string DotnetRoot, string PackagesRoot, string? User)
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
            linux ? $"{GetEffectiveUserId()}:{GetEffectiveGroupId()}" : null);
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    [DllImport("libc", EntryPoint = "getegid")]
    private static extern uint GetEffectiveGroupId();
}

/// <summary>
/// Plans Native AOT builds for the Lambda OS. Most hosts compile inside the AWS build image for the target
/// architecture. Linux x64 hosts, including common CI runners, cross-compile against an older glibc instead,
/// so they need neither ARM64 emulation nor a second SDK.
/// </summary>
internal static class NativeBuild
{
    private const string LambdaImage = "public.ecr.aws/sam/build-dotnet10:latest";
    private const string CrossImage = "mcr.microsoft.com/dotnet-buildtools/prereqs:azurelinux-3.0-net10.0-cross";

    public static OmnyDeploymentArchitecture ResolveArchitecture(OmnyDeploymentArchitecture requested,
        OmnyDeploymentTarget target, NativeBuildHost host) =>
        requested != OmnyDeploymentArchitecture.Automatic ? requested
        : target == OmnyDeploymentTarget.Floci && host.LinuxX64 ? OmnyDeploymentArchitecture.X64
        : OmnyDeploymentArchitecture.Arm64;

    public static IEnumerable<NativeBuildCommand> Commands(string project, string output, string applicationRoot,
        string coreRoot, OmnyDeploymentArchitecture architecture, bool invariantGlobalization, NativeBuildHost host)
    {
        var arm = architecture == OmnyDeploymentArchitecture.Arm64;
        var runtime = arm ? "linux-arm64" : "linux-x64";
        string[] settings = ["--runtime", runtime, "-p:SelfContained=true", "-p:PublishAot=true",
            $"-p:InvariantGlobalization={(invariantGlobalization ? "true" : "false")}"];
        if (!host.LinuxX64)
        {
            const string application = "/workspace/application";
            const string core = "/workspace/core";
            string Mounted(string path) =>
                $"{application}/{Path.GetRelativePath(applicationRoot, path).Replace(Path.DirectorySeparatorChar, '/')}";
            yield return new($"Build {architecture} Native AOT backend", "docker", [
                "run", "--rm", "--platform", arm ? "linux/arm64" : "linux/amd64",
                // Without this, a Linux host gets output owned by root, which the publish step cannot change.
                .. host.User is { } owner ? new[] { "--user", owner, "--env", "HOME=/tmp" } : [],
                "--volume", $"{applicationRoot}:{application}", "--volume", $"{coreRoot}:{core}",
                "--workdir", application, "--env", $"OMNY_CORE_ROOT={core}", "--env", "DOTNET_CLI_HOME=/tmp/dotnet-cli",
                $"{LambdaImage}-{(arm ? "arm64" : "x86_64")}",
                "dotnet", "publish", Mounted(project), "--configuration", "Release", .. settings,
                "-p:StripSymbols=true", "--output", Mounted(output)]);
            yield break;
        }

        // Restore on the host and keep every path identical in the container, which then needs no network access.
        yield return new($"Restore {architecture} Native AOT backend", "dotnet",
            ["restore", project, .. settings, "-p:Configuration=Release"],
            new Dictionary<string, string?> { ["OMNY_CORE_ROOT"] = coreRoot });
        var mounts = new[] { applicationRoot, coreRoot, host.PackagesRoot }.Distinct(StringComparer.Ordinal)
            .SelectMany(path => new[] { "--volume", $"{path}:{path}" });
        yield return new($"Cross-compile {architecture} Native AOT backend", "docker", [
            "run", "--rm", "--platform", "linux/amd64", "--network", "none",
            .. host.User is { } user ? new[] { "--user", user } : [],
            .. mounts, "--volume", $"{host.DotnetRoot}:{host.DotnetRoot}:ro",
            "--workdir", applicationRoot, "--env", $"OMNY_CORE_ROOT={coreRoot}", "--env", "DOTNET_CLI_HOME=/tmp/dotnet-cli",
            // The host user has no home directory in the image, and .NET keeps its lock files there.
            "--env", "HOME=/tmp", "--env", $"NUGET_PACKAGES={host.PackagesRoot}",
            $"{CrossImage}-{(arm ? "arm64" : "amd64")}",
            $"{host.DotnetRoot}/dotnet", "publish", project, "--no-restore", "--configuration", "Release", .. settings,
            "-p:StripSymbols=true", $"-p:SysRoot=/crossrootfs/{(arm ? "arm64" : "x64")}", "-p:LinkerFlavor=lld",
            "-p:ObjCopyName=llvm-objcopy", "--output", output]);
    }
}
