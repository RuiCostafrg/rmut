using System.Collections;
using System.Reflection;
using System.Runtime.Loader;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Adapter;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;

namespace Rmut.TestHost;

internal interface ITestRunner
{
    WarmResult Run(MutantContext context, string testAssembly, WarmRun run);

    /// <summary>
    /// Drops references to the last run that the framework keeps in its own static fields. These fields are private,
    /// so a framework version may lack them. The host then finds the run's code still in use and retires the process.
    /// </summary>
    /// <returns>The names of the caches that this framework version lacks, or that have another form there.</returns>
    IReadOnlyList<string> Forget();
}

internal static class TestRunners
{
    /// <summary>Picks the runner for the one framework the project uses, or explains why there is none.</summary>
    public static (ITestRunner? Runner, string? Unsupported) Find(string testAssembly, FrameworkContext framework)
    {
        var directory = Path.GetDirectoryName(testAssembly)!;
        var adapters = Directory.GetFiles(directory, "*.dll")
            .Where(path => Path.GetFileNameWithoutExtension(path).EndsWith("testadapter", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (Directory.EnumerateFiles(directory, "xunit.v3.*.dll").Any())
            return (null, "xUnit v3 tests start their own process.");
        if (adapters.Length != 1)
            return (null, $"Expected one test adapter, found {adapters.Length}.");

        if (Path.GetFileName(adapters[0]).StartsWith("NUnit", StringComparison.OrdinalIgnoreCase))
            return (new NUnitRunner(framework.LoadFromAssemblyName(new AssemblyName("nunit.framework")), testAssembly), null);

        var executors = framework.LoadFromAssemblyPath(adapters[0]).GetTypes()
            .Where(type => type is { IsAbstract: false, IsClass: true } && typeof(ITestExecutor).IsAssignableFrom(type))
            .ToArray();
        return executors.Length == 1
            ? (new AdapterRunner(executors[0], XunitSelection.TryCreate(testAssembly, framework)), null)
            : (null, $"Expected one test executor in {Path.GetFileName(adapters[0])}, found {executors.Length}.");
    }
}

/// <summary>Calls the project's own VSTest adapter, as testhost does.</summary>
internal sealed class AdapterRunner(Type executorType, XunitSelection? selection) : ITestRunner
{
    private bool canSelect = selection is not null;
    private bool hasSelected;

    public WarmResult Run(MutantContext context, string testAssembly, WarmRun run)
    {
        if (canSelect && run.Tests is { } selected)
        {
            // The names may differ from the adapter's in this version of xUnit, or a call may fail. Until one run has found
            // every test, the next run then uses the adapter.
            canSelect = hasSelected;
            var result = selection!.Run(context, testAssembly, run);
            canSelect = hasSelected |= !selected.Except(result.Tests).Any();
            return result;
        }

        var executor = (ITestExecutor)Activator.CreateInstance(executorType)!;
        var recorder = new Recorder(run.StopAtFirstFailure ? Stop : null) { Begun = T.Now };
        try
        {
            using (context.EnterContextualReflection())
                executor.RunTests([testAssembly], new RunContext(Path.GetDirectoryName(testAssembly)!, run.Tests), recorder);
        }
        finally
        {
            (executor as IDisposable)?.Dispose();
        }

        if (recorder.First is { } firstTest)
        {
            T.Add("h.until-first-test", System.Diagnostics.Stopwatch.GetElapsedTime(recorder.Begun.Wall, firstTest.Wall).TotalMilliseconds, firstTest.Cpu - recorder.Begun.Cpu);
            T.Log("h.tests", firstTest);
        }
        return recorder.Result();

        void Stop()
        {
            StoppedRun.Begin();
            executor.Cancel();
        }
    }

    // xUnit remembers the types that it meets in assertions, in failures and as attributes of tests.
    private static readonly (string Assembly, string Type)[] XunitTables =
    [
        ("xunit.assert", "Xunit.Sdk.AssertEqualityComparer"), ("xunit.assert", "Xunit.Sdk.AssertEqualityComparer`1"),
        ("xunit.assert", "Xunit.Sdk.CollectionTrackerExtensions"), ("xunit.assert", "Xunit.Internal.AssertHelper"),
        ("xunit.execution.dotnet", "Xunit.Sdk.ExceptionUtility"), ("xunit.execution.dotnet", "Xunit.Sdk.ReflectionAttributeInfo")
    ];

    public IReadOnlyList<string> Forget()
    {
        var unknown = new List<string>();
        var loaded = AssemblyLoadContext.GetLoadContext(executorType.Assembly)!.Assemblies.ToArray();
        foreach (var assembly in loaded)
        {
            FrameworkCaches.Clear(assembly.GetType("Xunit.Sdk.SerializationHelper"));
            foreach (var (owner, name) in XunitTables.Where(table => table.Assembly == assembly.GetName().Name))
            {
                var type = assembly.GetType(name);
                // Assertions on values of type object remember the types behind them.
                if (type is { IsGenericTypeDefinition: true } && type.GetGenericArguments().Length == 1)
                    type = type.MakeGenericType(typeof(object));
                if (!FrameworkCaches.RemoveCollectible(type))
                    unknown.Add($"{owner} {name}");
            }
            // This list of loaded assemblies only serves to find types of .NET.
            if (assembly.GetName().Name == "xunit.assert" &&
                !FrameworkCaches.RemoveCollectible(assembly.GetType("Xunit.Internal.AssertHelper"), "getAssemblies"))
                unknown.Add("xunit.assert getAssemblies");
        }

        // MSTest recreates its service object, which holds most of its caches, when the next run asks for it.
        foreach (var assembly in loaded)
        {
            if (assembly.GetName().Name != "MSTestAdapter.PlatformServices")
                continue;
            const string name = "Microsoft.VisualStudio.TestPlatform.MSTest.TestAdapter.";
            assembly.GetType(name + "PlatformServiceProvider")?
                .GetProperty("Instance", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, null);
            FrameworkCaches.Clear(assembly.GetType(name + "Execution.TestMethodInfo"));
        }
        return unknown;
    }

    private sealed class RunContext(string directory, IReadOnlyList<string>? tests)
        : IRunContext, IRunSettings, ITestCaseFilterExpression
    {
        public bool KeepAlive => false;
        public bool InIsolation => true;
        public bool IsDataCollectionEnabled => false;
        public bool IsBeingDebugged => false;
        public string TestRunDirectory => directory;
        public string SolutionDirectory => directory;
        public IRunSettings RunSettings => this;
        public string SettingsXml =>
            "<RunSettings><RunConfiguration><DisableAppDomain>true</DisableAppDomain></RunConfiguration></RunSettings>";
        public ITestCaseFilterExpression? GetTestCaseFilter(
            IEnumerable<string>? supportedProperties, Func<string, TestProperty?> propertyProvider) =>
            tests is null ? null : this;
        public string TestCaseFilterValue => "";
        public bool MatchTestCase(TestCase testCase, Func<string, object?> propertyValueProvider) =>
            tests!.Contains(testCase.FullyQualifiedName);
        public ISettingsProvider? GetSettings(string? settingsName) => null;
    }

    private sealed class Recorder(Action? stop) : IFrameworkHandle
    {
        private readonly object gate = new();
        private readonly HashSet<string> tests = [];
        private int passed;
        private int failed;
        private string? failure;
        private string? failedTest;
        private string? error;
        private string? warning;

        public (long Wall, double Cpu) Begun;
        public (long Wall, double Cpu)? First;
        public bool EnableShutdownAfterTestRun { get; set; }

        public WarmResult Result() => Summary() with { Tests = [.. tests], FailedTest = failedTest };

        private WarmResult Summary() => (error, failed, passed) switch
        {
            // The fresh runner also refuses a run in which the adapter reported an error of its own.
            ({ } message, _, _) => new WarmResult(WarmOutcome.Unknown, passed, failed, message),
            (_, > 0, _) => new WarmResult(WarmOutcome.Failed, passed, failed, failure),
            (_, _, > 0) => new WarmResult(WarmOutcome.Passed, passed),
            _ => new WarmResult(WarmOutcome.Unknown, Detail: $"No tests ran. {warning}".TrimEnd())
        };

        public void RecordResult(TestResult result)
        {
            lock (gate)
            {
                if (Stopped)
                    return;
                if (result.Outcome is TestOutcome.Passed or TestOutcome.Failed)
                    tests.Add(result.TestCase.FullyQualifiedName);
                if (result.Outcome == TestOutcome.Passed)
                    passed++;
                else if (result.Outcome == TestOutcome.Failed)
                {
                    failed++;
                    failedTest ??= result.TestCase.FullyQualifiedName;
                    failure ??= $"{result.TestCase.FullyQualifiedName}: {result.ErrorMessage}";
                }
                else if (result.Outcome != TestOutcome.Skipped)
                    error ??= $"{result.TestCase.FullyQualifiedName} ended as {result.Outcome}.";
                if (!Stopped)
                    return;
            }
            stop!();
        }

        public void SendMessage(TestMessageLevel level, string message)
        {
            if (level == TestMessageLevel.Warning)
            {
                lock (gate)
                    warning ??= message;
            }

            // The xUnit adapter logs one of these for each failed test in addition to its result.
            if (level != TestMessageLevel.Error ||
                message.StartsWith("[xUnit.net ", StringComparison.Ordinal) && message.TrimEnd().EndsWith(" [FAIL]", StringComparison.Ordinal))
                return;
            lock (gate)
                error ??= message;
        }

        private bool Stopped => stop is not null && failed > 0;

        public void RecordStart(TestCase testCase)
        {
            lock (gate)
                First ??= T.Now;
        }
        public void RecordEnd(TestCase testCase, TestOutcome outcome) { }
        public void RecordAttachments(IList<AttachmentSet> attachmentSets) { }
        public int LaunchProcessWithDebuggerAttached(
            string filePath, string? workingDirectory, string? arguments, IDictionary<string, string?>? environmentVariables) =>
            throw new NotSupportedException();
    }
}

/// <summary>Calls the NUnit framework directly, because its adapter insists on a load context of its own.</summary>
internal sealed class NUnitRunner(Assembly framework, string testAssembly) : ITestRunner
{
    // NUnit can build only the named tests, which saves most of a short run in a large project.
    // It may then leave out a setup class that applies to a whole namespace.
    private bool canNarrow = !ProjectScan.UsesType(testAssembly, "NUnit.Framework", "SetUpFixtureAttribute");

    public WarmResult Run(MutantContext context, string assemblyPath, WarmRun run)
    {
        var builder = Activator.CreateInstance(Get("Api.DefaultTestAssemblyBuilder"));
        var runner = Activator.CreateInstance(Get("Api.NUnitTestAssemblyRunner"), builder)!;
        var listener = Get("Internal.TestListener").GetProperty("NULL")!.GetValue(null);
        var filterType = Get("Internal.TestFilter");
        var filter = run.Tests is null
            ? filterType.GetField("Empty")!.GetValue(null)
            : filterType.GetMethod("FromXml", [typeof(string)])!.Invoke(null,
                [new XElement("filter", new XElement("or", run.Tests.Select(test => new XElement("test", test)))).ToString()]);
        var settings = new Dictionary<string, object>();
        if (run.StopAtFirstFailure)
            settings["StopOnError"] = true;

        var narrowed = run.Tests is not null && canNarrow;
        if (narrowed)
            settings["LOAD"] = run.Tests!.Select(name => name.Split('(')[0]).Distinct().ToList();

        object result;
        using (context.EnterContextualReflection())
        {
            var assembly = context.LoadFromAssemblyPath(assemblyPath);
            runner.GetType().GetMethod("Load", [typeof(Assembly), typeof(IDictionary<string, object>)])!
                .Invoke(runner, [assembly, settings]);
            result = runner.GetType().GetMethod("Run")!.Invoke(runner, [listener, filter])!;
        }

        var type = Get("Interfaces.ITestResult");
        int Count(string name) => (int)type.GetProperty(name)!.GetValue(result)!;
        var status = Status(result);
        var passed = Count("PassCount") + Count("WarningCount");
        var failed = Count("FailCount");
        var message = type.GetProperty("Message")!.GetValue(result) as string;
        var tests = new HashSet<string>();
        string? failure = null;
        string? failedTest = null;
        CollectTests(result, tests, ref failure, ref failedTest);
        message = failure ?? message;
        // A test with a name of its own does not match its method. Build every test from now on.
        if (narrowed && run.Tests!.Except(tests).Any())
            canNarrow = false;
        return (status, failed, passed) switch
        {
            ("Failed", > 0, _) => new WarmResult(WarmOutcome.Failed, passed, failed, message) { Tests = [.. tests], FailedTest = failedTest },
            (not "Failed", 0, > 0) => new WarmResult(WarmOutcome.Passed, passed) { Tests = [.. tests] },
            _ => new WarmResult(WarmOutcome.Unknown, passed, failed, message ?? $"NUnit ended as {status}.")
        };
    }

    private void CollectTests(object result, HashSet<string> tests, ref string? failure, ref string? failedTest)
    {
        var type = Get("Interfaces.ITestResult");
        var children = ((IEnumerable)type.GetProperty("Children")!.GetValue(result)!).Cast<object>().ToArray();
        foreach (var child in children)
            CollectTests(child, tests, ref failure, ref failedTest);
        var testType = Get("Interfaces.ITest");
        var test = type.GetProperty("Test")!.GetValue(result)!;
        if ((bool)testType.GetProperty("IsSuite")!.GetValue(test)! || Status(result) is "Skipped" or "Inconclusive")
            return;
        var name = (string)testType.GetProperty("FullName")!.GetValue(test)!;
        tests.Add(name);
        if (Status(result) != "Failed")
            return;
        failedTest ??= name;
        failure ??= $"{name}: {type.GetProperty("Message")!.GetValue(result)}";
    }

    private string Status(object result)
    {
        var state = Get("Interfaces.ITestResult").GetProperty("ResultState")!.GetValue(result)!;
        return state.GetType().GetProperty("Status")!.GetValue(state)!.ToString()!;
    }

    public IReadOnlyList<string> Forget()
    {
        // These are caches keyed by the project's types and methods.
        foreach (var name in new[] { "Builders.TestMetadataCache", "Builders.MethodInfoCache", "CSharpPatternBasedAwaitAdapter" })
            FrameworkCaches.Clear(framework.GetType($"NUnit.Framework.Internal.{name}"));
        return [];
    }

    private Type Get(string name) => framework.GetType($"NUnit.Framework.{name}", throwOnError: true)!;
}
