using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Rmut.TestHost;

/// <summary>A private copy of the built tests that one process may use.</summary>
/// <param name="Root">The directory whose files the host watches for changes.</param>
/// <param name="TestAssembly">The built test assembly inside <paramref name="Root"/>.</param>
public sealed record WarmWorkspace(string Root, string TestAssembly, IDisposable? Owner = null);

/// <summary>
/// Runs mutants one at a time in a warm test process. Starts a new process, with a new workspace, after a crash,
/// a timeout, or any change the old process could not undo.
/// </summary>
/// <param name="minimumThreads">The threads that .NET's thread pool starts without a delay, or null for the project's own setting.</param>
public sealed class WarmTestHost(Func<CancellationToken, WarmWorkspace> createWorkspace, TimeSpan timeout, int? minimumThreads = null) : IAsyncDisposable
{
    internal const string QuickVariable = "DOTNET_JITMinOpts";
    internal const string QuickOption = "--quick";

    private HostProcess? current;

    /// <summary>
    /// Whether .NET compiles all code of the process quickly and never optimizes it. .NET fully optimizes the packages that a
    /// mutant loads, because it can unload them again, and that takes longer than most short tests run. Long calculations get
    /// slower. Only processes that start later use a new value.
    /// </summary>
    public bool CompilesQuickly { get; private set; }

    /// <summary>Whether the caller's environment already decides how .NET compiles the code of the process.</summary>
    public static bool CompilerIsConfigured =>
        new[] { QuickVariable, "COMPlus_JITMinOpts" }.Any(name => Environment.GetEnvironmentVariable(name) is not null);

    /// <summary>Ends the process and lets the next one compile its code quickly, or as .NET normally does.</summary>
    public async Task RestartAsync(bool compilesQuickly)
    {
        await StopAsync();
        CompilesQuickly = compilesQuickly;
    }

    /// <summary>The number of processes started so far.</summary>
    public int Starts { get; private set; }

    /// <summary>Why this project cannot use a warm process, once that is known.</summary>
    public string? Unsupported { get; private set; }

