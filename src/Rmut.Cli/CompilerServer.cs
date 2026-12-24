using System.Xml.Linq;

namespace Rmut.Cli;

internal sealed class CompilerServer(string assembly) : IAsyncDisposable
{
    private readonly string pipe = $"rmut-{Guid.NewGuid():N}";

    // Not every compile in the SDK passes the server name on. The one for translated resources does not, so with a
    // shared compiler it starts the default server, which nobody stops. Only the main compile may use a server.
    public string[] BuildArguments => ["-nodeReuse:false", "-p:UseSharedCompilation=false",
        $"-p:SharedCompilationId={pipe}"];

    /// <summary>A command line that stops the server. The next compile starts a new one with the same name.</summary>
    public string ShutdownCommand =>
        $"\"{Path.Combine(InstallPath, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet")}\" exec \"{assembly}\" -pipename:{pipe} -shutdown";

    /// <summary>The build targets that let the main compile of a project use the private server.</summary>
    public IEnumerable<XElement> Targets()
    {
        XElement Share(string name, string when, string value) => new("Target", new XAttribute("Name", name),
            new XAttribute(when, "CoreCompile"), new XAttribute("Condition", $"'$(SharedCompilationId)' == '{pipe}'"),
            new XElement("PropertyGroup", new XElement("UseSharedCompilation", value)));
        yield return Share("RmutUsePrivateCompiler", "BeforeTargets", "true");
        yield return Share("RmutLeavePrivateCompiler", "AfterTargets", "false");
    }

    public static async Task<CompilerServer?> TryCreateAsync(string directory, TimeSpan timeout,
        CancellationToken cancellation)
    {
        try
        {
            var versionTask = DotnetProcess.RunAsync(directory, timeout, cancellation, "--version");
            var installedTask = DotnetProcess.RunAsync(directory, timeout, cancellation, "--list-sdks");
            await Task.WhenAll(versionTask, installedTask);
            var version = await versionTask;
            var installed = await installedTask;
            if (version.ExitCode != 0 || installed.ExitCode != 0)
                return null;

            var selected = version.Output.Trim();
            var prefix = selected + " [";
            var matches = installed.Output.Split('\n', StringSplitOptions.TrimEntries)
                .Where(line => line.StartsWith(prefix, StringComparison.Ordinal) && line.EndsWith(']'))
                .ToArray();
            if (matches.Length != 1)
                return null;

            var compiler = Path.Combine(matches[0][prefix.Length..^1], selected, "Roslyn", "bincore", "VBCSCompiler.dll");
            return Path.IsPathFullyQualified(compiler) && File.Exists(compiler)
                ? new CompilerServer(compiler)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private DirectoryInfo SdkDirectory => Directory.GetParent(assembly)!.Parent!.Parent!;

    public string SdkPath => SdkDirectory.FullName;
    public string InstallPath => SdkDirectory.Parent!.Parent!.FullName;

    public bool IsSdkDirectory(string path) => SameFullPath(path, SdkDirectory.FullName);

    public string? FindSdkEnvironmentOverride()
    {
        if (Environment.GetEnvironmentVariable("MSBuildExtensionsPath") is { } extensions &&
            !IsSdkDirectory(extensions))
            return "MSBuildExtensionsPath";

        if (Environment.GetEnvironmentVariable("MSBuildSDKsPath") is { } sdks &&
            !SameFullPath(sdks, Path.Combine(SdkDirectory.FullName, "Sdks")))
            return "MSBuildSDKsPath";

        return null;
    }

    private static bool SameFullPath(string path, string expected) =>
        Path.IsPathFullyQualified(path) &&
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).Equals(expected, StringComparison.Ordinal);

    public bool HasSdkCommonTargetsHook() => SdkDirectory.EnumerateDirectories("v*")
        .Any(directory => File.Exists(Path.Combine(directory.FullName, "Custom.After.Microsoft.Common.targets")));

    public bool IsSdkAnalyzer(string path)
    {
        var sdk = SdkDirectory;
        var packs = Path.Combine(sdk.Parent!.Parent!.FullName, "packs");
        return Workspace.Contains(sdk.FullName, path) || Workspace.Contains(packs, path);
    }

    public Task<ProcessResult> ReplayAsync(string directory, TimeSpan timeout, CancellationToken cancellation,
        string[] arguments, bool standalone)
    {
        string[] shared = standalone ? [] : [$"/shared:{pipe}"];
        return DotnetProcess.RunAsync(directory, timeout, cancellation,
            ["exec", Path.Combine(Path.GetDirectoryName(assembly)!, "csc.dll"), .. shared,
                "/noconfig", .. arguments, "/warnaserror+:0436"]);
    }

    public Task<ProcessResult> CompileAsync(string directory, TimeSpan timeout, CancellationToken cancellation,
        string[] arguments) => DotnetProcess.RunAsync(directory, timeout, cancellation,
            new Dictionary<string, string>([SplitBuild.ShortLived]),
            ["exec", Path.Combine(Path.GetDirectoryName(assembly)!, "csc.dll"), $"/shared:{pipe}", "/noconfig", .. arguments]);

    public async ValueTask DisposeAsync()
    {
        var shutdown = await DotnetProcess.RunAsync(Path.GetDirectoryName(assembly)!, TimeSpan.FromSeconds(15), CancellationToken.None,
            "exec", assembly, $"-pipename:{pipe}", "-shutdown");
        if (shutdown.ExitCode != 0)
            throw new IOException($"Could not stop the private compiler server. {shutdown.Diagnostics}");
    }
}
