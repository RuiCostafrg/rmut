using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Rmut.TestHost;

internal static class Profile
{
    private static readonly System.Text.StringBuilder Line = new();
    private static long last;
    private static TimeSpan jit;
    private static readonly object Gate = new();
    public static bool FirstTest;
    public static void Start(string name)
    {
        lock (Gate)
        {
            Line.Clear().Append(name);
            last = System.Diagnostics.Stopwatch.GetTimestamp();
            jit = System.Runtime.JitInfo.GetCompilationTime();
            FirstTest = true;
        }
    }
    public static void Mark(string name)
    {
        lock (Gate)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var compiled = System.Runtime.JitInfo.GetCompilationTime();
            Line.Append(FormattableString.Invariant($" {name}={System.Diagnostics.Stopwatch.GetElapsedTime(last, now).TotalMilliseconds:F0}/{(compiled - jit).TotalMilliseconds:F0}"));
            last = now;
            jit = compiled;
        }
    }
    public static void End()
    {
        lock (Gate)
            File.AppendAllText("/tmp/rmut-host-profile.log", Line.Append('\n').ToString());
    }
}

/// <summary>Runs one mutant after another inside the warm process.</summary>
internal sealed class HostLoop
{
    private readonly string testAssembly;
    private readonly FrameworkContext framework;
    private readonly ITestRunner runner;
    private readonly ProcessState state;
    private readonly ConcurrentDictionary<string, string?> scanned = [];

    private HostLoop(string testAssembly, FrameworkContext framework, ITestRunner runner, ProcessState state)
    {
        this.testAssembly = testAssembly;
        this.framework = framework;
        this.runner = runner;
        this.state = state;
    }

    public static async Task ServeAsync(string testAssembly, string root, TextReader requests, TextWriter replies)
    {
        // Tests see the directory and base path that testhost would give them.
        var directory = Path.GetDirectoryName(testAssembly)!;
        AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", directory + Path.DirectorySeparatorChar);
        Environment.CurrentDirectory = directory;
        Console.SetIn(TextReader.Null);
        Console.SetOut(TextWriter.Null);
        Console.SetError(TextWriter.Null);

        Profile.Start($"create sinceStart={(DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMilliseconds:F0}");
        var (loop, unsupported) = Create(testAssembly, root);
        Profile.Mark("create");
        Profile.End();
        await Protocol.WriteAsync(replies, new HostReady(unsupported));
        while (loop is not null && await Protocol.ReadAsync<HostRequest>(requests) is { } request)
        {
            Profile.Start(request.Environment.Count == 0 ? "control" : "mutant");
            var result = loop.Run(request.Environment, request.Run);
            Profile.Mark($"tests={result.Passed}+{result.Failed} {result.Outcome} unload");
            Profile.End();
            await Protocol.WriteAsync(replies, result);
            if (result.Retired is not null)
                return;
        }
    }

    private static (HostLoop?, string?) Create(string testAssembly, string root)
    {
        try
        {
            var framework = new FrameworkContext(testAssembly);
            var (runner, unsupported) = TestRunners.Find(testAssembly, framework);
            return runner is null
                ? (null, unsupported)
                : (new HostLoop(testAssembly, framework, runner, new ProcessState(root)), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or
            ReflectionTypeLoadException or TypeLoadException)
        {
            return (null, ex.Message);
        }
    }

    private WarmResult Run(Dictionary<string, string> environment, WarmRun run)
    {
        foreach (var (name, value) in environment)
            Environment.SetEnvironmentVariable(name, value);

        var (result, context, isolated, unsafeCode) = RunOnce(run);
        Profile.Mark("finish");
        if (unsafeCode is not null)
            return new WarmResult(WarmOutcome.Unknown, result.Passed, result.Failed, unsafeCode, unsafeCode, Unsupported: true);
        var stray = framework.FindStray() ?? state.FindStray() ?? (isolated ? null : Path.GetFileNameWithoutExtension(testAssembly));
        if (stray is not null)
        {
            var reason = $"{stray} was loaded outside the mutant's context. {result.Detail}".TrimEnd();
            return new WarmResult(WarmOutcome.Unknown, result.Passed, result.Failed, reason, reason);
        }

        // Restore first: a console writer or trace listener of the mutant would keep its context alive.
        var changed = state.Restore();
        runner.Forget();
        Profile.Mark("restore");

        // Anything that still refers to the mutant's code keeps its context alive: a thread, a timer,
        // an event handler, or a cache. A live context therefore means state could leak.
        var retired = changed ?? (Unloaded(context) ? null : "The mutant's code is still in use.");
        return result with { Retired = retired };
    }

    // A separate frame, so that no local variable keeps the context alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private (WarmResult, WeakReference, bool, string?) RunOnce(WarmRun run)
    {
        var context = new MutantContext(testAssembly, framework, Scan);
        var result = new WarmResult(WarmOutcome.Unknown);
        // A new thread gives each run clean thread statics, async locals and thread culture.
        var thread = new Thread(() => result = RunGuarded(context, run), 0) { IsBackground = true };
        thread.Start();
        thread.Join();
        // A framework that kept the previous mutant's assembly would never load it into this context.
        var isolated = context.Assemblies.Any(assembly => assembly.GetName().Name == Path.GetFileNameWithoutExtension(testAssembly));
        context.Unload();
        return (result, new WeakReference(context), isolated, context.Unsafe);
    }

    private string? Scan(string path) => scanned.GetOrAdd(path, ProjectScan.FindUnsafe);

    private WarmResult RunGuarded(MutantContext context, WarmRun run)
    {
        try
        {
            var result = runner.Run(context, testAssembly, run);
            // A selected test that did not run could have been the one to fail.
            return result.Outcome == WarmOutcome.Passed && run.Tests?.Except(result.Tests).FirstOrDefault() is { } missing
                ? result with { Outcome = WarmOutcome.Unknown, Detail = $"{missing} did not run." }
                : result;
        }
        catch (Exception ex)
        {
            return new WarmResult(WarmOutcome.Unknown, Detail: ex.ToString());
        }
    }

    private static bool Unloaded(WeakReference context)
    {
        for (var attempt = 0; context.IsAlive; attempt++)
        {
            if (attempt == 12)
                return false;
            if (attempt == 2)
                FrameworkCaches.ClearPlatform();
            if (attempt > 4)
                Thread.Sleep(10);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        return true;
    }
}
