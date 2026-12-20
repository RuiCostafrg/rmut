using System.Reflection;
using System.Text.Json;
using Xunit.Abstractions;
using Xunit.Sdk;

// The test assembly supplies xUnit through its own deps and runtimeconfig.
// A new process handles one full suite and exits before its workspace is reused.
if (args.Length != 2 || typeof(XunitTestFramework).Assembly.GetName().Version != new Version(2, 9, 3, 0))
    return 2;

var assembly = Assembly.LoadFrom(args[0]);
var options = new RunnerOptions();
var sink = new TestSink();
using var framework = new XunitTestFramework(sink);
using var discovery = framework.GetDiscoverer(new ReflectionAssemblyInfo(assembly));
discovery.Find(false, sink, options);
sink.Done.Wait();
if (sink.Error || sink.Tests.Count == 0)
    return 2;

sink.Done.Reset();
using var executor = framework.GetExecutor(assembly.GetName());
executor.RunTests(sink.Tests.ToArray(), sink, options);
sink.Done.Wait();
if (sink.Error || !sink.Finished)
    return 2;

// This process emits one fixed schema and exits. Avoid constructing a
// reflection-based serializer contract for every isolated mutant.
using var report = File.Create(args[1]);
using var writer = new Utf8JsonWriter(report);
writer.WriteStartArray();
foreach (var row in sink.Results)
{
    writer.WriteStartObject();
    writer.WriteString(nameof(Row.Display), row.Display);
    writer.WriteString(nameof(Row.Method), row.Method);
    writer.WriteBoolean(nameof(Row.Passed), row.Passed);
    writer.WriteEndObject();
}
writer.WriteEndArray();
return 0;

sealed class RunnerOptions : ITestFrameworkDiscoveryOptions, ITestFrameworkExecutionOptions
{
    public T GetValue<T>(string name)
    {
        object value = name switch
        {
            "xunit.discovery.PreEnumerateTheories" => true,
            "xunit.execution.DisableParallelization" => false,
            "xunit.execution.MaxParallelThreads" => Environment.ProcessorCount,
            _ => null
        };
        return value is null ? default : (T)value;
    }

    public void SetValue<T>(string key, T value) => throw new NotSupportedException();
}

sealed record Row(string Display, string Method, bool Passed);

sealed class TestSink : IMessageSink
{
    public ManualResetEventSlim Done { get; } = new();
    public List<ITestCase> Tests { get; } = [];
    public List<Row> Results { get; } = [];
    public bool Error { get; private set; }
    public bool Finished { get; private set; }

    public bool OnMessage(IMessageSinkMessage message)
    {
        lock (Results)
        {
            if (message is ITestCaseDiscoveryMessage found)
                Tests.Add(found.TestCase);
            if (message is ITestResultMessage result)
            {
                var method = result.Test.TestCase.TestMethod;
                if (result is not (ITestPassed or ITestFailed))
                    Error = true;
                Results.Add(new Row(result.Test.DisplayName, method.TestClass.Class.Name + "." + method.Method.Name,
                    result is ITestPassed));
            }
            if (message is IFailureInformation and not ITestFailed)
                Error = true;
            if (message is ITestAssemblyFinished summary)
            {
                Finished = true;
                if (summary.TestsRun != Results.Count || summary.TestsSkipped != 0 ||
                    summary.TestsFailed != Results.Count(row => !row.Passed))
                    Error = true;
            }
            if (message is IDiscoveryCompleteMessage or ITestAssemblyFinished)
                Done.Set();
        }
        return true;
    }
}
