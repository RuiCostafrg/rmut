using System.Security.Cryptography;
using System.Xml.Linq;

namespace Rmut.Cli;

/// <summary>
/// Builds the original projects without keeping MSBuild and the compiler in memory together. MSBuild first writes
/// the compiler arguments, then the private compiler runs, and an ordinary MSBuild run finishes the build later.
/// That last run accepts the compiled files only when it finds them up to date. Anything else is a mismatch.
/// </summary>
internal sealed class SplitBuild(DirectoryInfo capture, string project, string testProject, string framework)
{
    private readonly Dictionary<string, string> compiled = new(StringComparer.Ordinal);

    private string TestPlanPath => Path.Combine(capture.FullName, "test-arguments.txt");

    private string RecompiledPath(string path) =>
        Path.Combine(capture.FullName, Path.GetFileNameWithoutExtension(path) + ".recompiled");

    // Profile-guided recompilation does not pay off in processes that live for a second.
    public static readonly KeyValuePair<string, string> ShortLived = new("DOTNET_TieredPGO", "0");

    public string[] CaptureArguments => [$"-p:RmutCaptureTestProject={testProject}", "-p:RmutSplit=capture",
        "-t:BuildOnlySettings;Compile", "-p:SkipCompilerExecution=true", "-p:BuildProjectReferences=false"];

    public string[] FinishArguments => [$"-p:RmutCaptureTestProject={testProject}", "-p:RmutSplit=finish",
        "-p:UseSharedCompilation=false"];

    public IEnumerable<XElement> Targets()
    {
        XElement Write(string path) => new("WriteLinesToFile", new XAttribute("File", path),
            new XAttribute("Lines", "@(CscCommandLineArgs)"), new XAttribute("Overwrite", "true"));
        yield return new XElement("Target", new XAttribute("Name", "RmutSplitTestPlan"),
            new XAttribute("AfterTargets", "CoreCompile"),
            new XAttribute("Condition", "'$(RmutSplit)' == 'capture' And '$(MSBuildProjectFullPath)' == '$(RmutCaptureTestProject)'"),
            Write(TestPlanPath));
        yield return new XElement("Target", new XAttribute("Name", "RmutSplitProductionPlan"),
            new XAttribute("AfterTargets", "Compile"),
            new XAttribute("Condition", "'$(RmutSplit)' == 'capture' And '$(MSBuildProjectFullPath)' == '$(RmutCaptureTestProject)'"),
            new XElement("MSBuild", new XAttribute("Projects", "$(RmutCaptureProject)"),
                new XAttribute("Targets", "BuildOnlySettings;Compile")));
        // MSBuild fills in the arguments only when it runs the compiler.
        yield return new XElement("Target", new XAttribute("Name", "RmutSplitCheck"),
            new XAttribute("AfterTargets", "CoreCompile"), new XAttribute("Condition", "'$(RmutSplit)' == 'finish'"),
            Write(Path.Combine(capture.FullName, "$(MSBuildProjectName).recompiled")));
    }

    /// <summary>Compiles both projects and puts the results where the finished build will have them.</summary>
    public async Task<string?> CompileAsync(CompilerServer server, string planPath, TimeSpan timeout,
        CancellationToken cancellation)
    {
        var production = Intermediate(project);
        foreach (var (path, plan) in new[] { (project, planPath), (testProject, TestPlanPath) })
        {
            if (!File.Exists(plan))
                return "MSBuild did not write the compiler arguments.";
            var directory = Path.GetDirectoryName(path)!;
            var arguments = await File.ReadAllLinesAsync(plan, cancellation);
            var assembly = Intermediate(path);
            var reference = Path.Combine(Path.GetDirectoryName(assembly)!, "refint", Path.GetFileName(assembly));
            if (arguments.Any(argument => argument.StartsWith('@')) ||
                !CompilerReplay.HasOutput(arguments, "/out:", directory, assembly) ||
                !CompilerReplay.HasOutput(arguments, "/refout:", directory, reference))
                return "The compiler arguments are outside the supported layout.";

            var compilation = await server.CompileAsync(directory, timeout, cancellation, arguments);
            if (compilation.ExitCode != 0 || !File.Exists(assembly) || !File.Exists(reference) ||
                !File.Exists(Path.ChangeExtension(assembly, ".pdb")))
                return "The original projects did not compile.";
            CopyInto(reference, Path.Combine(Path.GetDirectoryName(assembly)!, "ref"));
            compiled[assembly] = Digest(assembly);
        }

        foreach (var (assembly, destination) in new[] { (production, Output(project)), (production, Output(testProject)),
            (Intermediate(testProject), Output(testProject)) })
        {
            CopyInto(assembly, destination);
            CopyInto(Path.ChangeExtension(assembly, ".pdb"), destination);
        }

        return null;
    }

    /// <summary>Explains why the finished build cannot be trusted to be the one the compiler results came from.</summary>
    public string? FindMismatch()
    {
        foreach (var path in new[] { project, testProject })
        {
            if (!File.Exists(RecompiledPath(path)) || new FileInfo(RecompiledPath(path)).Length != 0)
                return $"MSBuild did not accept the compiled {Path.GetFileNameWithoutExtension(path)} as up to date.";
        }

        foreach (var (assembly, digest) in compiled)
        {
            string[] copies = [assembly, Path.Combine(Output(testProject), Path.GetFileName(assembly))];
            if (copies.Any(copy => !File.Exists(copy) || Digest(copy) != digest))
                return $"The finished build changed {Path.GetFileName(assembly)}.";
        }

        return null;
    }

    /// <summary>Puts the instrumented production assembly into a copy of the finished build.</summary>
    public void Install(Workspace copy, byte[] assembly, byte[] symbols)
    {
        var name = Path.GetFileNameWithoutExtension(project);
        foreach (var directory in new[] { Path.GetDirectoryName(Intermediate(project))!, Output(project), Output(testProject) })
        {
            File.WriteAllBytes(copy.Map(Path.Combine(directory, name + ".dll")), assembly);
            File.WriteAllBytes(copy.Map(Path.Combine(directory, name + ".pdb")), symbols);
        }
    }

    public (byte[] Assembly, byte[] Symbols) ReadProduction() => (File.ReadAllBytes(Intermediate(project)),
        File.ReadAllBytes(Path.ChangeExtension(Intermediate(project), ".pdb")));

    private string Intermediate(string path) => Path.Combine(Path.GetDirectoryName(path)!, "obj", "Debug", framework,
        Path.GetFileNameWithoutExtension(path) + ".dll");

    private string Output(string path) => Path.Combine(Path.GetDirectoryName(path)!, "bin", "Debug", framework);

    // The copy keeps the modification time, which MSBuild compares.
    private static void CopyInto(string file, string directory)
    {
        Directory.CreateDirectory(directory);
        File.Copy(file, Path.Combine(directory, Path.GetFileName(file)), overwrite: true);
    }

    private static string Digest(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
