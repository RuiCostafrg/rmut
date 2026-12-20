namespace Rmut.Cli;

internal sealed class CompilerServer(string assembly) : IAsyncDisposable
{
    private readonly string pipe = $"rmut-{Guid.NewGuid():N}";

    public string PipeName => pipe;

    // Reading the pipe name for diagnostics does not start a server. Every
    // SDK invocation that can start one must rearm cleanup, including retries.
    private bool pipeRequested;

    private string RequestPipe()
    {
        pipeRequested = true;
        return pipe;
    }

    public bool UsesSameSdk(CompilerServer other) => other.IsSdkDirectory(SdkDirectory.FullName);

    internal bool CanReuseForProbes(CompilerServer selected, byte[] currentInputs, string originalRoot,
        CancellationToken cancellation) =>
        UsesSameSdk(selected) && currentInputs.AsSpan().SequenceEqual(FreshBuildSnapshot.Fingerprint(originalRoot, cancellation));

    public string[] BuildArguments => ["-nodeReuse:false", "-p:UseSharedCompilation=true",
        $"-p:SharedCompilationId={RequestPipe()}"];

    public static async Task<CompilerServer?> TryCreateAsync(string directory, TimeSpan timeout,
        CancellationToken cancellation)
    {
        try
        {
            var versionTask = DotnetProcess.RunAsync(directory, timeout, cancellation, "--version");
            var installedTask = DotnetProcess.RunAsync(directory, timeout, cancellation, "--list-sdks");
            await Task.WhenAll(versionTask, installedTask);
            var version = await versionTask;
            var installed = await installedTask;
            if (version.ExitCode != 0 || installed.ExitCode != 0)
                return null;

            var selected = version.Output.Trim();
            var prefix = selected + " [";
            var matches = installed.Output.Split('\n', StringSplitOptions.TrimEntries)
                .Where(line => line.StartsWith(prefix, StringComparison.Ordinal) && line.EndsWith(']'))
                .ToArray();
            if (matches.Length != 1)
                return null;

            var compiler = Path.Combine(matches[0][prefix.Length..^1], selected, "Roslyn", "bincore", "VBCSCompiler.dll");
            return Path.IsPathFullyQualified(compiler) && File.Exists(compiler)
                ? new CompilerServer(compiler)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private DirectoryInfo SdkDirectory => Directory.GetParent(assembly)!.Parent!.Parent!;

    public bool IsSdkDirectory(string path) => SameFullPath(path, SdkDirectory.FullName);

    public string? FindSdkEnvironmentOverride()
    {
        if (Environment.GetEnvironmentVariable("MSBuildExtensionsPath") is { } extensions &&
            !IsSdkDirectory(extensions))
            return "MSBuildExtensionsPath";

        if (Environment.GetEnvironmentVariable("MSBuildSDKsPath") is { } sdks &&
            !SameFullPath(sdks, Path.Combine(SdkDirectory.FullName, "Sdks")))
            return "MSBuildSDKsPath";

        return null;
    }

    private static bool SameFullPath(string path, string expected) =>
        Path.IsPathFullyQualified(path) &&
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).Equals(expected, StringComparison.Ordinal);

    public bool HasSdkCommonTargetsHook() => SdkDirectory.EnumerateDirectories("v*")
        .Any(directory => File.Exists(Path.Combine(directory.FullName, "Custom.After.Microsoft.Common.targets")));

    public bool IsSdkAnalyzer(string path)
    {
        var sdk = SdkDirectory;
        var packs = Path.Combine(sdk.Parent!.Parent!.FullName, "packs");
        return Workspace.Contains(sdk.FullName, path) || Workspace.Contains(packs, path);
    }

    public Task<ProcessResult> ReplayAsync(string directory, TimeSpan timeout, CancellationToken cancellation,
        string[] arguments, bool rejectFrameworkTypeConflicts = true) => DotnetProcess.RunAsync(directory, timeout, cancellation,
            ["exec", Path.Combine(Path.GetDirectoryName(assembly)!, "csc.dll"), $"/shared:{RequestPipe()}",
                "/noconfig", .. arguments, .. (rejectFrameworkTypeConflicts ? new[] { "/warnaserror+:0436" } : [])]);

    private CompilerClient? client;
    private bool disableClient;
    internal int ClientStarts { get; private set; }
    public string? ClientFailure { get; private set; }
    public int ClientResponses { get; private set; }
    public bool LocalHost { get; private set; }
    public bool SupportsMemoryEdits => LocalHost && !disableClient &&
        Environment.GetEnvironmentVariable("RMUT_INCREMENTAL_EMIT") == "1" &&
        Environment.GetEnvironmentVariable("RMUT_MEMORY_EDITS") == "1" &&
        Environment.GetEnvironmentVariable("RMUT_COMPILER_AUDIT") != "1";
    private int trimmedDownstream;
    public int IncrementalRejections { get; private set; }
    public int IncrementalEmissions { get; private set; }
    private readonly List<EmissionTiming> timings = [];

    private CompilerCounters? counters;
    private readonly Dictionary<string, (int Calls, double Cpu, double Jit, long Bytes)> costs = new();
    private CompilerCounters? previous;
    private long maxCommittedBytes;
    private int memorySamples;
    private readonly List<(int Calls, CompilerCounters Totals)> checkpoints = [];

    // Serial requests partition process totals. Charge startup to the first
    // request and background GC/JIT to the interval in which it ran.
    private void RecordCost(CompilerCounters current, string route)
    {
        var row = costs.GetValueOrDefault(route);
        costs[route] = (row.Calls + 1, row.Cpu + current.CpuMs - (previous?.CpuMs ?? 0),
            row.Jit + current.JitMs - (previous?.JitMs ?? 0),
            row.Bytes + current.AllocatedBytes - (previous?.AllocatedBytes ?? 0));
        maxCommittedBytes = Math.Max(maxCommittedBytes, current.CommittedBytes);
        memorySamples++;
        // Separate cold start from steady-state cost without timing every method.
        if (memorySamples == 1 || memorySamples % 32 == 0)
            checkpoints.Add((memorySamples, current));
        previous = current;
    }

    private readonly List<double> downstreamMs = [];

    public IEnumerable<string> EmissionMetrics()
    {
        if (timings.Count == 0) yield break;
        static string Summary(string phase, IEnumerable<double> samples)
        {
            var values = samples.Order().ToArray();
            var median = values[(values.Length - 1) / 2];
            var p95 = values[(int)Math.Ceiling(values.Length * .95) - 1];
            return FormattableString.Invariant($"Roslyn {phase}: {values.Length} calls, {values.Sum():F2} ms total, {median:F2} ms p50, {p95:F2} ms p95.");
        }
        if (counters is { } c)
            yield return FormattableString.Invariant($"Compiler client through last edit: PGO {c.Pgo}, JIT {c.JitMs:F2} ms, allocated {c.AllocatedBytes} bytes, collections {c.Gen0}/{c.Gen1}/{c.Gen2}.");
        if (previous is { } last)
            yield return FormattableString.Invariant($"Compiler GC: {memorySamples} responses, {last.PauseMs:F2} ms paused, {maxCommittedBytes} bytes max observed committed, {last.AvailableBytes} bytes available.");
        if (previous is { } final)
        {
            foreach (var (calls, totals) in checkpoints.Append((memorySamples, final)).DistinctBy(x => x.Item1))
                yield return FormattableString.Invariant($"Compiler checkpoint {calls}: CPU {totals.CpuMs:F2} ms, JIT {totals.JitMs:F2} ms, {totals.JitMethods} methods, {totals.JitIlBytes} IL bytes, GC {totals.PauseMs:F2} ms.");
        }
        if (client is not null)
        {
            yield return $"Compiler repeated argument plans: {client.RepeatedPlans}";
            yield return $"Compiler repeated references: {client.RepeatedReferences}, {client.ReferenceBytesSaved} raw bytes omitted.";
        }
        foreach (var (route, row) in costs)
            yield return FormattableString.Invariant($"Compiler cost {route}: {row.Calls} calls, CPU {row.Cpu:F2} ms, JIT {row.Jit:F2} ms, allocated {row.Bytes} bytes.");
        if (trimmedDownstream > 0)
            yield return $"Downstream requests omitting verified warning-only SonarAnalyzer.CSharp: {trimmedDownstream}";
        if (downstreamMs.Count > 0)
            yield return Summary("downstream client", downstreamMs);
        var attached = timings.Count(t => t.Attached);
        if (attached > 0) yield return $"Roslyn attached analyzer requests: {attached}";
        var bodyRejections = timings.Where(t => t.BodyRejectionMs.HasValue).ToArray();
        if (bodyRejections.Length != 0)
            yield return Summary("empty body rejection", bodyRejections.Select(t => t.BodyRejectionMs!.Value));
        yield return Summary("inputs", timings.Select(t => t.InputMs));
        yield return Summary("generators", timings.Select(t => t.GeneratorMs));
        yield return Summary("analyzers", timings.Select(t => t.AnalyzerMs));
        if (timings.Count > bodyRejections.Length)
            yield return Summary("emission", timings.Where(t => !t.BodyRejectionMs.HasValue).Select(t => t.EmitMs));
    }

    public int AuditedResponses { get; private set; }
    public double AuditSeconds { get; private set; }

    internal async Task<bool> TryUseLocalHostAsync()
    {
        if (!OperatingSystem.IsLinux() || SdkDirectory.Name != "10.0.404" ||
            client is not null || disableClient || LocalHost)
            return false;
        await ShutdownAsync();
        LocalHost = true;
        return true;
    }

    // Roslyn caches file metadata by path and last-write time. Resetting the
    // workspace restores the pre-test timestamp, so track prior replacements
    // across resets for the lifetime of the compiler as well.
    private readonly Dictionary<string, DateTime> referenceTimes = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal bool PrepareReplacedReference(string path, DateTime originalTime)
    {
        if (referenceTimes.TryGetValue(path, out var previous) && previous > originalTime)
            originalTime = previous;
        var current = File.GetLastWriteTimeUtc(path);
        if (current <= originalTime)
        {
            if (originalTime > DateTime.MaxValue.AddSeconds(-2))
                return false;
            File.SetLastWriteTimeUtc(path, originalTime.AddSeconds(2));
            current = File.GetLastWriteTimeUtc(path);
            if (current <= originalTime)
                return false;
        }
        referenceTimes[path] = current;
        return true;
    }

    // The staged switched replay and isolated classifications are strictly serial.
    public async Task<ProcessResult> ClassifyAsync(string directory, TimeSpan timeout, CancellationToken cancellation,
        string[] arguments, bool rejectFrameworkTypeConflicts, bool production = false, CompilerClient.Edit? edit = null)
    {
        if (edit is not null && (!production || !SupportsMemoryEdits))
            return new ProcessResult(-1, "", "In-memory compilation is unavailable.");
        if (!OperatingSystem.IsLinux() || disableClient)
            return await ReplayAsync(directory, timeout, cancellation, arguments, rejectFrameworkTypeConflicts);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        try
        {
            if (client is null)
            {
                client = new CompilerClient(Path.Combine(Path.GetDirectoryName(assembly)!, "csc.dll"),
                    LocalHost ? pipe : RequestPipe(), LocalHost);
                ClientStarts++;
            }
            var audit = LocalHost && production && Environment.GetEnvironmentVariable("RMUT_COMPILER_AUDIT") == "1";
            var emit = LocalHost && production && !audit && Environment.GetEnvironmentVariable("RMUT_INCREMENTAL_EMIT") == "1";
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!production && SupportsMemoryEdits)
            {
                var selected = ClassificationAnalyzers.SelectDownstream(directory, arguments, IsSdkAnalyzer);
                if (selected.Length < arguments.Length) trimmedDownstream++;
                arguments = selected;
            }
            if (production && !rejectFrameworkTypeConflicts && edit is { WriteOutputs: false } &&
                Environment.GetEnvironmentVariable("RMUT_EMPTY_BODY_REJECTION") == "1")
                edit = edit with { CheckEmptyBody = true };
            var result = await client.CompileAsync(directory,
                rejectFrameworkTypeConflicts ? [.. arguments, "/warnaserror+:0436"] : arguments, deadline.Token, audit, emit, edit);
            if (result.Counters is { } sample)
            {
                if (edit is not null) counters = sample;
                RecordCost(sample, !production ? "downstream" : result.ExitCode == 0 ? "emitted" : "rejected");
            }
            if (!production)
                downstreamMs.Add(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if (result.IncrementalEmission)
            {
                if (result.Timing is { } timing) timings.Add(timing);
                if (result.ExitCode == 0) IncrementalEmissions++;
                else IncrementalRejections++;
            }
            if (audit)
            {
                AuditSeconds += result.AuditSeconds ?? throw new InvalidDataException("Missing SDK audit response.");
                AuditedResponses++;
            }
            ClientResponses++;
            return result;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or
            System.Text.Json.JsonException or InvalidDataException or OperationCanceledException)
        {
            var error = client is null ? "" : await client.StopAfterFailureAsync();
            client = null;
            disableClient = true;
            cancellation.ThrowIfCancellationRequested();
            // The caller resets all outputs before falling back to MSBuild.
            ClientFailure = error.Length == 0 ? ex.Message : $"{ex.Message} {error}";
            return new ProcessResult(-1, "", ClientFailure, TimedOut: deadline.IsCancellationRequested);
        }
    }

    internal async Task ReleaseClientAsync()
    {
        client?.Dispose();
        client = null;
        await ShutdownAsync();
    }

    public async ValueTask DisposeAsync()
    {
        // An MSBuild fallback can start the pipe again during a local trial.
        await ReleaseClientAsync();
    }

    internal async Task ShutdownAsync()
    {
        if (!pipeRequested)
            return;
        var shutdown = await DotnetProcess.RunAsync(Path.GetDirectoryName(assembly)!, TimeSpan.FromSeconds(15), CancellationToken.None,
            "exec", assembly, $"-pipename:{pipe}", "-shutdown");
        if (shutdown.ExitCode != 0)
            throw new IOException($"Could not stop the private compiler server. {shutdown.Diagnostics}");
        pipeRequested = false;
    }
}
