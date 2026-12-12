using System.Xml.Linq;

namespace Rmut.Cli;

// Collect both project outputs in the baseline build. Ambiguous captures leave
// discovery to the normal per-project MSBuild queries.
internal sealed class ProjectDiscovery : IDisposable
{
    private readonly DirectoryInfo folder;
    private readonly string production;
    private readonly string tests;
    private string Targets => Path.Combine(folder.FullName, "discovery.targets");
    private string Sources => Path.Combine(folder.FullName, "production.txt");
    private string TestPath => Path.Combine(folder.FullName, "tests.txt");

    private ProjectDiscovery(string production, string tests, string framework)
    {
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

    public static ProjectDiscovery? TryCreate(string root, string production, string tests, string framework,
        CompilerServer server)
    {
        try
        {
            if (server.HasSdkCommonTargetsHook() || server.FindSdkEnvironmentOverride() is not null ||
                Environment.GetEnvironmentVariable("CustomAfterMicrosoftCommonTargets") is not null ||
                new[] { production, tests, Path.GetTempPath(), framework }.Any(value => value.IndexOfAny([';', '\'', '$', '%', '@']) >= 0))
                return null;
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".targets" or ".props" or ".rsp" &&
                    File.ReadAllText(path).Contains("CustomAfterMicrosoftCommonTargets", StringComparison.OrdinalIgnoreCase))
                    return null;
            }
            return new ProjectDiscovery(production, tests, framework);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public (string Production, string Test, string[] Sources)? Read()
    {
        try
        {
            if (!File.Exists(Sources) || !File.Exists(TestPath) ||
                File.ReadAllLines(TestPath) is not [var testTarget])
                return null;
            return Validate(production, tests, File.ReadAllLines(Sources), testTarget);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal static (string Production, string Test, string[] Sources)? Validate(
        string production, string tests, string[] lines, string testTarget)
    {
        var directory = Path.GetDirectoryName(production)!;
        bool Output(string project, string path) => Path.IsPathFullyQualified(path) && File.Exists(path) &&
            Workspace.Contains(Path.Combine(Path.GetDirectoryName(project)!, "bin"), path) &&
            Path.GetExtension(path) == ".dll";
        if (lines.Length < 2 || !Output(production, lines[0]) || !Output(tests, testTarget))
            return null;

        var obj = Path.Combine(directory, "obj");
        var bin = Path.Combine(directory, "bin");
        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in lines.Skip(1))
        {
            if (!Path.IsPathFullyQualified(path) || !Workspace.Contains(directory, path) ||
                Path.GetExtension(path) != ".cs" || !File.Exists(path))
                return null;
            if (!Workspace.Contains(obj, path) && !sources.Add(path))
                return null;
        }
        var actual = Directory.EnumerateFiles(directory, "*.cs", new EnumerationOptions
            { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Where(path => !Workspace.Contains(obj, path) && !Workspace.Contains(bin, path));
        return sources.Count != 0 && sources.SetEquals(actual)
            ? (lines[0], testTarget, sources.Order(StringComparer.Ordinal).ToArray()) : null;
    }

    public void Dispose() => folder.Delete(recursive: true);
}