    /// <summary>
    /// Runs the tests with the given environment variables set, or with the given files in place, which select the mutant.
    /// </summary>
    /// <param name="files">
    /// Paths relative to the workspace, with the file that each one has to hold. They stay for the runs that follow, so
    /// a run of the original code has to name the original files.
    /// </param>
    public async Task<WarmResult> RunAsync(IReadOnlyDictionary<string, string> environment, WarmRun? run = null,
        CancellationToken cancellation = default, IReadOnlyDictionary<string, string>? files = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (Unsupported is not null)
            return new WarmResult(WarmOutcome.Unknown, Detail: Unsupported);

        WarmResult? result = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        try
        {
            if (current is null)
            {
                Starts++;
                current = HostProcess.Start(createWorkspace(cancellation), minimumThreads, CompilesQuickly);
                await current.ConnectAsync(deadline.Token);
                var ready = await current.ReceiveAsync<HostReady>(deadline.Token);
                Unsupported = ready.Unsupported ?? (minimumThreads is { } minimum && ready.MinimumThreads != minimum
                    ? $"The thread pool starts with {ready.MinimumThreads} threads instead of {minimum}." : null);
                if (Unsupported is not null)
                    return result = new WarmResult(WarmOutcome.Unknown, Detail: Unsupported, Retired: Unsupported);
            }

            await current.SendAsync(new HostRequest(new(environment), run ?? new WarmRun(), new(files ?? new Dictionary<string, string>())), deadline.Token);
            result = await current.ReceiveAsync<WarmResult>(deadline.Token);
            if (result.Unsupported)
                Unsupported = result.Detail;
            return result;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return new WarmResult(WarmOutcome.TimedOut, Retired: "The run timed out.");
        }
        catch (Exception ex) when (ex is IOException or JsonException or Win32Exception)
        {
            var detail = current is null ? ex.Message : await current.DescribeExitAsync(ex);
            return new WarmResult(WarmOutcome.Crashed, Detail: detail, Retired: "The process ended.");
        }
        finally
        {
            if (result is null or { Retired: not null })
                await StopAsync();
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private async Task StopAsync()
    {
        if (current is { } process)
        {
            current = null;
            await process.DisposeAsync();
        }
    }

    private sealed class HostProcess : IAsyncDisposable
    {
        private const int OutputLimit = 4096;

        private readonly WarmWorkspace workspace;
        private readonly RuntimeSettings settings;
        private readonly NamedPipeServerStream pipe;
        private readonly Process process;
        private readonly StringBuilder errors = new();
        private StreamReader? reader;
        private StreamWriter? writer;

        private HostProcess(WarmWorkspace workspace, int? minimumThreads, bool compilesQuickly)
        {
            this.workspace = workspace;
            var name = $"rmut-{Guid.NewGuid():N}";
            pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var start = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                WorkingDirectory = Path.GetDirectoryName(workspace.TestAssembly)!,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            settings = RuntimeSettings.Create(workspace.TestAssembly, minimumThreads);
            foreach (var argument in new[]
            {
                "exec", "--runtimeconfig", settings.Path,
                typeof(WarmTestHost).Assembly.Location, "--serve", name, workspace.Root, workspace.TestAssembly
            })
                start.ArgumentList.Add(argument);
            if (compilesQuickly)
            {
                // The runtime configuration has no setting for this.
                start.ArgumentList.Add(QuickOption);
                start.Environment[QuickVariable] = "1";
            }

            process = new Process { StartInfo = start };
            process.OutputDataReceived += static (_, _) => { };
            process.ErrorDataReceived += (_, line) =>
            {
                lock (errors)
                {
                    if (line.Data is not null && errors.Length < OutputLimit)
                        errors.AppendLine(line.Data);
                }
            };
        }

        public static HostProcess Start(WarmWorkspace workspace, int? minimumThreads, bool compilesQuickly)
        {
            HostProcess? host = null;
            var started = false;
            try
            {
                host = new HostProcess(workspace, minimumThreads, compilesQuickly);
                host.process.Start();
                host.process.StandardInput.Close();
                host.process.BeginOutputReadLine();
                host.process.BeginErrorReadLine();
                started = true;
                return host;
            }
            finally
            {
                if (!started)
                {
                    host?.pipe.Dispose();
                    host?.process.Dispose();
                    host?.settings.Dispose();
                    workspace.Owner?.Dispose();
                }
            }
        }

        public async Task ConnectAsync(CancellationToken cancellation)
        {
            // A process that ends before it connects would otherwise look like a timeout.
            using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            var connected = pipe.WaitForConnectionAsync(ended.Token);
            var exited = process.WaitForExitAsync(ended.Token);
            var first = await Task.WhenAny(connected, exited);
            await ended.CancelAsync();
            await ((Task)connected).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            cancellation.ThrowIfCancellationRequested();
            if (first == exited)
                throw new IOException("The test host did not start.");
            await connected;
            reader = new StreamReader(pipe, leaveOpen: true);
            writer = new StreamWriter(pipe, leaveOpen: true);
        }

        public Task SendAsync<T>(T message, CancellationToken cancellation) =>
            Protocol.WriteAsync(writer!, message, cancellation);

        public async Task<T> ReceiveAsync<T>(CancellationToken cancellation) where T : class =>
            await Protocol.ReadAsync<T>(reader!, cancellation) ?? throw new IOException("The test host closed its connection.");

        public async Task<string> DescribeExitAsync(Exception cause)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            lock (errors)
                return process.HasExited ? $"Exit code {process.ExitCode}. {errors}".Trim() : cause.Message;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
            {
                // The process ended first.
            }

            using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await pipe.DisposeAsync();
            process.Dispose();
            settings.Dispose();
            workspace.Owner?.Dispose();
        }
    }
}
