using System.ComponentModel;
using System.Diagnostics;
using Rmut.TestHost;

namespace Rmut.Cli;

/// <summary>What makes the tests run one mutant, or the original code.</summary>
/// <param name="Environment">Environment variables of the run.</param>
/// <param name="Files">Paths relative to the workspace, with the files that belong there.</param>
internal sealed record WarmMutant(Dictionary<string, string> Environment, Dictionary<string, string> Files);

/// <summary>
/// Gives the mutant with this ID, or the original code for null. Returns null when the mutant cannot be made again.
/// </summary>
internal delegate Task<WarmMutant?> SelectMutant(string? id, CancellationToken cancellation);

/// <summary>The original code no longer passes its tests in the warm process, so nothing that it reported can be trusted.</summary>
internal sealed class WarmControlFailedException : Exception;

/// <summary>
/// Runs mutants in one warm test process. Every result it cannot vouch for is null,
/// and the caller then starts a fresh process. The tests that killed the last mutants run first, together with the other
/// tests of their classes, because neighboring mutants often fail the same tests. For the first mutant, a test
/// class named after the mutated file takes their place. That order only saves time: when none of them fails, the full
/// suite decides.
/// </summary>
internal sealed class WarmExecution : IAsyncDisposable
{
    private readonly WarmTestHost host;
    private readonly SelectMutant select;
    private readonly Action<string>? log;
    // More tests would cost a surviving mutant more time.
    private const int MaximumKillers = 10;
    private const int MaximumFirst = 50;
    // A process that ends has all its kills repeated, unless a control covered them before. A control costs a full suite.
    public const int DefaultKillsPerControl = 50;
    // Compiling takes about 75% of the processor time of the first run for SmartEnum, 55% for FluentValidation and 15% for
    // Noda Time. Quick compiling makes the first a quarter faster, changes nothing for the second and slows the third down by 40%.
    public const double DefaultCompileShare = 0.5;

    private sealed record Kill(string Id, string? Test);

    private readonly int expectedTests;
    private readonly int killsPerControl;
    private ILookup<string, string> testsByClass = Array.Empty<string>().ToLookup(ClassOf);
    // The tests to try for the first mutant, before any test has killed one.
    private string[] guess = [];
    // The most recent one comes first.
    private readonly List<string> killers = [];
    // A failure counts only when these same tests, run together, passed with every switch off in the same process. A
    // test can need state that .NET keeps, which an earlier run left in one process and which the next process lacks.
    private HashSet<string> confirmed = new(StringComparer.Ordinal);
    private readonly HashSet<string> rejected = new(StringComparer.Ordinal);
    // A kill is clear when no other mutant ran in its process before. The others need a control of that process.
    private readonly List<Kill> unconfirmed = [];
    // Their process ended before its control.
    private readonly List<Kill> lost = [];
    private int ranSinceStart;
    private bool usable;
    private bool canRunFirst = true;

    /// <summary>True when the project cannot use the warm process at all, which some projects show only after a while.</summary>
    public bool Unsupported => host.Unsupported is not null;

    private WarmExecution(Workspace template, string testAssembly, SelectMutant select, int expectedTests, TimeSpan timeout, Action<string>? log,
        int killsPerControl, int? minimumThreads)
    {
        this.killsPerControl = killsPerControl;
        this.expectedTests = expectedTests;
        this.select = select;
        this.log = log;
        host = new WarmTestHost(cancellation =>
        {
            var copy = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
            return new WarmWorkspace(copy.Root, copy.Map(testAssembly), copy);
        }, timeout, minimumThreads);
    }

    /// <summary>Selects mutants that are all in the same build, each with its own value of one environment variable.</summary>
    public static SelectMutant BySwitch(string selector) => (id, _) =>
        Task.FromResult<WarmMutant?>(new WarmMutant(id is null ? [] : new() { [selector] = id }, []));

