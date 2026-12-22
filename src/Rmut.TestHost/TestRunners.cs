using System.Reflection;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Adapter;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;

namespace Rmut.TestHost;

internal interface ITestRunner
{
    WarmResult Run(MutantContext context, string testAssembly);

    /// <summary>
    /// Drops references to the last run that the framework keeps in its own static fields. These fields are private,
    /// so a framework version may lack them. The host then finds the run's code still in use and retires the process.
    /// </summary>
    void Forget();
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
            return (new NUnitRunner(framework.LoadFromAssemblyName(new AssemblyName("nunit.framework"))), null);

        var executors = framework.LoadFromAssemblyPath(adapters[0]).GetTypes()
            .Where(type => type is { IsAbstract: false, IsClass: true } && typeof(ITestExecutor).IsAssignableFrom(type))
            .ToArray();
        return executors.Length == 1
            ? (new AdapterRunner(executors[0]), null)
            : (null, $"Expected one test executor in {Path.GetFileName(adapters[0])}, found {executors.Length}.");
    }
}

/// <summary>Calls the project's own VSTest adapter, as testhost does.</summary>
internal sealed class AdapterRunner(Type executorType) : ITestRunner
{
    public WarmResult Run(MutantContext context, string testAssembly)
    {
        var recorder = new Recorder();
        var executor = (ITestExecutor)Activator.CreateInstance(executorType)!;
        try
        {
            using (context.EnterContextualReflection())
                executor.RunTests([testAssembly], new RunContext(Path.GetDirectoryName(testAssembly)!), recorder);
        }
        finally
        {
            (executor as IDisposable)?.Dispose();
        }

        return recorder.Result();
    }

    public void Forget()
    {
        // MSTest keeps the last run's cancellation token, whose callbacks captured the run's execution context.
        var services = executorType.Assembly.GetReferencedAssemblies().Prepend(executorType.Assembly.GetName())
            .Where(name => name.Name!.StartsWith("MSTest", StringComparison.Ordinal))
            .Select(name => System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(executorType.Assembly)!.LoadFromAssemblyName(name))
            .Select(assembly => assembly.GetType("Microsoft.VisualStudio.TestPlatform.MSTest.TestAdapter.PlatformServiceProvider"))
            .FirstOrDefault(type => type is not null);
        const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        if (services?.GetProperty("Instance", any)?.GetValue(null) is { } instance)
            services.GetProperty("TestRunCancellationToken", any)?.SetValue(instance, null);
    }

    private sealed class RunContext(string directory) : IRunContext, IRunSettings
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
            IEnumerable<string>? supportedProperties, Func<string, TestProperty?> propertyProvider) => null;
        public ISettingsProvider? GetSettings(string? settingsName) => null;
    }

    private sealed class Recorder : IFrameworkHandle
    {
        private readonly object gate = new();
        private int passed;
        private int failed;
        private string? failure;
        private string? error;

        public bool EnableShutdownAfterTestRun { get; set; }

        public WarmResult Result() => (error, failed, passed) switch
        {
            // The fresh runner also refuses a run in which the adapter reported an error of its own.
            ({ } message, _, _) => new WarmResult(WarmOutcome.Unknown, passed, failed, message),
            (_, > 0, _) => new WarmResult(WarmOutcome.Failed, passed, failed, failure),
            (_, _, > 0) => new WarmResult(WarmOutcome.Passed, passed),
            _ => new WarmResult(WarmOutcome.Unknown, Detail: "No tests ran.")
        };

        public void RecordResult(TestResult result)
        {
            lock (gate)
            {
                if (result.Outcome == TestOutcome.Passed)
                    passed++;
                else if (result.Outcome == TestOutcome.Failed)
                {
                    failed++;
                    failure ??= $"{result.TestCase.FullyQualifiedName}: {result.ErrorMessage}";
                }
                else if (result.Outcome != TestOutcome.Skipped)
                    error ??= $"{result.TestCase.FullyQualifiedName} ended as {result.Outcome}.";
            }
        }

        public void SendMessage(TestMessageLevel level, string message)
        {
            // The xUnit adapter logs one of these for each failed test in addition to its result.
            if (level != TestMessageLevel.Error ||
                message.StartsWith("[xUnit.net ", StringComparison.Ordinal) && message.TrimEnd().EndsWith(" [FAIL]", StringComparison.Ordinal))
                return;
            lock (gate)
                error ??= message;
        }

        public void RecordStart(TestCase testCase) { }
        public void RecordEnd(TestCase testCase, TestOutcome outcome) { }
        public void RecordAttachments(IList<AttachmentSet> attachmentSets) { }
        public int LaunchProcessWithDebuggerAttached(
            string filePath, string? workingDirectory, string? arguments, IDictionary<string, string?>? environmentVariables) =>
            throw new NotSupportedException();
    }
}

/// <summary>Calls the NUnit framework directly, because its adapter insists on a load context of its own.</summary>
internal sealed class NUnitRunner(Assembly framework) : ITestRunner
{
    public WarmResult Run(MutantContext context, string testAssembly)
    {
        var builder = Activator.CreateInstance(Get("Api.DefaultTestAssemblyBuilder"));
        var runner = Activator.CreateInstance(Get("Api.NUnitTestAssemblyRunner"), builder)!;
        var listener = Get("Internal.TestListener").GetProperty("NULL")!.GetValue(null);
        var filter = Get("Internal.TestFilter").GetField("Empty")!.GetValue(null);

        object result;
        using (context.EnterContextualReflection())
        {
            var assembly = context.LoadFromAssemblyPath(testAssembly);
            runner.GetType().GetMethod("Load", [typeof(Assembly), typeof(IDictionary<string, object>)])!
                .Invoke(runner, [assembly, new Dictionary<string, object>()]);
            result = runner.GetType().GetMethod("Run")!.Invoke(runner, [listener, filter])!;
        }

        var type = Get("Interfaces.ITestResult");
        int Count(string name) => (int)type.GetProperty(name)!.GetValue(result)!;
        var state = type.GetProperty("ResultState")!.GetValue(result)!;
        var status = state.GetType().GetProperty("Status")!.GetValue(state)!.ToString();
        var passed = Count("PassCount") + Count("WarningCount");
        var failed = Count("FailCount");
        var message = type.GetProperty("Message")!.GetValue(result) as string;
        return (status, failed, passed) switch
        {
            ("Failed", > 0, _) => new WarmResult(WarmOutcome.Failed, passed, failed, message),
            (not "Failed", 0, > 0) => new WarmResult(WarmOutcome.Passed, passed),
            _ => new WarmResult(WarmOutcome.Unknown, passed, failed, message ?? $"NUnit ended as {status}.")
        };
    }

    public void Forget()
    {
        // Both are caches keyed by the project's types and methods.
        foreach (var name in new[] { "TestMetadataCache", "MethodInfoCache" })
        {
            var fields = framework.GetType($"NUnit.Framework.Internal.Builders.{name}")?
                .GetFields(BindingFlags.Static | BindingFlags.NonPublic) ?? [];
            foreach (var field in fields)
                (field.GetValue(null) as System.Collections.IDictionary)?.Clear();
        }
    }

    private Type Get(string name) => framework.GetType($"NUnit.Framework.{name}", throwOnError: true)!;
}
