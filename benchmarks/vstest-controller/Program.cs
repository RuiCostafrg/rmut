using System.Diagnostics;
using System.Xml.Linq;
using Microsoft.TestPlatform.VsTestConsole.TranslationLayer;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Client;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;

var total = Stopwatch.StartNew();
VsTestConsoleWrapper? wrapper = null;
try
{
    foreach (var (source, index) in args.Skip(2).Select((path, index) => (path, index)))
    {
        var elapsed = Stopwatch.StartNew();
        if (wrapper is null)
        {
            wrapper = new VsTestConsoleWrapper(args[0]);
            wrapper.StartSession();
        }
        var results = Path.Combine(Path.GetDirectoryName(source)!, "test-results");
        var settings = new XElement("RunSettings",
            new XElement("RunConfiguration", new XElement("ResultsDirectory", results),
                new XElement("EnvironmentVariables", new XElement("RMUT_PROBE_TOKEN", index))),
            new XElement("LoggerRunSettings", new XElement("Loggers", new XElement("Logger",
                new XAttribute("friendlyName", "trx"), new XAttribute("enabled", "true"),
                new XElement("Configuration", new XElement("LogFileName", "result.trx"))))));
        var events = new Events();
        wrapper.RunTests([source], settings.ToString(), events);
        if (!File.Exists(Path.Combine(results, "result.trx")) || events.Count == 0 || events.Failed)
            throw new Exception("Invalid test result");
        Console.WriteLine($"{index} {elapsed.Elapsed.TotalMilliseconds:F1} ms {events.Count} tests");
        if (args[1] == "fresh")
        {
            wrapper.EndSession();
            wrapper = null;
        }
    }
}
finally
{
    wrapper?.EndSession();
    Console.WriteLine($"TranslationLayer wall {total.Elapsed.TotalMilliseconds:F1} ms");
}

sealed class Events : ITestRunEventsHandler
{
    public long Count { get; private set; }
    public bool Failed { get; private set; }
    public void HandleTestRunComplete(TestRunCompleteEventArgs complete, TestRunChangedEventArgs? last,
        ICollection<AttachmentSet>? attachments, ICollection<string>? executors)
    {
        Count = complete.TestRunStatistics?.ExecutedTests ?? 0;
        Failed = complete.IsAborted || complete.IsCanceled || complete.Error is not null;
        Console.WriteLine($"Completed: {complete.Error}");
    }
    public void HandleLogMessage(TestMessageLevel level, string? message) => Console.WriteLine(message);
    public void HandleRawMessage(string raw) {}
    public void HandleTestRunStatsChange(TestRunChangedEventArgs? args) {}
    public int LaunchProcessWithDebuggerAttached(TestProcessStartInfo info) => throw new NotSupportedException();
}