    /// <summary>
    /// Runs the original code, or the switched build with every switch off. The build is accepted only when the warm process passes
    /// exactly as many tests as the original code did under dotnet test.
    /// </summary>
    /// <param name="mutantCount">About how many mutants follow. A few do not earn back the time to look for a faster process.</param>
    /// <param name="compileShare">The share of the processor time that compiling must take before it is made quicker.</param>
    public static async Task<WarmExecution?> TryStartAsync(Workspace template, string testAssembly, SelectMutant select,
        int expectedTests, TimeSpan timeout, Action<string>? log, CancellationToken cancellation, string? mutatedFile = null,
        int killsPerControl = DefaultKillsPerControl, int? minimumThreads = null, int mutantCount = 0, double compileShare = DefaultCompileShare)
    {
        var execution = new WarmExecution(template, testAssembly, select, expectedTests, timeout, log, killsPerControl, minimumThreads);
        try
        {
            var started = Stopwatch.GetTimestamp();
            var control = await execution.SelectAndRunAsync(null, new WarmRun(), cancellation);
            var elapsed = Stopwatch.GetElapsedTime(started);
            execution.usable = execution.Passes(control);
            execution.testsByClass = control.Tests.ToLookup(ClassOf, StringComparer.Ordinal);
            if (execution.usable)
            {
                execution.ChooseGuess(Path.GetFileNameWithoutExtension(mutatedFile));
                if (!WarmTestHost.CompilerIsConfigured && IsWorthCompilingQuickly(control, elapsed, mutantCount, compileShare))
                    await execution.TryCompileQuicklyAsync(control, cancellation);
            }
            if (!execution.usable)
                log?.Invoke($"Warm execution unavailable. The control ended as {control.Outcome} with {control.Passed} of " +
                    $"{expectedTests} tests passed. {control.Detail}".TrimEnd());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            execution.usable = false;
            log?.Invoke($"Warm execution unavailable. {ex.Message}");
        }
        finally
        {
            if (!execution.usable)
                await execution.DisposeAsync();
        }

        return execution.usable ? execution : null;
    }

    private bool Passes(WarmResult control) => control.Outcome == WarmOutcome.Passed && control.Passed == expectedTests;

    /// <summary>
    /// Whether quick compiling should save more time than another control costs. One mutant saves about a sixth of the time
    /// that the first run spends compiling, so this leaves a margin.
    /// </summary>
    internal static bool IsWorthCompilingQuickly(WarmResult control, TimeSpan elapsed, int mutantCount, double compileShare) =>
        control.CompileTime > compileShare * control.ProcessorTime && control.CompileTime * mutantCount > 10 * elapsed.TotalMilliseconds;

    /// <summary>Replaces the process with one that compiles quickly, if the original code passes its tests there too.</summary>
    private async Task TryCompileQuicklyAsync(WarmResult first, CancellationToken cancellation)
    {
        await host.RestartAsync(compilesQuickly: true);
        var control = await SelectAndRunAsync(null, new WarmRun(), cancellation);
        var share = FormattableString.Invariant($"Compiling took {100 * first.CompileTime / first.ProcessorTime:F0}% of the processor time.");
        if (Passes(control))
        {
            log?.Invoke($"Warm process compiles quickly. {share}");
            return;
        }
        await host.RestartAsync(compilesQuickly: false);
        log?.Invoke($"Warm process compiles normally. {share} The control with quick compiling ended as {control.Outcome} with " +
            $"{control.Passed} of {expectedTests} tests passed. {control.Detail}".TrimEnd());
    }

    private void ChooseGuess(string? file)
    {
        string[] names = [$"{file}Tests", $"{file}Test", $"{file}Specs", $"{file}Spec"];
        var classes = testsByClass.Where(tests => names.Contains(tests.Key[(tests.Key.LastIndexOfAny(['.', '+']) + 1)..])).ToArray();
        var tests = classes.SelectMany(tests => tests).ToArray();
        if (file is null || tests.Length is 0 or > MaximumFirst)
            return;
        guess = tests;
        log?.Invoke($"Warm first guess: {string.Join(", ", classes.Select(tests => tests.Key))}, named after {file}.");
    }

