using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;

namespace Rmut.TestHost;

/// <summary>Runs one mutant after another inside the warm process.</summary>
internal sealed class HostLoop
{
    // A test that outlives a stopped run held its mutant for up to 160 ms on slow machines. Code that never unloads costs
    // the whole limit once per process.
    private static readonly TimeSpan UnloadLimit = TimeSpan.FromMilliseconds(500);

    private readonly string testAssembly;
    private readonly FrameworkContext framework;
    private readonly ITestRunner runner;
    private readonly ProcessState state;
    private readonly PlacedFiles placed;
    private readonly ConcurrentDictionary<string, string?> scanned = [];

    private HostLoop(string testAssembly, FrameworkContext framework, ITestRunner runner, string root)
    {
        this.testAssembly = testAssembly;
        this.framework = framework;
        this.runner = runner;
        state = new ProcessState(root);
        placed = new PlacedFiles(root);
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

        var (loop, unsupported) = Create(testAssembly, root);
        ThreadPool.GetMinThreads(out var minimumThreads, out _);
        await Protocol.WriteAsync(replies, new HostReady(unsupported, minimumThreads));
        while (loop is not null && await Protocol.ReadAsync<HostRequest>(requests) is { } request)
        {
            var result = loop.Run(request.Environment, request.Run, request.Files);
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
            StoppedRun.Install();
            return runner is null
                ? (null, unsupported)
                : (new HostLoop(testAssembly, framework, runner, root), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or
            ReflectionTypeLoadException or TypeLoadException)
        {
            return (null, ex.Message);
        }
    }

    private WarmResult Run(Dictionary<string, string> environment, WarmRun run, Dictionary<string, string> files)
    {
        try
        {
            var paths = placed.Place(files);
            state.Accept(paths);
            foreach (var path in paths)
                scanned.TryRemove(path, out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            // Windows can keep a file locked. Never run the file that is still there in place of the mutant.
            var problem = $"The files could not be replaced: {ex.Message}";
            return new WarmResult(WarmOutcome.Unknown, Detail: problem, Retired: problem);
        }

        foreach (var (name, value) in environment)
            Environment.SetEnvironmentVariable(name, value);

        StoppedRun.End();
        var (compiled, used) = ReadTimes();
        var (result, context, isolated, unsafeCode, other) = RunOnce(run);
        var (compiledAfter, usedAfter) = ReadTimes();
        result = result with { CompileTime = compiledAfter - compiled, ProcessorTime = usedAfter - used };
        if (other is not null)
        {
            var problem = $"The run loaded another {other} than the one put in place.";
            return new WarmResult(WarmOutcome.Unknown, result.Passed, result.Failed, problem, problem);
        }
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
        var unknown = runner.Forget();

        // Anything that still refers to the mutant's code keeps its context alive: a thread, a timer,
        // an event handler, or a cache. A live context therefore means state could leak.
        var retired = changed ?? (Unloaded(context) ? null : "The mutant's code is still in use." +
            (unknown.Count == 0 ? "" : $" This version of the test framework has no known form of: {string.Join(", ", unknown)}."));
        // A thread of the mutant can outlive the run. xUnit, for one, can report the end of a stopped run while tests of other
        // classes still finish. They ended by now, because the code of the mutant is gone, but they may have changed the
        // process after the first check.
        if (retired is null)
            retired = state.Restore();
        return result with { Retired = retired };
    }

    // A separate frame, so that no local variable keeps the context alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private (WarmResult, WeakReference, bool, string?, string?) RunOnce(WarmRun run)
    {
        var context = new MutantContext(testAssembly, framework, Scan);
        var result = new WarmResult(WarmOutcome.Unknown);
        // A new thread gives each run clean thread statics, async locals and thread culture.
        var thread = new Thread(() => result = RunGuarded(context, run), 0) { IsBackground = true };
        thread.Start();
        thread.Join();
        // A framework that kept the previous mutant's assembly would never load it into this context.
        var isolated = context.Assemblies.Any(assembly => assembly.GetName().Name == Path.GetFileNameWithoutExtension(testAssembly));
        var other = placed.FindOther();
        context.Unload();
        return (result, new WeakReference(context), isolated, context.Unsafe, other);
    }

    private static (double Compiled, double Used) ReadTimes()
    {
        using var process = Process.GetCurrentProcess();
        return (JitInfo.GetCompilationTime().TotalMilliseconds, process.TotalProcessorTime.TotalMilliseconds);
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
        var started = Stopwatch.GetTimestamp();
        for (var attempt = 0; context.IsAlive; attempt++)
        {
            // A slow machine gets its attempts even when they take longer than the limit.
            if (attempt >= 12 && Stopwatch.GetElapsedTime(started) > UnloadLimit)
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
