using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.TestPlatform.VsTestConsole.TranslationLayer;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Client;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;

var (console, mode, built, lane, evidence) = (args[0], args[1], args[2], args[3], args[4]);
var mutantBuild = args[5];
var traced = args[6] == "trace";
var runsPerLane = int.Parse(args[7]);
const string assembly = "FluentValidation.Tests.dll";
const string testClass = "FluentValidation.Tests.RegularExpressionValidatorTests.";
var source = Path.Combine(lane, assembly);
var parameters = new ConsoleParameters();
if (traced)
{
    parameters.TraceLevel = TraceLevel.Verbose;
    parameters.LogFilePath = Path.Combine(evidence, "console.log");
}
var controller = new VsTestConsoleWrapper(console, parameters);
var discoveryMilliseconds = 0.0;
var startup = Stopwatch.StartNew();
controller.StartSession();
var startupMilliseconds = startup.Elapsed.TotalMilliseconds;
try
{
    TestCase[] cases = [];
    if (mode == "case")
    {
        CopyBuild();
        var discovery = new Discovery();
        var duration = Stopwatch.StartNew();
        controller.DiscoverTests([source], null, discovery);
        discoveryMilliseconds = duration.Elapsed.TotalMilliseconds;
        cases = discovery.Cases.Where(test => test.FullyQualifiedName.StartsWith(testClass, StringComparison.Ordinal)).ToArray();
        if (discovery.Aborted || cases.Length != 15 || cases.Select(test => test.Id).Distinct().Count() != 15 ||
            cases.Any(test => !test.Source.Equals(source, StringComparison.Ordinal) ||
                !test.Properties.Any(property => property.Id == "XunitTestCase" && test.GetPropertyValue(property) is string)))
            throw new InvalidOperationException("The selected xUnit discovery inventory is incomplete.");
        var inventory = cases.Select(test => new { test.Id, test.FullyQualifiedName, test.ExecutorUri });
        File.WriteAllText(Path.Combine(evidence, "discovered.json"), JsonSerializer.Serialize(inventory));
    }

    var pids = new HashSet<int>();
    for (var index = 0; index < runsPerLane; index++)
    {
        var mutated = index > 0 && index < runsPerLane - 1;
        CopyBuild(mutated ? mutantBuild : built);
        var token = Guid.NewGuid().ToString("N");
        var marker = Path.Combine(lane, "isolation.log");
        var results = Path.Combine(lane, "results");
        var runConfiguration = new XElement("RunConfiguration",
            new XElement("ResultsDirectory", results),
            new XElement("EnvironmentVariables",
                new XElement("RMUT_PRECOLLECTION_TOKEN", token),
                new XElement("RMUT_PRECOLLECTION_MARKER", marker)));
        var runsettings = new XElement("RunSettings", runConfiguration,
            new XElement("LoggerRunSettings", new XElement("Loggers", new XElement("Logger",
                new XAttribute("friendlyName", "trx"), new XAttribute("enabled", "true"),
                new XElement("Configuration", new XElement("LogFileName", "result.trx"))))));
        var events = new RunEvents();
        var elapsed = Stopwatch.StartNew();
        if (mode == "case")
            controller.RunTests(cases, runsettings.ToString(), events);
        else
            controller.RunTests([source], runsettings.ToString(),
                new TestPlatformOptions { TestCaseFilter = $"FullyQualifiedName~{testClass}" }, events);
        var milliseconds = elapsed.Elapsed.TotalMilliseconds;
        if (events.Error || events.Count != 15)
            throw new InvalidOperationException($"Unexpected VSTest execution ({events.Count} cases).");

        var markers = File.ReadAllLines(marker);
        var rows = markers.Select(line => line.Split('|')).ToArray();
        if (rows.Length != 15 || rows.Any(row => row is not [_, _, _] || row[0] != token ||
            Path.TrimEndingDirectorySeparator(row[2]) != lane))
            throw new InvalidOperationException("The testhost did not use the requested environment and workspace.");
        var pid = int.Parse(rows[0][1]);
        if (rows.Any(row => int.Parse(row[1]) != pid) || !pids.Add(pid))
            throw new InvalidOperationException("A testhost was reused.");
        if (!SpinWait.SpinUntil(() => !Directory.Exists($"/proc/{pid}"), TimeSpan.FromSeconds(5)))
            throw new InvalidOperationException("A testhost stayed alive after completion.");

        var trx = Path.Combine(results, "result.trx");
        File.Copy(trx, Path.Combine(evidence, $"{index}.trx"));
        var root = XDocument.Load(trx).Root!;
        var actual = root.Descendants().Where(node => node.Name.LocalName == "UnitTestResult").Select(node => new
        {
            id = Guid.Parse((string)node.Attribute("testId")!),
            name = (string)node.Attribute("testName")!,
            outcome = (string)node.Attribute("outcome")!
        }).OrderBy(test => test.id).ToArray();
        if (actual.Length != 15 || actual.Any(test => test.outcome is not ("Passed" or "Failed")) ||
            (actual.Any(test => test.outcome == "Failed") != mutated) ||
            (mode == "case" && !actual.Select(test => test.id).ToHashSet().SetEquals(cases.Select(test => test.Id))))
            throw new InvalidOperationException("The TRX test identities or outcomes differ from the selected cases.");
        File.WriteAllText(Path.Combine(evidence, $"{index}.json"),
            JsonSerializer.Serialize(new { index, milliseconds, pid, actual }));
    }
}
finally
{
    controller.EndSession();
}
File.WriteAllText(Path.Combine(evidence, "session.json"),
    JsonSerializer.Serialize(new { mode, startupMilliseconds, discoveryMilliseconds, totalMilliseconds = startup.Elapsed.TotalMilliseconds }));

