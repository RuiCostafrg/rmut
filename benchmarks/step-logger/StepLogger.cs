using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Build.Framework;

/// <summary>Records every target and task that ran, where each is defined, and what each task was given.</summary>
public sealed class StepLogger : ILogger
{
    private StreamWriter output;
    public LoggerVerbosity Verbosity { get; set; }
    public string Parameters { get; set; }

    public void Initialize(IEventSource source)
    {
        Environment.SetEnvironmentVariable("MSBUILDLOGIMPORTS", "1");
        Verbosity = LoggerVerbosity.Diagnostic;
        output = new StreamWriter(Parameters);
        output.WriteLine(JsonSerializer.Serialize(new { kind = "logger", detailed = source is IEventSource4 }));
        if (source is IEventSource4 detailed)
            detailed.IncludeTaskInputs();
        source.AnyEventRaised += (_, e) => Record(e);
    }

    public void Shutdown() => output.Dispose();

    private void Record(BuildEventArgs e)
    {
        var context = e.BuildEventContext;
        var target = context is null ? "" : $"{context.NodeId}.{context.ProjectContextId}.{context.TargetId}";
        var task = context is null ? "" : $"{target}.{context.TaskId}";
        object row = e switch
        {
            TargetStartedEventArgs t => new { kind = "target", id = target, name = t.TargetName, file = t.TargetFile, project = t.ProjectFile },
            TaskStartedEventArgs t => new { kind = "task", id = task, target, name = t.TaskName, file = t.TaskFile, project = t.ProjectFile, assembly = t.TaskAssemblyLocation },
            TaskParameterEventArgs p when p.Kind == TaskParameterMessageKind.TaskInput => new { kind = "input", id = task, name = p.ParameterName ?? p.ItemType, values = Values(p.Items).ToArray() },
            TaskCommandLineEventArgs c => new { kind = "command", id = task, name = c.TaskName, project = c.ProjectFile, line = c.CommandLine },
            ProjectImportedEventArgs i when !i.ImportIgnored && i.ImportedProjectFile is not null => new { kind = "import", file = i.ImportedProjectFile },
            BuildMessageEventArgs m when m.Message?.StartsWith("Task Parameter:", StringComparison.Ordinal) == true => new { kind = "input", id = task, name = "", values = new[] { m.Message["Task Parameter:".Length..] } },
            TaskParameterEventArgs p => new { kind = "other", id = task, name = p.Kind.ToString() },
            _ => null
        };
        if (row is not null)
            output.WriteLine(JsonSerializer.Serialize(row));
    }

    private static IEnumerable<string> Values(System.Collections.IList items)
    {
        foreach (var item in items)
            yield return item is ITaskItem value ? value.ItemSpec : item?.ToString() ?? "";
    }
}
