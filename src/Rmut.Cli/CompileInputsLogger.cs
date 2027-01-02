using System.Collections;
using System.Text.Json;
using Microsoft.Build.Framework;

namespace Rmut.Cli;

internal sealed record CompilerInputs(string Project, string[] Arguments, string[] GeneratedSources);

/// <summary>A kind of task that ran, the file that asks for it, and the assembly that holds it.</summary>
internal sealed record BuildStep(string Task, string File, string? Assembly = null);

/// <param name="Sdk">The directory of the SDK that ran the build.</param>
/// <param name="Production">
/// The compiles of the production project, one for each target framework that the build needed. The tests use the first one.
/// </param>
/// <param name="Settings">
/// The values of <see cref="CompileInputsLogger.SettingNames"/>, once for each time that MSBuild loaded the production project.
/// </param>
/// <param name="Outputs">For each project, the paths of its assembly. A project for several target frameworks has several.</param>
internal sealed record BuildRecord(string Sdk, CompilerInputs[] Production, CompilerInputs[] Others, BuildStep[] Steps,
    Dictionary<string, string>[] Settings, Dictionary<string, string[]> Outputs)
{
    /// <summary>The assembly of a project, or null when the build did not name exactly one.</summary>
    public string? OutputOf(string project) => Outputs.GetValueOrDefault(project) is [var output] ? output : null;
}

// Runs inside the SDK's MSBuild process during the baseline build.
public sealed class CompileInputsLogger : ILogger
{
    /// <summary>The directory of the compiler's output, which tells the target frameworks of a project apart.</summary>
    internal const string OutputDirectory = "IntermediateOutputPath";

    // MSBuild itself acts on the first five. The next two select another compiler.
    internal static readonly string[] SettingNames = ["MSBuildTreatWarningsAsErrors", "TreatWarningsAsErrors",
        "MSBuildWarningsAsErrors", "WarningsAsErrors", "MSBuildWarningsNotAsErrors", "CscToolPath", "CscToolExe", OutputDirectory];

    public LoggerVerbosity Verbosity { get; set; }
    public string? Parameters { get; set; }

    private readonly Dictionary<BuildEventContext, Capture> compilations = [];
    private readonly HashSet<BuildStep> steps = [];
    private readonly List<Dictionary<string, string>> settings = [];
    private readonly HashSet<(string Project, string Path)> outputs = [];
    private string request = "";
    private string production = "";

    public void Initialize(IEventSource eventSource)
    {
        request = Parameters ?? throw new LoggerException("A compile input capture path is required.");
        production = File.ReadAllText(request);
        ((IEventSource3)eventSource).IncludeTaskInputs();
        eventSource.TaskStarted += (_, task) =>
        {
            steps.Add(new BuildStep(task.TaskName, task.TaskFile, task.TaskAssemblyLocation));
            if (task.TaskName == "Csc" && task.BuildEventContext is { } context)
                compilations.Add(context, new Capture { Project = task.ProjectFile });
        };
        // These are the final values, whether a project, a package, the environment or a response file set them.
        eventSource.AnyEventRaised += (_, raised) =>
        {
            if (raised is not ProjectEvaluationFinishedEventArgs { Properties: { } properties, ProjectFile: { } file })
                return;
            if (IsProduction(file))
                settings.Add(Read(properties, SettingNames));
            // MSBuild also loads a project for several target frameworks without one, and then it names no assembly.
            if (Read(properties, ["TargetPath"]).GetValueOrDefault("TargetPath") is { Length: > 0 } path)
                outputs.Add((file, path));
        };
        eventSource.MessageRaised += (_, message) =>
        {
            if (message is not TaskParameterEventArgs parameter ||
                parameter.BuildEventContext is not { } context ||
                !compilations.TryGetValue(context, out var capture))
                return;

            if (parameter.Kind == TaskParameterMessageKind.TaskInput && parameter.ParameterName == "Sources")
                capture.GeneratedSources = parameter.Items.OfType<ITaskItem>()
                    .Where(item => string.Equals(item.GetMetadata("AutoGen"), "true", StringComparison.OrdinalIgnoreCase))
                    .Select(item => item.ItemSpec)
                    .ToArray();
            if (parameter.Kind == TaskParameterMessageKind.TaskOutput && parameter.ParameterName == "CommandLineArgs")
                capture.Arguments = parameter.Items.OfType<ITaskItem>().Select(item => item.ItemSpec).ToArray();
        };
    }

    // `dotnet build --framework` restores in a separate process, which loads this logger too.
    // Keep the request intact for the build that follows, and keep the steps of the restore.
    public void Shutdown()
    {
        var result = request + ".result";
        if (File.Exists(result) && JsonSerializer.Deserialize<BuildRecord>(File.ReadAllText(result)) is { } restore)
        {
            steps.UnionWith(restore.Steps);
            settings.AddRange(restore.Settings);
            outputs.UnionWith(restore.Outputs.SelectMany(project => project.Value, (project, path) => (project.Key, path)));
        }
        var compiles = compilations.Values
            .Select(capture => new CompilerInputs(capture.Project, capture.Arguments, capture.GeneratedSources))
            .ToLookup(compile => IsProduction(compile.Project));
        File.WriteAllText(result, JsonSerializer.Serialize(new BuildRecord(AppContext.BaseDirectory,
            [.. compiles[true]], [.. compiles[false]], [.. steps], [.. settings],
            outputs.GroupBy(output => output.Project, output => output.Path).ToDictionary(paths => paths.Key, paths => paths.ToArray()))));
    }

    private bool IsProduction(string project) => string.Equals(project, production,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static Dictionary<string, string> Read(IEnumerable properties, string[] names)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in properties)
        {
            // The type depends on whether MSBuild loaded the project in this process. One of them is in an assembly
            // that only the SDK has.
            var (name, value) = property is DictionaryEntry entry ? (entry.Key as string, entry.Value as string)
                : (Member(property, "Name") ?? Member(property, "Key"), Member(property, "EvaluatedValue") ?? Member(property, "Value"));
            if (name is null)
                throw new LoggerException("The properties of the project could not be read.");
            if (names.Contains(name, StringComparer.OrdinalIgnoreCase))
                values[name] = value ?? "";
        }
        return values;

        static string? Member(object property, string member) => property.GetType().GetProperty(member)?.GetValue(property) as string;
    }

    private sealed class Capture
    {
        public string Project { get; init; } = "";
        public string[] Arguments { get; set; } = [];
        public string[] GeneratedSources { get; set; } = [];
    }
}
