using System.Reflection;
using System.Text.Json;

namespace Rmut.TestHost;

/// <summary>
/// Runs selected xUnit v2 tests by looking for them only in their own classes. The adapter lists every test of the
/// project for each run, which takes far longer than the few tests themselves. The tests are found and run by the same
/// framework as before, so the data of a theory still comes from the mutant's own code.
/// </summary>
internal sealed class XunitSelection
{
    private readonly Assembly execution;
    private readonly Assembly abstractions;
    private readonly Dictionary<string, object> options;

    private XunitSelection(Assembly execution, Assembly abstractions, Dictionary<string, object> options)
    {
        this.execution = execution;
        this.abstractions = abstractions;
        this.options = options;
        // .NET keeps the classes behind these proxies. Created during a run, they would belong to the mutant's context.
        foreach (var type in new[] { "IMessageSink", "ISourceInformationProvider", "ITestFrameworkDiscoveryOptions", "ITestFrameworkExecutionOptions" })
            Proxy(type, _ => null);
    }

    /// <summary>Returns null when the project needs the adapter.</summary>
    public static XunitSelection? TryCreate(string testAssembly, FrameworkContext framework)
    {
        try
        {
            // A test framework of the project's own decides for itself how it finds the tests of a class.
            return !ProjectScan.UsesType(testAssembly, "Xunit", "TestFrameworkAttribute") && ReadOptions(testAssembly) is { } options
                ? new XunitSelection(framework.LoadFromAssemblyName(new AssemblyName("xunit.execution.dotnet")),
                    framework.LoadFromAssemblyName(new AssemblyName("xunit.abstractions")), options)
                : null;
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the settings that decide how tests run. Returns null for a setting with an unknown meaning, because the
    /// selected tests must run as the adapter would run them.
    /// </summary>
    internal static Dictionary<string, object>? ReadOptions(string testAssembly)
    {
        var options = new Dictionary<string, object>();
        var directory = Path.GetDirectoryName(testAssembly)!;
        var file = new[] { $"{Path.GetFileNameWithoutExtension(testAssembly)}.xunit.runner.json", "xunit.runner.json" }
            .Select(name => Path.Combine(directory, name)).FirstOrDefault(File.Exists);
        if (file is null)
            return options;

        using var document = JsonDocument.Parse(File.ReadAllText(file),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var setting in document.RootElement.EnumerateObject())
        {
            switch (setting.Name, setting.Value.ValueKind)
            {
                // These change only messages, names for display, or how a runner loads the assembly.
                case ("$schema" or "appDomain" or "diagnosticMessages" or "internalDiagnosticMessages" or "longRunningTestSeconds" or
                    "methodDisplay" or "methodDisplayOptions" or "parallelizeAssembly" or "shadowCopy", _):
                    break;
                case ("parallelizeTestCollections", JsonValueKind.True or JsonValueKind.False):
                    options["xunit.execution.DisableParallelization"] = !setting.Value.GetBoolean();
                    break;
                case ("maxParallelThreads", JsonValueKind.Number) when setting.Value.TryGetInt32(out var threads):
                    options["xunit.execution.MaxParallelThreads"] = threads;
                    break;
                case ("preEnumerateTheories", JsonValueKind.True or JsonValueKind.False):
                    options["xunit.discovery.PreEnumerateTheories"] = setting.Value.GetBoolean();
                    break;
                default:
                    return null;
            }
        }
        return options;
    }

    public WarmResult Run(MutantContext context, string testAssembly, WarmRun run)
    {
        var selected = run.Tests!.ToHashSet(StringComparer.Ordinal);
        using var contextual = context.EnterContextualReflection();
        var assembly = context.LoadFromAssemblyPath(testAssembly);
        var info = Call(execution.GetType("Xunit.Sdk.Reflector", true)!, null, "Wrap", [typeof(Assembly)], assembly)!;
        var quiet = Proxy("IMessageSink", _ => true);
        using var framework = (IDisposable)Activator.CreateInstance(
            execution.GetType("Xunit.Sdk.TestFrameworkProxy", true)!, info, Proxy("ISourceInformationProvider", _ => null), quiet)!;
        var frameworkType = Get("ITestFramework");

        using var discoverer = (IDisposable)Call(frameworkType, framework, "GetDiscoverer", null, info)!;
        var found = new List<(object Case, string Name)>();
        var discoveryOptions = Options("ITestFrameworkDiscoveryOptions");
        foreach (var type in selected.Select(ClassOf).Distinct(StringComparer.Ordinal))
        {
            Await("IDiscoveryCompleteMessage", sink => Call(Get("ITestFrameworkDiscoverer"), discoverer, "Find",
                [typeof(string), typeof(bool), Get("IMessageSink"), Get("ITestFrameworkDiscoveryOptions")],
                type, false, sink, discoveryOptions), message =>
                {
                    if (!Is(message, "ITestCaseDiscoveryMessage"))
                        return true;
                    var testCase = Read("ITestCaseMessage", message, "TestCase");
                    if (NameOf(testCase, selected) is { } name)
                    {
                        lock (found)
                            found.Add((testCase, name));
                    }
                    return true;
                });
        }

        var recorder = new Recorder(run.StopAtFirstFailure);
        if (found.Count > 0)
        {
            var cases = Array.CreateInstance(Get("ITestCase"), found.Count);
            for (var index = 0; index < found.Count; index++)
                cases.SetValue(found[index].Case, index);
            using var executor = (IDisposable)Call(frameworkType, framework, "GetExecutor", null, assembly.GetName())!;
            var executionOptions = Options("ITestFrameworkExecutionOptions");
            Await("ITestAssemblyFinished", sink => Call(Get("ITestFrameworkExecutor"), executor, "RunTests", null,
                cases, sink, executionOptions), message => Record(message, selected, recorder));
        }
        return recorder.Result();
    }

    private bool Record(object message, HashSet<string> selected, Recorder recorder)
    {
        var passed = Is(message, "ITestPassed");
        if (passed || Is(message, "ITestFailed"))
        {
            var name = NameOf(Read("ITestCaseMessage", message, "TestCase"), selected);
            return recorder.Add(name, passed ? null : Describe(message));
        }
        // For example a fixture that fails while it is disposed of. The adapter reports an error of its own for these.
        if (Is(message, "IFailureInformation"))
            recorder.Error(Describe(message));
        return recorder.Continue;
    }

    /// <summary>The name that the adapter gives a test. It adds the identity when several tests share a method.</summary>
    private string? NameOf(object testCase, HashSet<string> selected)
    {
        var method = Read("ITestCase", testCase, "TestMethod");
        var type = Read("ITestClass", Read("ITestMethod", method, "TestClass"), "Class");
        var name = $"{Read("ITypeInfo", type, "Name")}.{Read("IMethodInfo", Read("ITestMethod", method, "Method"), "Name")}";
        var unique = $"{name} ({Read("ITestCase", testCase, "UniqueID")})";
        return selected.Contains(name) ? name : selected.Contains(unique) ? unique : null;
    }

    private static string ClassOf(string test)
    {
        var method = test.Split('(')[0];
        return method[..Math.Max(0, method.LastIndexOf('.'))];
    }

    private string Describe(object failure) =>
        string.Join(" ", (IEnumerable<string>)Read("IFailureInformation", failure, "Messages"));

    /// <summary>Starts work that reports through a message sink, and waits for its last message.</summary>
    private void Await(string last, Action<object> start, Func<object, bool> receive)
    {
        using var finished = new ManualResetEventSlim();
        start(Proxy("IMessageSink", arguments =>
        {
            var proceed = receive(arguments[0]!);
            if (Is(arguments[0]!, last))
                finished.Set();
            return proceed;
        }));
        finished.Wait();
    }

    private object Options(string type) => Proxy(type, arguments =>
        arguments is [string name] ? options.GetValueOrDefault(name) : null);

    private object Proxy(string type, Func<object?[], object?> call)
    {
        var proxy = DispatchProxy.Create(Get(type), typeof(Handler));
        ((Handler)proxy).Call = call;
        return proxy;
    }

    private Type Get(string name) => abstractions.GetType($"Xunit.Abstractions.{name}", throwOnError: true)!;

    private bool Is(object message, string type) => Get(type).IsInstanceOfType(message);

    private object Read(string type, object target, string property) => Get(type).GetProperty(property)!.GetValue(target)!;

    private static object? Call(Type type, object? target, string method, Type[]? parameters, params object?[] arguments) =>
        (parameters is null ? type.GetMethod(method) : type.GetMethod(method, parameters))!
            .Invoke(target, BindingFlags.DoNotWrapExceptions, null, arguments, null);

    /// <summary>Implements an interface of the project's own xUnit version, which this host cannot name.</summary>
    internal class Handler : DispatchProxy
    {
        public Func<object?[], object?> Call { get; set; } = _ => null;

        protected override object? Invoke(MethodInfo? method, object?[]? arguments) => Call(arguments ?? []);
    }

    private sealed class Recorder(bool stopAtFirstFailure)
    {
        private readonly HashSet<string> tests = [];
        private int passed;
        private int failed;
        private string? failure;
        private string? failedTest;
        private string? error;

        public bool Continue => !stopAtFirstFailure || failed == 0;

        public bool Add(string? name, string? message)
        {
            lock (tests)
            {
                if (!Continue)
                    return false;
                if (name is null)
                {
                    error ??= "A test ran that was not selected.";
                    return true;
                }
                tests.Add(name);
                if (message is null)
                {
                    passed++;
                    return true;
                }
                failed++;
                failedTest ??= name;
                failure ??= $"{name}: {message}";
                if (stopAtFirstFailure)
                    StoppedRun.Begin();
                return Continue;
            }
        }

        public void Error(string message)
        {
            lock (tests)
                error ??= message;
        }

        public WarmResult Result() => new(
            error is not null || passed + failed == 0 ? WarmOutcome.Unknown : failed > 0 ? WarmOutcome.Failed : WarmOutcome.Passed,
            passed, failed, error ?? failure ?? (passed == 0 ? "No tests ran." : null)) { Tests = [.. tests], FailedTest = failedTest };
    }
}
