using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rmut.Cli;

internal static class NativeRunner
{
    private static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "command")]
    [JsonDerivedType(typeof(Baseline), "baseline")]
    [JsonDerivedType(typeof(ValidateBaseline), "validateBaseline")]
    [JsonDerivedType(typeof(Sources), "sources")]
    [JsonDerivedType(typeof(ReuseSwitched), "reuseSwitched")]
    [JsonDerivedType(typeof(Prepare), "prepare")]
    [JsonDerivedType(typeof(EvaluateSwitchedBatch), "evaluateSwitchedBatch")]
    [JsonDerivedType(typeof(CoverageBatchIds), "coverageBatchIds")]
    [JsonDerivedType(typeof(EvaluateSwitched), "evaluateSwitched")]
    [JsonDerivedType(typeof(Evaluate), "evaluate")]
    [JsonDerivedType(typeof(Log), "log")]
    [JsonDerivedType(typeof(Finish), "finish")]
    private abstract record Request;
    private sealed record Baseline : Request;
    private sealed record ValidateBaseline : Request;
    private sealed record Sources : Request;
    private sealed record ReuseSwitched(string[] Ids) : Request;
    private sealed record Prepare(InstrumentedFile[] Files) : Request;
    private sealed record CoverageBatchIds : Request;
    private sealed record EvaluateSwitchedBatch(string[] Ids) : Request;
    private sealed record EvaluateSwitched(string Id, bool PrepareNext) : Request;
    private sealed record Evaluate(string Id, int Index, string MutatedSource) : Request;
    private sealed record Log(string Text) : Request;
    private sealed record Finish(RunReport Report) : Request;

    public static async Task<RunReport> RunAsync(
        RunOptions options, TimeSpan timeout, Action<string> log, CancellationToken cancellation)
    {
        var assembly = typeof(NativeRunner).Assembly;
        var packagedRid = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "RmutNativeRid").Value;
        if (packagedRid != RuntimeInformation.RuntimeIdentifier)
            throw new IOException($"The installed Rmut engine targets {packagedRid}. This runtime is {RuntimeInformation.RuntimeIdentifier}.");

        await using var session = new EvaluationSession(options, timeout, cancellation, log);
        var binaryName = OperatingSystem.IsWindows() ? "rmut-native.exe" : "rmut-native";
        var packagedBinary = Path.Combine(Path.GetDirectoryName(assembly.Location)!, binaryName);
        // NuGet extraction may discard executable permissions. Restore them on a private copy.
        var directory = Directory.CreateTempSubdirectory("rmut-engine-");
        try
        {
            var binary = Path.Combine(directory.FullName, binaryName);
            File.Copy(packagedBinary, binary);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(binary, UnixFileMode.UserRead | UnixFileMode.UserExecute);

            var report = await RunEngineAsync(binary, session, log, cancellation);
            var compilerStopped = await session.TryStopCompilerAsync();
            if (!session.RetryWithFreshExecution && session.ReusedOutcomesStillValid(cancellation))
            {
                return session.Complete(report, cancellation, publish: compilerStopped);
            }

            log("Outcome inputs changed during execution. Retrying with fresh execution.");
            await using var retry = new EvaluationSession(options with { OutcomeCache = null, Switched = false, SwitchedTestAssembly = null, ReplayCompiler = false, SeparateRestore = false, StandaloneReplay = false, ReplayBeforeBaselineTest = false, SwitchedWorkers = 1, DirectBaseline = false, DirectSwitchedTests = false, AttributeCoverage = false, DirectAssemblyLaunch = false }, timeout, cancellation);
            return await RunEngineAsync(binary, retry, log, cancellation);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    internal static Task RunBatchAsync(IEnumerable<int> pending, Func<int, bool> fullSuite,
        Func<int, bool, CancellationToken, Task> run, CancellationToken cancellation)
    {
        // Start long full-suite work first and refill each slot independently.
        var jobs = pending.Select(index => (Index: index, Full: fullSuite(index))).OrderByDescending(job => job.Full);
        return Parallel.ForEachAsync(jobs,
            new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = cancellation },
            async (job, token) => await run(job.Index, job.Full, token));
    }

    private static async Task<RunReport> RunEngineAsync(
        string binary, EvaluationSession session, Action<string> log, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(binary)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        };
        using var engine = Process.Start(start) ?? throw new IOException("Could not start the Rust engine.");
        try
        {
            // Each line is one request. Only requests that invoke the SDK receive a reply.
            var sourceCount = 0;
            HashSet<string>? filteredIds = null;
            while (await engine.StandardOutput.ReadLineAsync(cancellation) is { } line)
            {
                var request = JsonSerializer.Deserialize<Request>(line, Protocol);
                switch (request)
                {
                    case Baseline:
                        var baseline = await session.BaselineAsync(cancellation);
                        await ReplyAsync(new { result = baseline, deferred = session.BaselineDeferred });
                        break;
                    case ValidateBaseline:
                        await ReplyAsync(await session.ValidateDeferredBaselineAsync(cancellation));
                        break;
                    case Sources:
                        var sources = await session.DiscoverAsync(cancellation);
                        if (session.UsedCapturedDiscovery)
                            log("Captured source discovery used.");
                        sourceCount = sources.Paths.Count;
                        await ReplyAsync(sources);
                        break;
                    case ReuseSwitched reuse when reuse.Ids is { Length: > 0 } &&
                        reuse.Ids.All(id => id is { Length: 64 }) &&
                        reuse.Ids.Distinct(StringComparer.Ordinal).Count() == reuse.Ids.Length:
                        var outcomes = session.ReuseSwitched(reuse.Ids);
                        await ReplyAsync(outcomes);
                        break;
                    case Prepare preparation when preparation.Files is { Length: > 0 } &&
                        preparation.Files.All(file => file is not null && (uint)file.Index < (uint)sourceCount &&
                            file.Content is not null):
                        var ready = await session.PrepareSwitchedAsync(preparation.Files, cancellation);
                        if (session.UsedCompilerReplay)
                            log("Switched compiler replay used.");
                        else if (session.CompilerReplayRejection is { } reason)
                            log($"Switched compiler replay unavailable. {reason}");
                        log(ready ? "Switched build ready." : "Switched build unavailable. Using fresh execution.");
                        await ReplyAsync(ready);
                        break;
                    case CoverageBatchIds when session.SwitchedWorkers == 2:
                        var eligible = session.CoverageBatchIds();
                        filteredIds = session.CanQueueCoverage ? eligible.ToHashSet(StringComparer.Ordinal) : null;
                        await ReplyAsync(new { ids = eligible, queue = filteredIds is not null });
                        break;
                    case EvaluateSwitchedBatch batch when session.SwitchedWorkers == 2 &&
                        batch.Ids is { Length: > 0 and <= 64 } &&
                        (filteredIds is not null || batch.Ids.Length == 2) &&
                        batch.Ids.All(id => id is { Length: 64 }) &&
                        batch.Ids.Distinct(StringComparer.Ordinal).Count() == batch.Ids.Length:
                        log(filteredIds is null ? "Switched batch: 2." : $"Coverage queue: {batch.Ids.Length}.");
                        var results = new RunResult?[batch.Ids.Length];
                        var pending = new List<int>();
                        for (var index = 0; index < batch.Ids.Length; index++)
                        {
                            var id = batch.Ids[index];
                            if (session.TryReuse(id, out var batchReuse))
                            {
                                log($"Reused outcome {id}");
                                session.Remember(id, batchReuse, switched: true);
                                results[index] = batchReuse;
                            }
                            else
                                pending.Add(index);
                        }
                        var cohort = filteredIds;
                        await RunBatchAsync(pending, index => cohort is not null && !cohort.Contains(batch.Ids[index]),
                            async (index, full, token) =>
                            {
                                results[index] = await session.EvaluateSwitchedAsync(batch.Ids[index], token,
                                    filteredOnly: session.AttributedCoverageEnabled && !full, skipCoverage: full);
                            }, cancellation);
                        // Cache writes and retries stay serial and in request order.
                        foreach (var index in pending)
                        {
                            var id = batch.Ids[index];
                            if (session.AttributedCoverageEnabled && results[index] is null &&
                                (cohort is null || cohort.Contains(id)))
                                results[index] = await session.EvaluateSwitchedAsync(id, cancellation, skipCoverage: true);
                            RecordSwitched(id, results[index]);
                        }
                        await ReplyAsync(results);
                        break;
                    case EvaluateSwitched evaluation when evaluation.Id is { Length: 64 }:
                        if (session.TryReuse(evaluation.Id, out var reusedSwitched))
                        {
                            log($"Reused outcome {evaluation.Id}");
                            session.Remember(evaluation.Id, reusedSwitched, switched: true);
                            await ReplyAsync(reusedSwitched);
                            break;
                        }
                        var switched = await session.EvaluateSwitchedAsync(evaluation.Id, cancellation,
                            prepareNext: evaluation.PrepareNext);
                        RecordSwitched(evaluation.Id, switched);
                        await ReplyAsync(switched);
                        break;
                    case Evaluate evaluation when evaluation.Id is { Length: 64 } &&
                        (uint)evaluation.Index < (uint)sourceCount &&
                        evaluation.MutatedSource is not null:
                        var key = evaluation.Id;
                        if (session.TryReuse(key, out var reused))
                        {
                            log($"Reused outcome {evaluation.Id}");
                            session.Remember(key, reused);
                            await ReplyAsync(reused);
                            break;
                        }
                        var result = await session.EvaluateMutantAsync(
                            evaluation.Index, evaluation.MutatedSource, cancellation);
                        session.Remember(key, result);
                        await ReplyAsync(result);
                        break;
                    case Log message when message.Text is not null:
                        log(message.Text);
                        break;
                    case Finish finish when finish.Report is not null:
                        engine.StandardInput.Close();
                        await engine.WaitForExitAsync(cancellation);
                        cancellation.ThrowIfCancellationRequested();
                        if (engine.ExitCode != 0)
                            throw new IOException($"The Rust engine exited with code {engine.ExitCode}.");
                        var validatedBaseline = await session.ValidateDeferredBaselineAsync(cancellation);
                        return validatedBaseline is { Outcome: not Outcome.Passed }
                            ? new RunReport(validatedBaseline, [])
                            : finish.Report;
                    default:
                        throw new IOException("Invalid request from the Rust engine.");
                }
            }

            await engine.WaitForExitAsync(cancellation);
            throw new IOException($"The Rust engine exited without a report (code {engine.ExitCode}).");
        }
        catch (IOException) when (cancellation.IsCancellationRequested)
        {
            cancellation.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            if (!engine.HasExited)
            {
                try
                {
                    engine.Kill();
                }
                catch (InvalidOperationException) when (engine.HasExited)
                {
                }
                catch (Win32Exception) when (engine.HasExited)
                {
                }
                await engine.WaitForExitAsync();
            }
        }

        void RecordSwitched(string id, RunResult? result)
        {
            if (result is null)
                return;
            log($"Switched execution {id}");
            session.Remember(id, result, switched: true);
        }

        Task ReplyAsync<T>(T response) =>
            engine.StandardInput.WriteLineAsync(JsonSerializer.Serialize(response, Protocol).AsMemory(), cancellation);
    }
}
