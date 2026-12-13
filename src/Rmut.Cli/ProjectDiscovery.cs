using System.Xml.Linq;

namespace Rmut.Cli;

// Collect both project outputs in the baseline build. Ambiguous captures leave
// discovery to the normal per-project MSBuild queries.
internal sealed class ProjectDiscovery : IDisposable
{
    internal static StringComparer PathComparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly DirectoryInfo folder;
    private readonly Action<string>? log;
    private readonly string production;
    private readonly string tests;
    private string Targets => Path.Combine(folder.FullName, "discovery.targets");
    private string Sources => Path.Combine(folder.FullName, "production.txt");
    private string TestPath => Path.Combine(folder.FullName, "tests.txt");

    private ProjectDiscovery(string production, string tests, string framework, Action<string>? log)
    {
        this.log = log;
        this.production = production;
        this.tests = tests;
        folder = Directory.CreateTempSubdirectory("rmut-discovery-");
        try
        {
            XElement Capture(string name, string project, string path, string lines) =>
                new("Target", new XAttribute("Name", name), new XAttribute("AfterTargets", "CoreCompile"),
                    new XAttribute("Condition", $"'$(MSBuildProjectFullPath)' == '{project}' And '$(TargetFramework)' == '{framework}'"),
                    new XElement("WriteLinesToFile", new XAttribute("File", path),
                        new XAttribute("Lines", lines), new XAttribute("Overwrite", "false")));
            new XElement("Project",
                Capture("RmutProductionDiscovery", production, Sources, "$(TargetPath);@(Compile->'%(FullPath)')"),
                Capture("RmutTestDiscovery", tests, TestPath, "$(TargetPath)")).Save(Targets);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string Argument => $"-p:CustomAfterMicrosoftCommonTargets={Targets}";

    internal static bool HasAncestorConfiguration(string root, CancellationToken cancellation)
    {
        for (var parent = Directory.GetParent(root); parent is not null; parent = parent.Parent)
        {
            cancellation.ThrowIfCancellationRequested();
            // An ancestor may import a hook indirectly. Leave evaluation to MSBuild.
            if (File.Exists(Path.Combine(parent.FullName, "Directory.Build.props")) ||
                File.Exists(Path.Combine(parent.FullName, "Directory.Build.targets")) ||
                File.Exists(Path.Combine(parent.FullName, "Directory.Build.rsp")))
                return true;
        }
        return false;
    }

    public static async Task<ProjectDiscovery?> TryCreateAsync(string root, string production, string tests, string framework,
        CompilerServer server, CancellationToken cancellation, Action<string>? log)
    {
        try
        {
            if (HasAncestorConfiguration(root, cancellation) || server.HasSdkCommonTargetsHook() || server.FindSdkEnvironmentOverride() is not null ||
                Environment.GetEnvironmentVariable("CustomAfterMicrosoftCommonTargets") is not null ||
                new[] { production, tests, Path.GetTempPath(), framework }.Any(value => value.IndexOfAny([';', '\'', '$', '%', '@']) >= 0))
                return null;
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                cancellation.ThrowIfCancellationRequested();
                if (Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".targets" or ".props" or ".rsp" &&
                    (await File.ReadAllTextAsync(path, cancellation)).Contains("CustomAfterMicrosoftCommonTargets", StringComparison.OrdinalIgnoreCase))
                    return null;
            }
            return new ProjectDiscovery(production, tests, framework, log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public async Task<(string Production, string Test, string[] Sources)?> ReadAsync(CancellationToken cancellation)
    {
        try
        {
            if (!File.Exists(Sources) || !File.Exists(TestPath) ||
                await File.ReadAllLinesAsync(TestPath, cancellation) is not [var testTarget])
                return null;
            return Validate(production, tests, await File.ReadAllLinesAsync(Sources, cancellation), testTarget, cancellation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal static (string Production, string Test, string[] Sources)? Validate(
        string production, string tests, string[] lines, string testTarget, CancellationToken cancellation = default)
    {
        var directory = Path.GetDirectoryName(production)!;
        bool Output(string project, string path) => Path.IsPathFullyQualified(path) && File.Exists(path) &&
            Workspace.Contains(Path.Combine(Path.GetDirectoryName(project)!, "bin"), path) &&
            PathComparer.Equals(Path.GetExtension(path), ".dll");
        if (lines.Length < 2 || !Output(production, lines[0]) || !Output(tests, testTarget))
            return null;

        var obj = Path.Combine(directory, "obj");
        var bin = Path.Combine(directory, "bin");
        var sources = new HashSet<string>(PathComparer);
        foreach (var path in lines.Skip(1))
        {
            cancellation.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(path) || !Workspace.Contains(directory, path) ||
                !PathComparer.Equals(Path.GetExtension(path), ".cs") || !File.Exists(path))
                return null;
            if (!Workspace.Contains(obj, path) && !sources.Add(path))
                return null;
        }
        var actual = Directory.EnumerateFiles(directory, "*.cs", new EnumerationOptions
            { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Where(path =>
            {
                cancellation.ThrowIfCancellationRequested();
                return !Workspace.Contains(obj, path) && !Workspace.Contains(bin, path);
            });
        return sources.Count != 0 && sources.SetEquals(actual)
            ? (lines[0], testTarget, sources.Order(StringComparer.Ordinal).ToArray()) : null;
    }

    public void Dispose()
    {
        try
        {
            folder.Delete(recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"Could not remove temporary discovery files: {ex.Message}");
        }
    }
}
