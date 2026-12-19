using System.ComponentModel;
using System.Diagnostics;

namespace Rmut.Cli;

internal sealed record ProcessResult(int ExitCode, string Output, string Error, bool TimedOut = false)
{
    public string Diagnostics => string.Join(Environment.NewLine,
        new[] { Output.Trim(), Error.Trim() }.Where(value => value.Length != 0));
}

internal static class DotnetProcess
{
    private static readonly bool TracePhases = Environment.GetEnvironmentVariable("RMUT_TRACE_PHASES") == "1";

    public static Task<ProcessResult> RunAsync(
        string directory, TimeSpan timeout, CancellationToken cancellation, params string[] arguments) =>
        RunAsync(directory, timeout, cancellation, null, arguments);

    public static async Task<ProcessResult> RunAsync(
        string directory, TimeSpan timeout, CancellationToken cancellation,
        IReadOnlyDictionary<string, string>? environment, string[] arguments)
    {
        cancellation.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        if (environment is not null)
        {
            foreach (var (name, value) in environment)
                start.Environment[name] = value;
        }

        var started = TracePhases ? Stopwatch.GetTimestamp() : 0;
        using var process = Process.Start(start) ?? throw new IOException("Could not start dotnet.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var error = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), output, error);
            return new ProcessResult(process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
            }
            catch (Win32Exception) when (process.HasExited)
            {
            }

            await process.WaitForExitAsync();
            cancellation.ThrowIfCancellationRequested();
            return new ProcessResult(-1, "", "", TimedOut: true);
        }
        finally
        {
            if (TracePhases)
            {
                var phase = arguments is ["exec", var assembly, ..]
                    ? Path.GetFileNameWithoutExtension(assembly)
                    : arguments[0];
                if (phase == "vstest.console" && arguments.Contains("--artifactsProcessingMode-collect"))
                    phase = "original-vstest";
                var finished = Stopwatch.GetTimestamp();
                var milliseconds = Stopwatch.GetElapsedTime(started, finished).TotalMilliseconds;
                Console.Error.WriteLine(FormattableString.Invariant(
                    $"Rmut phase {phase} start={started} end={finished} elapsed_ms={milliseconds:F3}"));
            }
        }
    }
}