    public async Task<RunResult?> EvaluateAsync(string id, CancellationToken cancellation)
    {
        var (result, unclear) = await RunFirstAndRestAsync(id, cancellation);
        switch (result.Outcome)
        {
            case WarmOutcome.Passed:
                log?.Invoke($"Warm execution {id}");
                return new RunResult(Outcome.Passed);
            case WarmOutcome.Failed:
                log?.Invoke($"Warm execution {id}");
                RecordKill(id, result, unclear);
                TryFirst(result.FailedTest);
                if (unconfirmed.Count >= killsPerControl && !await ControlAsync("Warm control", cancellation))
                    throw new WarmControlFailedException();
                return new RunResult(Outcome.TestFailed, result.Detail);
            default:
                log?.Invoke($"Warm execution refused {id}. {result.Outcome}: {result.Detail}".TrimEnd());
                return null;
        }
    }

    /// <summary>Runs the full suite, unless one of the first tests already fails.</summary>
    private async Task<(WarmResult Result, bool Unclear)> RunFirstAndRestAsync(string id, CancellationToken cancellation)
    {
        if (await FirstTestsAsync(cancellation) is { } first)
        {
            var (result, unclear) = await RunAsync(id, new WarmRun([.. first], StopAtFirstFailure: true), cancellation);
            guess = [];
            var killed = result.Outcome == WarmOutcome.Failed && result.FailedTest is { } failed && first.Contains(failed);
            if (killed)
                log?.Invoke($"Warm first tests killed {id}.");
            if (killed || result.Outcome is WarmOutcome.TimedOut or WarmOutcome.Crashed)
                return (result, unclear);
        }
        return await RunAsync(id, new WarmRun(StopAtFirstFailure: true), cancellation);
    }

    /// <summary>Puts a test that killed a mutant at the start of the tests to run first.</summary>
    private void TryFirst(string? killer)
    {
        if (killer is null || rejected.Contains(killer))
            return;
        killers.Remove(killer);
        killers.Insert(0, killer);
    }

    private async Task<WarmResult> SelectAndRunAsync(string? id, WarmRun run, CancellationToken cancellation) =>
        await select(id, cancellation) is { } mutant
            ? await host.RunAsync(mutant.Environment, run, cancellation, mutant.Files)
            : new WarmResult(WarmOutcome.Unknown, Detail: "The mutant could not be built again.");

    private async Task<(WarmResult Result, bool Unclear)> RunAsync(string id, WarmRun run, CancellationToken cancellation)
    {
        var unclear = ranSinceStart > 0;
        var result = await SelectAndRunAsync(id, run, cancellation);
        ranSinceStart++;
        if (result.Retired is { } reason)
        {
            log?.Invoke($"Warm process retired after {id}. {reason}");
            ProcessEnded();
        }
        return (result, unclear);
    }

    private void RecordKill(string id, WarmResult result, bool unclear)
    {
        if (!unclear)
            return;
        // A mutant that ended its process goes first, because it may end the next one too. In a new process its kill is clear.
        if (result.Retired is null)
            unconfirmed.Add(new Kill(id, result.FailedTest));
        else
            lost.Insert(0, new Kill(id, result.FailedTest));
    }

    private void ProcessEnded()
    {
        ranSinceStart = 0;
        confirmed = new(StringComparer.Ordinal);
        lost.AddRange(unconfirmed);
        unconfirmed.Clear();
    }

