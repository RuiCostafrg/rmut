using System.Xml.Linq;

namespace Rmut.Cli;

/// <summary>
/// Lets the original build use the private compiler, and can stop that compiler after a large project. The server never
/// gives memory back, so without the stop the memory for the largest project is still in use while MSBuild builds the
/// rest. MSBuild starts a new server for the next project. Stopping is safe only on one MSBuild node, where no other
/// project can be using the server.
/// </summary>
internal sealed class ProjectCompilerTargets : IDisposable
{
    // A restart costs about 0.7 s for every project size, and the memory it frees grows with the project: about 40 MiB
    // for 50 files of 5 KB, 100 MiB for 150 files and 250 MiB for 400 files. There is no natural limit in between.
    // This one restarts only when that frees more than about 100 MiB.
    private const int LargeProject = 150;

    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("rmut-compiler-");

    private string Record => Path.Combine(directory.FullName, "stopped.txt");

    private string TestTargetRecord => Path.Combine(directory.FullName, "test-target.txt");

    public ProjectCompilerTargets(CompilerServer server, bool stopAfterLargeProjects, string testProject)
    {
        const string property = "RmutSourceCount";
        // MSBuild would read these characters as something else than a part of the path.
        var recordTestTarget = testProject.IndexOfAny([';', '\'', '$', '%', '@']) < 0;
        new XElement("Project", server.Targets(),
            !recordTestTarget ? null : new XElement("Target", new XAttribute("Name", "RmutRecordTestTarget"), new XAttribute("AfterTargets", "CoreCompile"),
                new XAttribute("Condition", $"'$(MSBuildProjectFullPath)' == '{testProject}'"),
                new XElement("WriteLinesToFile", new XAttribute("File", TestTargetRecord), new XAttribute("Lines", "$(TargetPath)"))),
            !stopAfterLargeProjects ? null : new XElement("Target", new XAttribute("Name", "RmutRestartCompiler"), new XAttribute("AfterTargets", "CoreCompile"),
                new XElement("PropertyGroup", new XElement(property, "@(Compile->Count())")),
                new XElement("Exec", new XAttribute("Command", server.ShutdownCommand),
                    new XAttribute("Condition", $"$({property}) > {LargeProject}")),
                new XElement("WriteLinesToFile", new XAttribute("File", Record),
                    new XAttribute("Lines", "$(MSBuildProjectName)"),
                    new XAttribute("Condition", $"$({property}) > {LargeProject}"))))
            .Save(Targets);
    }

    private string Targets => Path.Combine(directory.FullName, "compiler.targets");

    public string BuildArgument => $"-p:CustomAfterMicrosoftCommonTargets={Targets}";

    public string Contents => File.ReadAllText(Targets);

    /// <summary>The projects after which the server was stopped.</summary>
    public string[] Projects => File.Exists(Record) ? File.ReadAllLines(Record) : [];

    /// <summary>The test assembly, or null when the build did not name exactly one.</summary>
    public string? TestTarget => File.Exists(TestTargetRecord) && File.ReadAllLines(TestTargetRecord) is [var target] ? target : null;

    public void Dispose() => directory.Delete(recursive: true);
}