void CopyBuild(string? input = null)
{
    input ??= built;
    if (Directory.Exists(lane))
        Directory.Delete(lane, recursive: true);
    Directory.CreateDirectory(lane);
    foreach (var directory in Directory.EnumerateDirectories(input, "*", SearchOption.AllDirectories))
        Directory.CreateDirectory(Path.Combine(lane, Path.GetRelativePath(input, directory)));
    foreach (var file in Directory.EnumerateFiles(input, "*", SearchOption.AllDirectories))
        File.Copy(file, Path.Combine(lane, Path.GetRelativePath(input, file)));
}

sealed class Discovery : ITestDiscoveryEventsHandler
{
    public List<TestCase> Cases { get; } = [];
    public bool Aborted { get; private set; }

    public void HandleDiscoveredTests(IEnumerable<TestCase>? tests)
    {
        if (tests is not null)
            Cases.AddRange(tests);
    }

    public void HandleDiscoveryComplete(long totalTests, IEnumerable<TestCase>? tests, bool isAborted)
    {
        HandleDiscoveredTests(tests);
        Aborted = isAborted || totalTests != Cases.Count;
    }

    public void HandleLogMessage(TestMessageLevel level, string? message) => Console.WriteLine(message);
    public void HandleRawMessage(string raw) {}
}

sealed class RunEvents : ITestRunEventsHandler
{
    public long Count { get; private set; }
    public bool Error { get; private set; }

    public void HandleTestRunComplete(TestRunCompleteEventArgs complete, TestRunChangedEventArgs? last,
        ICollection<AttachmentSet>? attachments, ICollection<string>? executors)
    {
        Count = complete.TestRunStatistics?.ExecutedTests ?? 0;
        Error = complete.IsAborted || complete.IsCanceled || complete.Error is not null;
    }

    public void HandleLogMessage(TestMessageLevel level, string? message) => Console.WriteLine(message);
    public void HandleRawMessage(string raw) {}
    public void HandleTestRunStatsChange(TestRunChangedEventArgs? args) {}
    public int LaunchProcessWithDebuggerAttached(TestProcessStartInfo info) => throw new NotSupportedException();
}