    /// <summary>The tests to run first, or null. They must have passed together in the same kind of process.</summary>
    private async Task<IReadOnlyCollection<string>?> FirstTestsAsync(CancellationToken cancellation)
    {
        if (!canRunFirst)
            return null;
        var recent = killers.Take(MaximumKillers).ToArray();
        var first = (recent.Length == 0 ? guess : recent).ToHashSet(StringComparer.Ordinal);
        foreach (var owner in recent.Select(ClassOf).Distinct(StringComparer.Ordinal))
        {
            var neighbors = testsByClass[owner].Except(rejected).Except(first).ToArray();
            if (first.Count + neighbors.Length <= MaximumFirst)
                first.UnionWith(neighbors);
        }
        if (first.Count == 0 || confirmed.SetEquals(first))
            return first.Count == 0 ? null : confirmed;

        var control = await SelectAndRunAsync(null, new WarmRun([.. first]), cancellation);
        if (control.Retired is null && control.Outcome == WarmOutcome.Passed)
            return confirmed = first;
        if (control.Retired is not null)
            ProcessEnded();
        if (control.Outcome is WarmOutcome.Passed or WarmOutcome.TimedOut)
        {
            // Every process would end after its control, so none could run a mutant that the control covers.
            // Another control that hangs would cost the full time limit again.
            canRunFirst = false;
            log?.Invoke($"Warm first tests are off. Their control ended the process. {control.Retired}");
            return null;
        }

        guess = [];
        // The test that joined last is the one that the others passed without.
        var name = control.FailedTest is { } failed && first.Contains(failed) ? failed : recent.FirstOrDefault();
        if (name is null)
        {
            log?.Invoke($"Warm first guess dropped. The control with these tests ended as {control.Outcome}.");
            return null;
        }
        rejected.Add(name);
        killers.Remove(name);
        log?.Invoke($"Warm first tests leave out {name}. The control with these tests ended as {control.Outcome}.");
        return null;
    }

    // The names of parameterized tests can end with their arguments.
    private static string ClassOf(string test)
    {
        var method = test.Split('(')[0];
        return method[..Math.Max(0, method.LastIndexOf('.'))];
    }

    /// <summary>
    /// Runs the tests once more with every switch off in the process that ran the last mutants. State that .NET itself
    /// keeps can pass from one mutant to the next, and this shows it when it breaks a test. A process that ended earlier
    /// can no longer run a control, so its kills are repeated first, in the process that this control covers. A control
    /// during the run already covered the kills before it.
    /// </summary>
    public async Task<bool> ConfirmAsync(CancellationToken cancellation)
    {
        // Every mutant that ends its process costs the others another repetition, so do not go on forever.
        var repetitions = 2 * lost.Count;
        while (lost.Count > 0)
        {
            var (id, test) = lost[0];
            lost.RemoveAt(0);
            // A change of the first tests costs a control of them, so change them only for a test that is not among them.
            if (test is not null && !confirmed.Contains(test))
                TryFirst(test);
            var (result, unclear) = await RunFirstAndRestAsync(id, cancellation);
            if (result.Outcome != WarmOutcome.Failed || repetitions-- == 0)
            {
                log?.Invoke($"Warm final control failed. Repeating {id} ended as {result.Outcome}.");
                return false;
            }
            RecordKill(id, result, unclear);
            log?.Invoke($"Warm kill repeated {id}.");
            if (unconfirmed.Count >= killsPerControl && lost.Count > 0)
            {
                if (!await ControlAsync("Warm final control", cancellation))
                    return false;
                repetitions = 2 * lost.Count;
            }
        }

        return await ControlAsync("Warm final control", cancellation);
    }

    /// <summary>Runs all tests on the original code, in the process that ran the last mutants.</summary>
    private async Task<bool> ControlAsync(string name, CancellationToken cancellation)
    {
        // A new process has no state from a mutant.
        if (ranSinceStart == 0)
            return true;
        var started = Stopwatch.GetTimestamp();
        var control = await SelectAndRunAsync(null, new WarmRun(), cancellation);
        var passed = Passes(control);
        log?.Invoke(FormattableString.Invariant(
            $"{name}: {Stopwatch.GetElapsedTime(started).TotalSeconds:F6} s"));
        if (!passed)
        {
            log?.Invoke($"{name} failed. It ended as {control.Outcome} with {control.Passed} of {expectedTests} " +
                $"tests passed. {control.Detail}".TrimEnd());
            return false;
        }

        // These kills stay valid whatever happens to the process from now on.
        unconfirmed.Clear();
        if (control.Retired is not null)
            ProcessEnded();
        return true;
    }

    public ValueTask DisposeAsync() => host.DisposeAsync();
}
