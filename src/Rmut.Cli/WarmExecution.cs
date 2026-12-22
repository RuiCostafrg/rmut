using System.ComponentModel;
using Rmut.TestHost;

namespace Rmut.Cli;

/// <summary>
/// Runs switched mutants in one warm test process. Every result it cannot vouch for is null,
/// and the caller then starts a fresh process.
/// </summary>
internal sealed class WarmExecution : IAsyncDisposable
{
    private readonly WarmTestHost host;
    private readonly string selector;
    private readonly Action<string>? log;
    private bool usable;

    private WarmExecution(Workspace template, string testAssembly, string selector, TimeSpan timeout, Action<string>? log)
    {
        this.selector = selector;
        this.log = log;
        host = new WarmTestHost(cancellation =>
        {
            var copy = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
            return new WarmWorkspace(copy.Root, copy.Map(testAssembly), copy);
        }, timeout);
    }

    /// <summary>
    /// Runs the switched build with every switch off. The build is accepted only when the warm process passes
    /// exactly as many tests as the original code did under dotnet test.
    /// </summary>
    public static async Task<WarmExecution?> TryStartAsync(Workspace template, string testAssembly, string selector,
        int expectedTests, TimeSpan timeout, Action<string>? log, CancellationToken cancellation)
    {
        var execution = new WarmExecution(template, testAssembly, selector, timeout, log);
        try
        {
            var control = await execution.host.RunAsync(new Dictionary<string, string>(), cancellation: cancellation);
            execution.usable = control.Outcome == WarmOutcome.Passed && control.Passed == expectedTests;
            if (!execution.usable)
                log?.Invoke($"Warm execution unavailable. The control ended as {control.Outcome} with {control.Passed} of " +
                    $"{expectedTests} tests passed. {control.Detail}".TrimEnd());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            log?.Invoke($"Warm execution unavailable. {ex.Message}");
        }
        finally
        {
            if (!execution.usable)
                await execution.DisposeAsync();
        }

        return execution.usable ? execution : null;
    }

    public async Task<RunResult?> EvaluateAsync(string id, CancellationToken cancellation)
    {
        var result = await host.RunAsync(new Dictionary<string, string> { [selector] = id },
            new WarmRun(StopAtFirstFailure: true), cancellation);
        if (result.Retired is { } reason)
            log?.Invoke($"Warm process retired after {id}. {reason}");
        switch (result.Outcome)
        {
            case WarmOutcome.Passed:
                log?.Invoke($"Warm execution {id}");
                return new RunResult(Outcome.Passed);
            case WarmOutcome.Failed:
                log?.Invoke($"Warm execution {id}");
                return new RunResult(Outcome.TestFailed, result.Detail);
            default:
                log?.Invoke($"Warm execution refused {id}. {result.Outcome}: {result.Detail}".TrimEnd());
                return null;
        }
    }

    /// <summary>MSBuild reads these variables as test settings. They apply to a project run but not to an assembly run.</summary>
    public static bool HasAmbientTestSettings() => Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(name =>
        name.StartsWith("VSTest", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("VSTEST_", StringComparison.Ordinal) ||
        name.Equals("RunSettingsFilePath", StringComparison.OrdinalIgnoreCase));

    public ValueTask DisposeAsync() => host.DisposeAsync();
}
