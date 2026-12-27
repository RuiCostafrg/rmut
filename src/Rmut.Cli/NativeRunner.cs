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
    [JsonDerivedType(typeof(EvaluateSwitched), "evaluateSwitched")]
    [JsonDerivedType(typeof(Announce), "announce")]
    [JsonDerivedType(typeof(Evaluate), "evaluate")]
    [JsonDerivedType(typeof(Log), "log")]
    [JsonDerivedType(typeof(Finish), "finish")]
    private abstract record Request;
    private sealed record Baseline : Request;
    private sealed record ValidateBaseline : Request;
    private sealed record Sources : Request;
    private sealed record ReuseSwitched(string[] Ids) : Request;
    private sealed record Prepare(InstrumentedFile[] Files) : Request;
    private sealed record EvaluateSwitchedBatch(string[] Ids) : Request;
    private sealed record EvaluateSwitched(string Id) : Request;
    private sealed record Announce(string Id, int Index, string MutatedSource) : Request;
    private sealed record Evaluate(string Id, int Index, string MutatedSource) : Request;
    private sealed record Log(string Text) : Request;
    private sealed record Finish(RunReport Report) : Request;

    public static async Task<RunReport> RunAsync(
        RunOptions options, TimeSpan timeout, Action<string> log, CancellationToken cancellation)
    {
        options = options.WithRecordedConfiguration();
        var assembly = typeof(NativeRunner).Assembly;
        var packagedRid = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "RmutNativeRid").Value;
        var hostRid = PortableRid(RuntimeInformation.RuntimeIdentifier);
        if (packagedRid != hostRid)
            throw new IOException($"The installed Rmut engine targets {packagedRid}. This runtime is {hostRid}.");

        await using var session = new EvaluationSession(options, timeout, cancellation, log);
        var binaryName = OperatingSystem.IsWindows() ? "rmut-native.exe" : "rmut-native";
        var binary = Path.Combine(Path.GetDirectoryName(assembly.Location)!, binaryName);
        DirectoryInfo? directory = null;
        try
        {
            // NuGet extraction may discard executable permissions. Restore them on a private copy.
            // Windows has no such permission, and it can keep the file locked for a moment after
            // the engine exits, so a copy could not be deleted.
            if (!OperatingSystem.IsWindows())
            {
                directory = Directory.CreateTempSubdirectory("rmut-engine-");
                var copy = Path.Combine(directory.FullName, binaryName);
                File.Copy(binary, copy);
                File.SetUnixFileMode(copy, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                binary = copy;
            }

            RunReport? report = null;
            try
            {
                report = await RunEngineAsync(binary, session, log, cancellation);
            }
            catch (WarmControlFailedException)
            {
                // Without a report the run starts over below.
            }
            var compilerStopped = await session.TryStopCompilerAsync();
            if (session.SplitBuildMismatch)
            {
                log("Retrying with the normal build.");
                return await RunAsync(options with { SplitBuild = false }, timeout, log, cancellation);
            }
            if (session.BaselineNeedsDefaultThreads)
            {
                // The failed tests may have changed the workspace, so nothing from this session is kept.
                log("The baseline did not pass with an extra thread. Starting over with the default thread pool.");
                return await RunAsync(options with { ExtraTestThread = false }, timeout, log, cancellation) with
                {
                    TestThreads = new TestThreads("default", Reason: "The baseline did not pass with an extra thread.")
                };
            }
            if (report is null || !await session.ConfirmWarmAsync(cancellation))
            {
                log("Starting over without the warm test host.");
                return await RunAsync(options with { WarmTestHost = false, MethodCopies = false }, timeout, log, cancellation);
            }
            if (!session.RetryWithFreshExecution && session.ReusedOutcomesStillValid(cancellation))
            {
                if (compilerStopped)
                    session.Save(report, cancellation);
                return session.Complete(report);
            }

            log("Outcome inputs changed during execution. Retrying with fresh execution.");
            await using var retry = new EvaluationSession(options with { OutcomeCache = null, Switched = false, SwitchedTestAssembly = null, ReplayCompiler = false, SeparateRestore = false, StandaloneReplay = false, ReplayBeforeBaselineTest = false, SwitchedWorkers = 1, DirectBaseline = false, DirectSwitchedTests = false, WarmTestHost = false, SplitBuild = false, ExtraTestThread = false, ReuseProjectBuild = false, UseProjectCompilerServer = false, SkipOriginalAnalyzers = false, ProjectArtifacts = null }, timeout, cancellation);
            var repeated = retry.Complete(await RunEngineAsync(binary, retry, log, cancellation));
            return options.ExtraTestThread
                ? repeated with { TestThreads = new TestThreads("default", Reason: "The run was repeated with fresh execution.") } : repeated;
        }
        finally
        {
            directory?.Delete(recursive: true);
        }
    }

    // Distribution builds of .NET report their own identifier, such as ubuntu.25.10-x64.
    internal static string PortableRid(string runtimeIdentifier)
    {
        var system = OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsMacOS() ? "osx"
            : runtimeIdentifier.StartsWith("alpine", StringComparison.Ordinal) ||
              runtimeIdentifier.Contains("musl", StringComparison.Ordinal) ? "linux-musl"
            : "linux";
        return $"{system}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";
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
                    case EvaluateSwitchedBatch batch when session.SwitchedWorkers == 2 &&
                        batch.Ids is { Length: 2 } && batch.Ids.All(id => id is { Length: 64 }) &&
                        batch.Ids[0] != batch.Ids[1]:
                        log("Switched batch: 2.");
                        var results = await Task.WhenAll(batch.Ids.Select(id => session.EvaluateSwitchedAsync(id, cancellation)));
                        for (var index = 0; index < results.Length; index++)
                            RecordSwitched(batch.Ids[index], results[index]);
                        await ReplyAsync(results);
                        break;
                    case EvaluateSwitched evaluation when evaluation.Id is { Length: 64 }:
                        var switched = await session.EvaluateSwitchedAsync(evaluation.Id, cancellation);
                        RecordSwitched(evaluation.Id, switched);
                        await ReplyAsync(switched);
                        break;
                    // Mutants that will probably be evaluated, so that they can be compiled together.
                    case Announce mutant when mutant.Id is { Length: 64 } &&
                        (uint)mutant.Index < (uint)sourceCount && mutant.MutatedSource is not null:
                        await session.AnnounceMutantAsync(mutant.Id, mutant.Index, mutant.MutatedSource, cancellation);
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
                        var result = await session.EvaluateMutantAsync(evaluation.Id,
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
