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
    // Starting the server again costs about a second, which only a large project is worth.
    private const int LargeProject = 100;

    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("rmut-compiler-");

    private string Record => Path.Combine(directory.FullName, "stopped.txt");

    public ProjectCompilerTargets(CompilerServer server, bool stopAfterLargeProjects)
    {
        const string property = "RmutSourceCount";
        new XElement("Project", server.Targets(),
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

    public void Dispose() => directory.Delete(recursive: true);
}
