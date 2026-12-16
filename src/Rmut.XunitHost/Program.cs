using System.Reflection;
using System.Text.Json;
using Xunit.Abstractions;
using Xunit.Sdk;

// One process per selection. Never load a test assembly into the CLI.
if (args.Length < 3 || typeof(XunitTestFramework).Assembly.GetName().Version != new Version(2, 2, 0, 3545))
    return 2;
var assembly = Assembly.LoadFrom(args[0]);
var names = args.Skip(2).ToHashSet(StringComparer.Ordinal);
var options = new SerialOptions();
var full = args.Length == 3 && args[2] == "--verify-all";
var sink = new TestSink(full);
using var framework = new XunitTestFramework(sink);
using var discovery = framework.GetDiscoverer(new ReflectionAssemblyInfo(assembly));
discovery.Find(false, sink, options);
sink.Done.Wait();
var cases = full ? sink.Tests.ToArray() : sink.Tests.Where(test => names.Contains(TestSink.Name(test))).ToArray();
if (sink.Error || cases.Length == 0 || !full && (cases.Length != names.Count ||
    !names.SetEquals(cases.Select(TestSink.Name)) || cases.Any(test => test.DisplayName != TestSink.Name(test))))
    return 2;

sink.Done.Reset();
using var executor = framework.GetExecutor(assembly.GetName());
executor.RunTests(cases, sink, options);
sink.Done.Wait();
if (sink.Error || !sink.Finished)
    return 2;
if (full)
{
    File.WriteAllText(args[1], JsonSerializer.Serialize(sink.Passed));
    return 0;
}
if (sink.Results.Count != names.Count || !names.SetEquals(sink.Results.Keys))
    return 2;
File.WriteAllText(args[1], JsonSerializer.Serialize(sink.Results));
return 0;

sealed class SerialOptions : ITestFrameworkDiscoveryOptions, ITestFrameworkExecutionOptions
{
    public T GetValue<T>(string name)
    {
        object value = name switch
        {
            "xunit.discovery.PreEnumerateTheories" => false,
            "xunit.execution.DisableParallelization" => true,
            "xunit.execution.MaxParallelThreads" => 1,
            _ => null
        };
        return value is null ? default : (T)value;
    }

    public void SetValue<T>(string key, T value) => throw new NotSupportedException();
}

sealed class TestSink(bool full) : IMessageSink
{
    public Dictionary<string, string> Passed { get; } = new(StringComparer.Ordinal);
    public bool Finished { get; private set; }
    private int skipped;
    public ManualResetEventSlim Done { get; } = new();
    public List<ITestCase> Tests { get; } = new();
    public Dictionary<string, bool> Results { get; } = new(StringComparer.Ordinal);
    public bool Error { get; private set; }

    public static string Name(ITestCase test) => test.TestMethod.TestClass.Class.Name + "." + test.TestMethod.Method.Name;

    public bool OnMessage(IMessageSinkMessage message)
    {
        if (message is ITestCaseDiscoveryMessage found)
            Tests.Add(found.TestCase);
        if (message is ITestResultMessage result)
        {
            var name = Name(result.Test.TestCase);
            if (full)
            {
                if (result is ITestSkipped)
                    skipped++;
                else if (result is not ITestPassed || !Passed.TryAdd(result.Test.DisplayName, name))
                    Error = true;
            }
            else if (result is not (ITestPassed or ITestFailed) || result.Test.DisplayName != name ||
                !Results.TryAdd(name, result is ITestPassed))
                Error = true;
        }
        if (message is IFailureInformation and not ITestFailed)
            Error = true;
        if (message is ITestAssemblyFinished summary)
        {
            Finished = true;
            if (summary.TestsRun != Results.Count + Passed.Count + skipped || summary.TestsSkipped != skipped ||
                summary.TestsFailed != Results.Values.Count(passed => !passed))
                Error = true;
        }
        if (message is IDiscoveryCompleteMessage or ITestAssemblyFinished)
            Done.Set();
        return true;
    }
}
