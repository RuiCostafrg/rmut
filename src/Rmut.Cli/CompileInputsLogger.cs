using System.Text.Json;
using Microsoft.Build.Framework;

namespace Rmut.Cli;

internal sealed record CompilerInputs(string Project, string[] Arguments, string[] GeneratedSources);

/// <summary>A kind of task that ran, and the file that asks for it.</summary>
internal sealed record BuildStep(string Task, string File);

/// <param name="Sdk">The directory of the SDK that ran the build.</param>
internal sealed record BuildRecord(string Sdk, CompilerInputs[] Production, CompilerInputs[] Others, BuildStep[] Steps);

// Runs inside the SDK's MSBuild process during the baseline build.
public sealed class CompileInputsLogger : ILogger
{
    public LoggerVerbosity Verbosity { get; set; }
    public string? Parameters { get; set; }

    private readonly Dictionary<BuildEventContext, Capture> compilations = [];
    private readonly HashSet<BuildStep> steps = [];
    private string request = "";
    private string production = "";

    public void Initialize(IEventSource eventSource)
    {
        request = Parameters ?? throw new LoggerException("A compile input capture path is required.");
        production = File.ReadAllText(request);
        ((IEventSource3)eventSource).IncludeTaskInputs();
        eventSource.TaskStarted += (_, task) =>
        {
            steps.Add(new BuildStep(task.TaskName, task.TaskFile));
            if (task.TaskName == "Csc" && task.BuildEventContext is { } context)
                compilations.Add(context, new Capture { Project = task.ProjectFile });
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
            steps.UnionWith(restore.Steps);
        var compiles = compilations.Values
            .Select(capture => new CompilerInputs(capture.Project, capture.Arguments, capture.GeneratedSources))
            .ToLookup(compile => string.Equals(compile.Project, production,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        File.WriteAllText(result, JsonSerializer.Serialize(new BuildRecord(AppContext.BaseDirectory,
            [.. compiles[true]], [.. compiles[false]], [.. steps])));
    }

    private sealed class Capture
    {
        public string Project { get; init; } = "";
        public string[] Arguments { get; set; } = [];
        public string[] GeneratedSources { get; set; } = [];
    }
}
