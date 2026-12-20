using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Cryptography;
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
    [JsonDerivedType(typeof(Sources), "sources")]
    [JsonDerivedType(typeof(Prepare), "prepare")]
    [JsonDerivedType(typeof(ReleaseCompiler), "releaseCompiler")]
    [JsonDerivedType(typeof(EvaluateSwitched), "evaluateSwitched")]
    [JsonDerivedType(typeof(Evaluate), "evaluate")]
    [JsonDerivedType(typeof(CompileBlockProbe), "compileBlockProbe")]
    [JsonDerivedType(typeof(MessageShape), "messageShape")]
    [JsonDerivedType(typeof(Log), "log")]
    [JsonDerivedType(typeof(Finish), "finish")]
    private abstract record Request;
    private sealed record Baseline : Request;
    private sealed record Sources : Request;
    private sealed record Prepare(InstrumentedFile[] Files, string? FirstMutant) : Request;
    private sealed record ReleaseCompiler : Request;
    private sealed record EvaluateSwitched(string[] Ids) : Request;
    private sealed record CompileBlockProbe(int Index, string Content) : Request;
    private sealed record Evaluate(int Index, string MutatedSource, bool CompileOnly, bool CheckDownstream) : Request;
    private sealed record MessageShape(int Index, string Digest) : Request;
    private sealed record Log(string Text) : Request;
    private sealed record Finish(RunReport Report) : Request;
    private sealed class OutcomeInputsChanged : IOException;

    public static async Task<RunReport> RunAsync(
        RunOptions options, TimeSpan timeout, Action<string> log, CancellationToken cancellation)
    {
        var assembly = typeof(NativeRunner).Assembly;
        var packagedRid = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "RmutNativeRid").Value;
        if (packagedRid != RuntimeInformation.RuntimeIdentifier)
            throw new IOException($"The installed Rmut engine targets {packagedRid}. This runtime is {RuntimeInformation.RuntimeIdentifier}.");

        await using var session = new EvaluationSession(options, timeout, cancellation);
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

            try
            {
                return await RunEngineAsync(binary, session, log, cancellation);
            }
            catch (OutcomeInputsChanged)
            {
                log("Outcome cache inputs changed during execution. Retrying without cached outcomes.");
                await using var retry = new EvaluationSession(options with { OutcomeCache = null }, timeout, cancellation);
                return await RunEngineAsync(binary, retry, log, cancellation);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static string? ProbeKey(SourceFile file, string content, string selector)
    {
        const string marker = "RMUT_BLOCK_<selector>";
        if (selector.Length == 0 || file.Content.Contains(selector, StringComparison.Ordinal) ||
            content.Contains(marker, StringComparison.Ordinal))
            return null;
        return $"strict {Digest(file.Path)} {Digest(content.Replace(selector, marker, StringComparison.Ordinal))}";
    }

    internal static string BuildEvidence(RunResult result, bool built)
    {
        if (result.Outcome == Outcome.BuildFailed)
        {
            var codes = System.Text.RegularExpressions.Regex.Matches(result.Details ?? "", @"(?:^|: )error (CS[0-9]+):")
                .Select(match => match.Groups[1].Value).Distinct().Order(StringComparer.Ordinal).ToArray();
            return codes.Length == 0 ? "unknown" : string.Join(",", codes);
        }
        return built || result.Outcome is Outcome.Passed or Outcome.TestFailed ? "compiled" : "unknown";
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
            var audit = Environment.GetEnvironmentVariable("RMUT_CLASSIFICATION_AUDIT") == "1";
            var reuseBuilds = audit && Environment.GetEnvironmentVariable("RMUT_TRUST_MESSAGE_EDITS") == "1";
            var reuseErrors = reuseBuilds && Environment.GetEnvironmentVariable("RMUT_TRUST_REJECTIONS") == "1";
            var reuseProbes = reuseErrors && Environment.GetEnvironmentVariable("RMUT_TRUST_PROBES") == "1";
            var reuseProjects = reuseProbes && Environment.GetEnvironmentVariable("RMUT_TRUST_PROJECT_BUILDS") == "1";
            IReadOnlyList<SourceFile> inventory = [];
            string? probeSelector = null;
            var loggedClientFailure = false;
            while (await engine.StandardOutput.ReadLineAsync(cancellation) is { } line)
            {
                var request = JsonSerializer.Deserialize<Request>(line, Protocol);
                switch (request)
                {
                    case Baseline:
                        var baselineStarted = Stopwatch.GetTimestamp();
                        var baseline = await session.BaselineAsync(cancellation);
                        session.RecordPhase("baseline request", baselineStarted);
                        if (session.DirectBaselineTests > 0)
                            log($"Fresh xUnit baseline matched {session.DirectBaselineTests} seed project tests.");
                        if (session.OutcomeCache?.ProjectInventory is not null)
                            log("Recorded xUnit project inventory from baseline TRX.");
                        if (session.UsedBaselineBuildMode is { } buildMode)
                            log($"Baseline build mode: {buildMode}");
                        if (session.OutcomeCache is { RejectedBeforeDependencies: true })
                        {
                            log("Outcome cache: invalidated.");
                            log("Changed input prefix rejected cached outcomes before dependency hashing.");
                        }
                        else if (session.OutcomeCache is { InputsVerified: true } cache)
                            log(cache.SnapshotMatched ? "Outcome cache: matched." :
                                cache.SnapshotInvalidated ? "Outcome cache: invalidated." :
                                cache.SnapshotPresent ? "Outcome cache: unreadable." : "Outcome cache: empty.");
                        if (audit && session.OutcomeCache is { AuditInputsMatched: true })
                            log("Classification seed fingerprint reconstructed.");
                        await ReplyAsync(baseline);
                        break;
                    case Sources:
                        var discoveryStarted = Stopwatch.GetTimestamp();
                        var sources = await session.DiscoverAsync(cancellation);
                        session.RecordPhase("discovery request", discoveryStarted);
                        if (session.UsedCapturedDiscovery)
                            log("Production sources read from the original build.");
                        else if (session.CapturedDiscoveryRejection is { } discoveryRejection)
                            log($"Captured source discovery skipped. {discoveryRejection}");
                        sourceCount = sources.Paths.Count;
                        if (audit)
                        {
                            inventory = sources.Paths;
                            probeSelector = sources.BlockProbeSelector;
                            for (int i = 0; i < inventory.Count; i++)
                            {
                                var file = inventory[i];
                                log($"Classification input {i} {Digest(file.Path)} {Digest(file.Content)}");
                            }
                        }
                        await ReplyAsync(sources);
                        break;
                    case MessageShape shape when audit && (uint)shape.Index < (uint)sourceCount &&
                        shape.Digest is { Length: 64 } && shape.Digest.All(Uri.IsHexDigit):
                        log($"Exception message shape {shape.Index} {shape.Digest}");
                        if (reuseBuilds)
                            session.OutcomeCache?.MessageShape(inventory[shape.Index], shape.Digest);
                        break;
                    case Prepare preparation when preparation.Files is { Length: > 0 } &&
                        (preparation.FirstMutant is null ||
                            (session.SwitchedWorkers == 2 && preparation.FirstMutant.Length == 64)) &&
                        preparation.Files.All(file => file is not null && (uint)file.Index < (uint)sourceCount &&
                            file.Content is not null):
                        var baselinePipe = session.BaselineCompilerPipe;
                        var preparationStarted = Stopwatch.GetTimestamp();
                        var prepared = await session.PrepareSwitchedAsync(
                            preparation.Files, preparation.FirstMutant, cancellation);
                        session.RecordPhase("preparation request", preparationStarted);
                        if (baselinePipe is not null && session.BlockProbeCompilerPipe == baselinePipe)
                            log($"Transferred baseline compiler pipe: {baselinePipe}");
                        foreach (var diagnostic in session.SwitchedPreparationDiagnostics)
                            log(diagnostic);
                        log(prepared.Build switch
                        {
                            SwitchedBuild.Incremental or SwitchedBuild.IncrementalWithDirectConsole => "Incremental switched build ready.",
                            SwitchedBuild.Clean => "Switched build ready.",
                            _ => "Switched build unavailable. Using fresh execution."
                        });
                        if (prepared.Build != SwitchedBuild.Unavailable && session.UsedCompilerReplay)
                            log("Incremental compiler replay ready.");
                        else if (session.CompilerReplayRejection is { } replayRejection)
                            log($"Compiler replay skipped. {replayRejection}");
                        if (prepared.Build == SwitchedBuild.IncrementalWithDirectConsole)
                            log("Direct VSTest console ready.");
                        if (prepared.FirstResult is not null)
                        {
                            log("Switched control completed with a speculative mutant.");
                            log($"Switched execution {preparation.FirstMutant}");
                        }
                        await ReplyAsync(new
                        {
                            Ready = prepared.Build != SwitchedBuild.Unavailable,
                            prepared.FirstResult
                        });
                        break;
                    case ReleaseCompiler:
                        if (await session.ReleaseSelectedCompilerAsync())
                            log("Released selected compiler before mutant tests.");
                        break;
                    case EvaluateSwitched evaluation when evaluation.Ids is { Length: > 0 } &&
                        evaluation.Ids.Length <= session.SwitchedWorkers &&
                        evaluation.Ids.All(id => id is { Length: 64 }):
                        var batchStarted = Stopwatch.GetTimestamp();
                        var results = await Task.WhenAll(evaluation.Ids.Select(id =>
                            session.EvaluateSwitchedAsync(id, cancellation)));
                        session.RecordPhase("batch request", batchStarted);
                        if (results.Length > 1)
                            log($"Switched batch completed with {results.Length} workers.");
                        for (var index = 0; index < results.Length; index++)
                        {
                            if (results[index] is not null)
                                log($"Switched execution {evaluation.Ids[index]}");
                        }
                        await ReplyAsync(results);
                        break;
                    case CompileBlockProbe probe when (uint)probe.Index < (uint)sourceCount && probe.Content is not null:
                        var previousPipe = session.BlockProbeCompilerPipe;
                        var priorFreshPipe = session.FreshCompilerPipe;
                        var probeStarted = Stopwatch.GetTimestamp();
                        var probeKey = reuseProbes && probeSelector is not null
                            ? ProbeKey(inventory[probe.Index], probe.Content, probeSelector) : null;
                        var cachedProbe = probeKey is not null && session.UsedCapturedDiscovery
                            ? session.OutcomeCache?.ReuseCompilation(inventory[probe.Index], probeKey,
                                compileOnly: true, downstream: false, allowErrors: true) : null;
                        var probeResult = cachedProbe ?? await session.CompileBlockProbeAsync(probe.Index, probe.Content, cancellation);
                        var probeElapsed = Stopwatch.GetElapsedTime(probeStarted);
                        session.RecordPhase("block probe", probeStarted);
                        if (audit && probeSelector is { Length: > 0 })
                        {
                            var file = inventory[probe.Index];
                            var normalized = probe.Content.Replace(probeSelector, "RMUT_BLOCK_<selector>", StringComparison.Ordinal);
                            var status = BuildEvidence(probeResult, false);
                            if (cachedProbe is not null)
                                log($"Reused {probeKey} {status}");
                            else if (probeKey is not null && probeResult.Outcome == Outcome.Passed)
                                session.OutcomeCache?.RememberCompilation(probeKey);
                            else if (probeKey is not null)
                                session.OutcomeCache?.RememberRejection(probeKey, file, probeResult);
                            log($"Probe evidence {Digest(file.Path)} {Digest(normalized)} {status} {probeElapsed.TotalMilliseconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)}");
                        }
                        if (previousPipe is null && session.BlockProbeCompilerPipe is { } pipe)
                            log($"Block probe compiler pipe: {pipe}");
                        if (priorFreshPipe is null && session.FreshCompilerPipe is { } probeFreshPipe)
                            log($"Fresh compiler pipe: {probeFreshPipe}");
                        await ReplyAsync(probeResult);
                        break;
                    case Evaluate evaluation when (uint)evaluation.Index < (uint)sourceCount &&
                        evaluation.MutatedSource is not null:
                        var freshStarted = Stopwatch.GetTimestamp();
                        var buildKey = reuseBuilds
                            ? $"{Digest(inventory[evaluation.Index].Path)} {Digest(evaluation.MutatedSource)}" : null;
                        if (buildKey is not null && session.UsedCapturedDiscovery &&
                            session.OutcomeCache?.ReuseCompilation(inventory[evaluation.Index], buildKey,
                                evaluation.CompileOnly, evaluation.CheckDownstream, reuseErrors, reuseProjects) is { } cachedBuild)
                        {
                            log(evaluation.CheckDownstream ? $"Reused project {buildKey}" :
                                cachedBuild.Outcome == Outcome.Passed ? $"Reused compilation {buildKey}" :
                                $"Reused rejection {buildKey} {BuildEvidence(cachedBuild, false)}");
                            await ReplyAsync(cachedBuild);
                            break;
                        }
                        var cacheKey = session.OutcomeCache is null || evaluation.CompileOnly ? null :
                            $"{evaluation.Index}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(evaluation.MutatedSource)))}";
                        var fresh = cacheKey is null ? null : session.OutcomeCache?.Find(cacheKey);
                        if (fresh is null)
                        {
                            var previousCompiler = session.FreshCompilerPipe;
                            fresh = await session.EvaluateMutantAsync(
                                evaluation.Index, evaluation.MutatedSource, cancellation, evaluation.CompileOnly,
                                evaluation.CheckDownstream);
                            if (audit)
                            {
                                var file = inventory[evaluation.Index];
                                var status = BuildEvidence(fresh, session.LastEditBuilt);
                                if (reuseProjects && buildKey is not null && evaluation.CheckDownstream &&
                                    !evaluation.CompileOnly && session.LastEditBuilt && status == "compiled")
                                {
                                    // Only the independent project build can witness a downstream repair.
                                    session.OutcomeCache?.RememberCompilation("project " + buildKey);
                                    log($"Verified project {buildKey}");
                                }
                                else if (buildKey is not null && status == "compiled" && !evaluation.CheckDownstream)
                                    session.OutcomeCache?.RememberCompilation(buildKey);
                                else if (reuseErrors && buildKey is not null && !evaluation.CheckDownstream)
                                    session.OutcomeCache?.RememberRejection(buildKey, file, fresh);
                                log($"Classification evidence {Digest(file.Path)} {Digest(evaluation.MutatedSource)} {status} {Stopwatch.GetElapsedTime(freshStarted).TotalMilliseconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)}");
                            }
                            if (previousCompiler is null && session.FreshCompilerPipe is { } freshPipe)
                                log($"Fresh compiler pipe: {freshPipe}");
                            if (session.FreshBuildDiagnostic is { } freshBuildDiagnostic)
                                log(freshBuildDiagnostic);
                        }
                        else
                        {
                            log("Outcome cache hit.");
                        }
                        session.RecordPhase("fresh request", freshStarted);
                        if (cacheKey is not null)
                            session.OutcomeCache?.Remember(cacheKey, fresh);
                        await ReplyAsync(fresh);
                        break;
                    case Log message when message.Text is not null:
                        log(message.Text);
                        break;
                    case Finish finish when finish.Report is not null:
                        foreach (var id in session.XunitRuns)
                            log($"Isolated xUnit execution {id}");
                        if (session.IncrementalRejections > 0)
                            log($"Incremental production rejections: {session.IncrementalRejections}");
                        if (session.IncrementalEmissions > 0)
                            log($"Incremental production emissions: {session.IncrementalEmissions}");
                        if (session.CompilerAudits > 0)
                            log(FormattableString.Invariant($"SDK emission comparisons: {session.CompilerAudits} in {session.CompilerAuditSeconds:F3} seconds."));
                        if (session.LocalCompilerResponses > 0)
                            log($"Local SDK compiler responses: {session.LocalCompilerResponses}");
                        if (session.SharedClientResponses > 0)
                            log($"Shared switched and selected SDK client responses: {session.SharedClientResponses}");
                        if (session.VerifiedWarningPlans)
                            log("Verified pinned warning analyzer omission in both private baseline projects.");
                        if (session.BuildsWithoutTieredPgo > 0)
                            log($"Private incremental builds requesting TieredPGO=0: {session.BuildsWithoutTieredPgo}");
                        foreach (var requestLimit in session.PrivateHeapRequests)
                            log(requestLimit);
                        if (session.UsedCompactBuild)
                            log("Private incremental build requested GCConserveMemory=9.");
                        if (session.OmittedWarningAnalyzer)
                            log("Compile-only replay omitted verified warning-only SonarAnalyzer.CSharp.");
                        if (session.UsedCapturedFreshOutputs)
                            log("Fresh snapshot used output paths captured during compilation.");
                        engine.StandardInput.Close();
                        await engine.WaitForExitAsync(cancellation);
                        cancellation.ThrowIfCancellationRequested();
                        if (engine.ExitCode != 0)
                            throw new IOException($"The Rust engine exited with code {engine.ExitCode}.");
                        if (session.OutcomeCache is { } outcomes)
                        {
                            var validationStarted = Stopwatch.GetTimestamp();
                            if (!outcomes.ReusedOutcomesStillValid(cancellation))
                                throw new OutcomeInputsChanged();
                            session.RecordPhase("final cache validation", validationStarted);
                            if (outcomes.ParallelDependencyPasses > 0)
                                log($"Parallel dependency fingerprints: {outcomes.ParallelDependencyPasses}");
                            outcomes.Save(finish.Report, cancellation);
                        }
                        foreach (var phase in session.PhaseTimings)
                            log(phase);
                        return finish.Report;
                    default:
                        throw new IOException("Invalid request from the Rust engine.");
                }
                if (!loggedClientFailure && session.CompilerClientFailure is { } failure)
                {
                    log($"Persistent compiler client disabled. Retrying through MSBuild. {failure}");
                    loggedClientFailure = true;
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

        Task ReplyAsync<T>(T response) =>
            engine.StandardInput.WriteLineAsync(JsonSerializer.Serialize(response, Protocol).AsMemory(), cancellation);
    }
}
