using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Rmut.Cli;

internal sealed record SourceFile(string Path, string Content, bool Selected);
internal sealed record SourceList(RunResult Result, IReadOnlyList<SourceFile> Paths, string? Selector, bool StrykerDiscovery, string? BlockProbeSelector, bool IgnoreBlocks, bool StrykerCompatibility, int SwitchedWorkers);
internal sealed record InstrumentedFile(int Index, string Content);
internal enum SwitchedBuild { Unavailable, Clean, Incremental, IncrementalWithDirectConsole }
internal sealed record SwitchedPreparation(SwitchedBuild Build, RunResult? FirstResult = null);

internal sealed class EvaluationSession : IAsyncDisposable
{
    private readonly string project;
    private Workspace? outcomeInputs;
    private readonly HashSet<string>? changedSources;
    public OutcomeCache? OutcomeCache { get; private set; }
    private readonly string testProject;
    private readonly string root;
    private readonly string? switchedTestAssembly;
    private readonly Workspace baselineWorkspace;
    private readonly TimeSpan timeout;
    private readonly bool reuseBaselineBuild;
    private readonly bool useCompilerServer;
    private readonly BaselineBuildMode baselineBuild;
    private CompilerServer? compilerServer;
    private readonly bool replayCompiler;
    private CompilerReplay? compilerReplay;
    private string? replaySetupRejection;
    public string? CompilerReplayRejection => compilerReplay?.Rejection ?? replaySetupRejection;
    private Workspace? baselineBuildSnapshot;
    private FreshBuildSnapshot? freshBuildSnapshot;
    private FreshBuildSnapshot? baselineSeed;
    private CompilerServer? seedServer;
    private CompilerReplay.FreshCompilation? switchedPlan;
    private CompilerReplay.Evaluation? seedEvaluation;
    internal bool ReusedClassificationSeed { get; private set; }
    private bool initializeFreshBuild;
    private readonly bool useFreshCompilerServer;
    private CompilerServer? freshCompilerServer;
    public string? CompilerClientFailure => freshCompilerServer?.ClientFailure;
    public string? FreshCompilerPipe => freshCompilerServer is { LocalHost: false } server ? server.PipeName : null;
    public int IncrementalRejections => freshCompilerServer?.IncrementalRejections ?? 0;
    public int IncrementalEmissions => freshCompilerServer?.IncrementalEmissions ?? 0;
    public int CompilerAudits => freshCompilerServer?.AuditedResponses ?? 0;
    public double CompilerAuditSeconds => freshCompilerServer?.AuditSeconds ?? 0;
    public int LocalCompilerResponses => freshCompilerServer is { LocalHost: true } server ? server.ClientResponses - server.IncrementalEmissions - server.IncrementalRejections : 0;
    // Separate successful compilation from any subsequent testhost failure.
    public bool LastEditBuilt { get; private set; }
    public string? FreshBuildDiagnostic { get; private set; }
    private readonly Dictionary<string, (int Count, TimeSpan Elapsed)> phaseTimings = new(StringComparer.Ordinal);

    public void RecordPhase(string phase, long started, int count = 1)
    {
        if (changedSources is null)
            return;

        var prior = phaseTimings.GetValueOrDefault(phase);
        phaseTimings[phase] = (prior.Count + count, prior.Elapsed + Stopwatch.GetElapsedTime(started));
    }

    private IEnumerable<string> baselineTasks = [];

    internal static IEnumerable<string> BaselineTasks(string output)
    {
        // MSBuild includes nested tasks and targets. Only report leaf task totals.
        var tasks = false;
        foreach (var line in output.Split('\n'))
        {
            if (line.Trim() == "Task Performance Summary:")
            {
                tasks = true;
                continue;
            }
            if (!tasks) continue;
            if (string.IsNullOrWhiteSpace(line)) yield break;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts is [var ms, "ms", "Csc" or "RestoreTask" or "PackTask" or "ResolveAssemblyReference" or "Copy", var calls, "calls"]
                && uint.TryParse(ms, out _) && uint.TryParse(calls, out var count) && count > 0)
                yield return $"Baseline task {parts[2]}: {calls} calls, {ms} ms.";
        }
    }

    public IEnumerable<string> PhaseTimings => phaseTimings.Select(entry =>
        FormattableString.Invariant($"Incremental phase {entry.Key}: {entry.Value.Count} calls, {entry.Value.Elapsed.TotalSeconds:F3} elapsed seconds."))
        .Concat(baselineTasks)
        .Concat(freshCompilerServer?.EmissionMetrics() ?? []);

    private readonly List<string> originals = [];
    private readonly string? selector;
    private readonly bool strykerDiscovery;
    private readonly string? blockProbeSelector;
    private bool initializeBlockProbeCompiler;
    private CompilerServer? blockProbeCompiler;
    private byte[]? blockProbeInputs;
    public string? BaselineCompilerPipe => compilerServer?.PipeName;
    public string? BlockProbeCompilerPipe => blockProbeCompiler?.PipeName;
    private readonly bool ignoreBlocks;
    private readonly bool strykerCompatibility;
    private Workspace? switchedWorkspace;
    private string? productionAssemblyName;
    private sealed record VSTestConsole(string Path, IReadOnlyDictionary<string, string> Environment);
    private VSTestConsole? vstestConsole;
    private readonly bool useXunit29;
    private Xunit29Launcher? baselineSuite;
    internal int DirectBaselineTests { get; private set; }
    private Xunit29Launcher? switchedSuite;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> xunitRuns = new();
    public IEnumerable<string> XunitRuns => xunitRuns;

    public List<string> SwitchedPreparationDiagnostics { get; } = [];
    public int SwitchedWorkers { get; }
    public bool UsedCompilerReplay { get; private set; }
    public bool UsedCapturedDiscovery { get; private set; }
    public string? CapturedDiscoveryRejection { get; private set; }
    public BaselineBuildMode? UsedBaselineBuildMode { get; private set; }

    public EvaluationSession(RunOptions options, TimeSpan timeout, CancellationToken cancellation)
    {
        useXunit29 = options.Xunit29;
        project = ResolveProject(options.Project);
        testProject = ResolveProject(options.TestProject);
        root = Workspace.FindRoot(project, testProject);
        if (options.SwitchedTestAssembly is { } relativeAssembly)
        {
            var testDirectory = Path.GetDirectoryName(testProject)!;
            switchedTestAssembly = Path.GetFullPath(relativeAssembly, testDirectory);
            if (Path.IsPathRooted(relativeAssembly) || !Workspace.Contains(testDirectory, switchedTestAssembly))
                throw new IOException("The switched test assembly must be relative to and inside the test project directory.");
        }
        if (options.ChangedSourceList is { } sourceList)
        {
            var paths = JsonSerializer.Deserialize<string[]>(File.ReadAllBytes(sourceList));
            if (paths is not { Length: > 0 } || paths.Any(path => string.IsNullOrWhiteSpace(path)))
                throw new IOException("The changed source list must contain production source paths.");
            changedSources = paths.ToHashSet(StringComparer.Ordinal);
        }
        // Only fresh project results can enter this cache. Switching to the
        // isolated host must not itself invalidate the incremental seed.
        OutcomeCache = OutcomeCache.Open(options.OutcomeCache, root, project, testProject,
            JsonSerializer.Serialize(options with { Json = null, OutcomeCache = null, ChangedSourceList = null, Xunit29 = false }));
        baselineWorkspace = new Workspace(root, cancellation);
        this.timeout = timeout;
        strykerDiscovery = options.StrykerDiscovery;
        initializeBlockProbeCompiler = options.UseBlockProbeCompilerServer;
        ignoreBlocks = options.IgnoreBlocks;
        strykerCompatibility = options.StrykerCompatibility;
        blockProbeSelector = options.ProbeBlocks ? $"RMUT_BLOCK_{Guid.NewGuid():N}" : null;
        reuseBaselineBuild = options.ReuseBaselineBuild;
        initializeFreshBuild = options.ReuseFreshBuild;
        useFreshCompilerServer = options.UseFreshCompilerServer;
        useCompilerServer = options.UseCompilerServer;
        replayCompiler = options.ReplayCompiler;
        baselineBuild = options.BaselineBuild;
        SwitchedWorkers = options.SwitchedWorkers;
        selector = options.Switched ? $"RMUT_MUTANT_{Guid.NewGuid():N}" : null;
    }

    private bool stagedClientUsed;
    internal int SharedClientResponses { get; private set; }
    internal bool VerifiedWarningPlans { get; private set; }

    public async Task<RunResult> BaselineAsync(CancellationToken cancellation)
    {
        var setupStarted = Stopwatch.GetTimestamp();
        var privateProject = baselineWorkspace.Map(testProject);
        if (OutcomeCache is not null)
            outcomeInputs = new Workspace(baselineWorkspace.Root, cancellation);
        if (useCompilerServer && !HasWorkspaceSdkOverride(privateProject, baselineWorkspace.Root))
            compilerServer = await CompilerServer.TryCreateAsync(Path.GetDirectoryName(privateProject)!,
                timeout, cancellation);
        if (replayCompiler && compilerServer is not null && switchedTestAssembly is not null)
            compilerReplay = CompilerReplay.TryCreate(baselineWorkspace.Map(project), privateProject,
                baselineWorkspace.Map(switchedTestAssembly), compilerServer, out replaySetupRejection);
        if (replayCompiler && compilerServer is null)
            replaySetupRejection = "The private compiler server is unavailable for this workspace.";
        using var seedCapture = TryCaptureBaseline(privateProject);
        RecordPhase("baseline setup", setupStarted);
        var buildStarted = Stopwatch.GetTimestamp();
        var build = await BuildAsync(privateProject, cancellation, server: compilerServer,
            rejectFrameworkTypeConflicts: seedCapture is not null, compactPhase: "baseline",
            mode: compilerServer is null ? BaselineBuildMode.Default : baselineBuild, capture: compilerReplay ?? seedCapture);
        if (build.Outcome == Outcome.Passed && seedCapture is { TrimWarnings: true })
        {
            VerifiedWarningPlans = seedCapture.VerifyWarningPlans(compilerServer!);
            if (!VerifiedWarningPlans)
                build = new RunResult(Outcome.BuildFailed, "Private baseline analyzer plans could not be verified.");
        }
        RecordPhase("baseline build", buildStarted);
        if (build.Outcome == Outcome.Passed && compilerServer is not null)
            UsedBaselineBuildMode = baselineBuild;
        if (build.Outcome != Outcome.Passed && compilerServer is not null)
        {
            await StopCompilerServerAsync();
            using var clean = new Workspace(root, cancellation);
            baselineWorkspace.RestoreSnapshot(clean);
            build = await BuildAsync(privateProject, cancellation);
        }
        if (build.Outcome != Outcome.Passed)
            return build;

        var snapshotStarted = Stopwatch.GetTimestamp();
        if (reuseBaselineBuild)
        {
            try
            {
                baselineBuildSnapshot = new Workspace(baselineWorkspace.Root, cancellation, includeBuildOutputs: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The original baseline can still run, and preparation can use a clean workspace.
            }
        }

        if (baselineBuildSnapshot is null)
            await StopCompilerServerAsync();
        else if (seedCapture is not null && compilerServer is not null)
            await SaveBaselineSeedAsync(seedCapture, compilerServer, cancellation);

        RecordPhase("baseline snapshot", snapshotStarted);
        OutcomeCache? speculative = null;
        CompilerReplay.Evaluation? speculativeInputs = null;
        var testStarted = Stopwatch.GetTimestamp();
        var memoryTrial = Environment.GetEnvironmentVariable("RMUT_MEMORY_EDITS") == "1";
        if (memoryTrial && useXunit29 && seedCapture is not null && baselineSeed is not null &&
            compilerServer is not null && OutcomeCache?.SeedInventory is { Length: 64 } hash &&
            await ReadSeedEvaluationAsync(seedCapture, compilerServer, cancellation) is { } evaluated)
        {
            var discovery = evaluated.Discovery;
            ConfigureSwitchedLaunch(baselineWorkspace.Map(project), baselineWorkspace.Root,
                discovery.Target, discovery.Sdk, discovery.Host, discovery.Rid);
            if (vstestConsole is not null)
            {
                try
                {
                    using var attempt = new Workspace(baselineWorkspace.Root, cancellation, includeBuildOutputs: true);
                    var assembly = attempt.Map(evaluated.Test);
                    if (changedSources is { Count: 1 } && outcomeInputs is not null &&
                        Environment.GetEnvironmentVariable("RMUT_OVERLAP_AUDIT") == "1" &&
                        Environment.GetEnvironmentVariable("RMUT_CLASSIFICATION_AUDIT") == "1")
                    {
                        // Only the copied test workspace is writable by the direct launcher.
                        // Join both tasks before disposing it or attempting project fallback.
                        speculative = OutcomeCache.IndependentLoad();
                        speculativeInputs = evaluated;
                        var started = Stopwatch.GetTimestamp();
                        var tests = Xunit29Launcher.TryBaselineAsync(assembly, hash, timeout, cancellation);
                        var audit = Task.Run(() => speculative.LoadAsync(outcomeInputs.Root, baselineWorkspace.Root,
                            privateProject, baselineWorkspace.Map(project), evaluated.Test, timeout, cancellation,
                            evaluated, rejectChangedInputs: true, auditChanges: changedSources), cancellation);
                        await Task.WhenAll(tests, audit);
                        RecordPhase("concurrent tests and audit", started);
                        baselineSuite = await tests;
                    }
                    else
                        baselineSuite = await Xunit29Launcher.TryBaselineAsync(assembly, hash, timeout, cancellation);
                    DirectBaselineTests = baselineSuite?.Count ?? 0;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The untouched project workspace remains available for VSTest.
                    baselineSuite = null;
                    DirectBaselineTests = 0;
                }
            }
        }
        var collectInventory = useXunit29 || (memoryTrial && OutcomeCache is not null && changedSources is null);
        var baseline = DirectBaselineTests > 0 ? new RunResult(Outcome.Passed) :
            await TestAsync(privateProject, cancellation, inventory: collectInventory ? suite => baselineSuite = suite : null);
        RecordPhase("baseline tests", testStarted);
        var cacheStarted = Stopwatch.GetTimestamp();
        if (baseline.Outcome == Outcome.Passed && OutcomeCache is not null && outcomeInputs is not null)
        {
            if (memoryTrial && changedSources is null)
                OutcomeCache.ProjectInventory = baselineSuite?.InventoryHash;
            if (seedCapture is not null && baselineSeed is not null && compilerServer is not null)
                seedEvaluation = await ReadSeedEvaluationAsync(seedCapture, compilerServer, cancellation);
            if (DirectBaselineTests > 0 && speculative is { AuditInputsMatched: true, RejectedBeforeDependencies: true }
                && seedEvaluation is { } current && speculativeInputs is { } prior &&
                SameEvaluation(prior, current))
            {
                OutcomeCache = speculative;
                RecordPhase("accepted concurrent audit", cacheStarted);
            }
            else
                await OutcomeCache.LoadAsync(outcomeInputs.Root, baselineWorkspace.Root, privateProject,
                    baselineWorkspace.Map(project), switchedTestAssembly is null ? null : baselineWorkspace.Map(switchedTestAssembly),
                    timeout, cancellation, seedEvaluation,
                    rejectChangedInputs: seedEvaluation is not null && changedSources is not null &&
                        Environment.GetEnvironmentVariable("RMUT_MEMORY_EDITS") == "1",
                    auditChanges: Environment.GetEnvironmentVariable("RMUT_CLASSIFICATION_AUDIT") == "1"
                        ? changedSources ?? new HashSet<string>() : null);
        }
        RecordPhase("baseline cache", cacheStarted);
        return baseline;
    }

    internal static bool SameEvaluation(CompilerReplay.Evaluation prior, CompilerReplay.Evaluation current) =>
        prior.Discovery.Sources.SequenceEqual(current.Discovery.Sources, StringComparer.Ordinal) &&
        prior == (current with { Discovery = current.Discovery with { Sources = prior.Discovery.Sources } });

    public async Task<SourceList> DiscoverAsync(CancellationToken cancellation)
    {
        var (result, paths) = await DiscoverSourcesAsync(
            baselineWorkspace.Map(project), baselineWorkspace.Root, cancellation);
        var files = new List<SourceFile>();
        originals.Clear();
        foreach (var source in paths)
        {
            cancellation.ThrowIfCancellationRequested();
            var relativePath = Path.GetRelativePath(baselineWorkspace.Root, source);
            var originalPath = Path.Combine(root, relativePath);
            if (!File.Exists(originalPath))
                continue;

            var displayPath = relativePath.Replace(Path.DirectorySeparatorChar, '/');
            var content = await File.ReadAllTextAsync(originalPath, cancellation);
            originals.Add(originalPath);
            files.Add(new SourceFile(displayPath, content, changedSources?.Contains(displayPath) ?? true));
        }

        if (changedSources is not null && files.Count(file => file.Selected) != changedSources.Count)
            throw new IOException("The changed source list contains paths outside the production compilation.");

        return new SourceList(result, files, selector, strykerDiscovery, blockProbeSelector, ignoreBlocks, strykerCompatibility, SwitchedWorkers);
    }

    public async Task<RunResult> CompileBlockProbeAsync(int index, string content, CancellationToken cancellation)
    {
        try
        {
            if (initializeBlockProbeCompiler)
            {
                initializeBlockProbeCompiler = false;
                await InitializeBlockProbeCompilerAsync(cancellation);
            }

            if (blockProbeCompiler is not null && useFreshCompilerServer)
            {
                await InitializeFreshSnapshotAsync(true, cancellation, forProbe: true);
                if (freshBuildSnapshot is { ProbeValidated: true, Compilation: not null } snapshot)
                {
                    var classification = await TryFreshBuildAsync(snapshot, index, content, cancellation,
                        compileOnly: true, forProbe: true);
                    if (classification is not null)
                        return classification;
                }
            }

            using var workspace = new Workspace(root, cancellation);
            var privateTest = workspace.Map(testProject);
            var guardedCompiler = CanUseBlockProbeCompiler(workspace, privateTest, cancellation);
            await File.WriteAllTextAsync(workspace.Map(originals[index]), content, cancellation);
            if (guardedCompiler is { } server)
            {
                try
                {
                    var build = await BuildAsync(privateTest, cancellation, rejectFrameworkTypeConflicts: true, server: server);
                    if (build.Outcome == Outcome.Passed || IsCompilerRejection(build))
                        return build;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
                {
                    // Retry below in a clean workspace.
                }

                // Do not reuse the output of a build whose classification is uncertain.
                using var clean = new Workspace(root, cancellation);
                await File.WriteAllTextAsync(clean.Map(originals[index]), content, cancellation);
                return await BuildAsync(clean.Map(testProject), cancellation, rejectFrameworkTypeConflicts: true);
            }

            return await BuildAsync(privateTest, cancellation, rejectFrameworkTypeConflicts: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return new RunResult(Outcome.RunnerError, ex.Message);
        }
    }

    private CompilerServer? CanUseBlockProbeCompiler(Workspace workspace, string privateTest, CancellationToken cancellation)
    {
        try
        {
            return blockProbeCompiler is { } server && blockProbeInputs is { } inputs &&
                inputs.AsSpan().SequenceEqual(FreshBuildSnapshot.Fingerprint(root, cancellation)) &&
                FreshBuildSnapshot.UnsupportedInputs(workspace.Root, workspace.Map(project), privateTest) is null &&
                !server.HasSdkCommonTargetsHook() && server.FindSdkEnvironmentOverride() is null
                ? server : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception
            or XmlException or ArgumentException)
        {
            return null;
        }
    }

    private async Task InitializeBlockProbeCompilerAsync(CancellationToken cancellation)
    {
        try
        {
            if (FreshBuildSnapshot.UnsupportedInputs(root, project, testProject) is not null)
                return;

            var sdk = await CompilerServer.TryCreateAsync(Path.GetDirectoryName(baselineWorkspace.Map(testProject))!,
                timeout, cancellation);
            if (sdk is null || sdk.HasSdkCommonTargetsHook() || sdk.FindSdkEnvironmentOverride() is not null)
                return;

            blockProbeInputs = FreshBuildSnapshot.Fingerprint(root, cancellation);
            if (changedSources is not null && useFreshCompilerServer && compilerServer is { } warm &&
                outcomeInputs is { } inputs && warm.CanReuseForProbes(sdk, blockProbeInputs, inputs.Root, cancellation))
            {
                // Transfer ownership only. Every probe still compiles in its own restored workspace.
                blockProbeCompiler = warm;
                compilerServer = null;
            }
            else
                blockProbeCompiler = sdk;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception
            or XmlException or ArgumentException)
        {
            // The ordinary probe uses the build inputs as authored.
        }
    }

    private static bool IsCompilerRejection(RunResult build)
    {
        if (build.Outcome != Outcome.BuildFailed || build.Details is not { } details)
            return false;
        var errors = details.Split('\n').Where(line => line.StartsWith("error ", StringComparison.Ordinal)
            || line.Contains(": error ", StringComparison.Ordinal)).ToArray();
        return errors.Length > 0 && errors.All(line =>
            System.Text.RegularExpressions.Regex.IsMatch(line, @"(?:^|:\s+)error CS\d+:"));
    }

    public async Task<RunResult> EvaluateMutantAsync(int index, string mutatedSource, CancellationToken cancellation,
        bool compileOnly = false, bool checkDownstream = false)
    {
        cancellation.ThrowIfCancellationRequested();
        try
        {
            LastEditBuilt = false;
            FreshBuildDiagnostic = null;
            await InitializeFreshSnapshotAsync(compileOnly || changedSources is not null, cancellation);
            if (freshBuildSnapshot is { } snapshot)
            {
                var reused = await TryFreshBuildAsync(snapshot, index, mutatedSource, cancellation, compileOnly,
                    checkDownstream: checkDownstream);
                if (reused is not null)
                    return reused;
            }

            using var workspace = new Workspace(root, cancellation);
            await File.WriteAllTextAsync(workspace.Map(originals[index]), mutatedSource, cancellation);
            var cleanStarted = Stopwatch.GetTimestamp();
            var clean = compileOnly ? await BuildAsync(workspace.Map(testProject), cancellation)
                : await EvaluateAsync(workspace.Map(testProject), cancellation);
            RecordPhase(compileOnly ? "clean classification" : "clean selected evaluation", cleanStarted);
            return clean;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return new RunResult(Outcome.RunnerError, ex.Message);
        }
    }

    private CompilerReplay? TryCaptureBaseline(string privateTest)
    {
        if (Environment.GetEnvironmentVariable("RMUT_BASELINE_CLASSIFICATION") != "1" ||
            compilerReplay is not null || compilerServer is null || !reuseBaselineBuild ||
            changedSources is null || outcomeInputs is null || !initializeFreshBuild ||
            !initializeBlockProbeCompiler || !useFreshCompilerServer || !useXunit29)
            return null;
        try
        {
            var production = baselineWorkspace.Map(project);
            if (production.IndexOfAny([';', '\'', '$', '%']) >= 0 || privateTest.IndexOfAny([';', '\'', '$', '%']) >= 0 ||
                compilerServer.HasSdkCommonTargetsHook() || compilerServer.FindSdkEnvironmentOverride() is not null ||
                FreshBuildSnapshot.UnsupportedInputs(root, project, testProject) is not null ||
                FreshBuildSnapshot.UnsupportedInputs(baselineWorkspace.Root, production, privateTest) is not null)
                return null;
            return CompilerReplay.CaptureFreshBuild(production, privateTest,
                trimWarnings: changedSources.Count == 1 && OutcomeCache?.SeedInventory is { Length: 64 } &&
                    Environment.GetEnvironmentVariable("RMUT_STAGE_SELECTED") == "1" &&
                    Environment.GetEnvironmentVariable("RMUT_TRIM_BASELINE_WARNINGS") == "1");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
        {
            return null;
        }
    }

    private async Task SaveBaselineSeedAsync(CompilerReplay capture, CompilerServer server, CancellationToken cancellation)
    {
        try
        {
            var fingerprint = FreshBuildSnapshot.Fingerprint(outcomeInputs!.Root, cancellation);
            var production = baselineWorkspace.Map(project);
            var tests = baselineWorkspace.Map(testProject);
            if (!fingerprint.AsSpan().SequenceEqual(FreshBuildSnapshot.Fingerprint(baselineWorkspace.Root, cancellation)) ||
                capture.ReadFreshOutputs() is not { } paths ||
                !Workspace.Contains(Path.Combine(Path.GetDirectoryName(production)!, "obj"), paths.Intermediate) ||
                !Workspace.Contains(baselineWorkspace.Root, paths.Target) || !File.Exists(paths.Intermediate))
                return;
            var copy = Path.Combine(paths.Target, Path.GetFileName(paths.Intermediate));
            if (!File.Exists(copy) || !File.ReadAllBytes(copy).AsSpan().SequenceEqual(File.ReadAllBytes(paths.Intermediate)))
                return;
            var compilation = await capture.ReadFreshCompilationAsync(server, paths.Intermediate, cancellation);
            if (compilation?.Downstream is null)
                return;
            var dependencies = FreshBuildSnapshot.CaptureDependencies(production, tests);
            var packages = FreshBuildSnapshot.CapturePackageFiles(dependencies);
            var plan = ClassificationAnalyzers.Select(compilation.Directory, compilation.Arguments, server.IsSdkAnalyzer);
            if (plan.Length == compilation.Arguments.Length)
                return;
            var original = new Workspace(baselineWorkspace.Root, cancellation, includeBuildOutputs: true);
            seedServer = server;
            // Revalidate the full plan before any experimental switched omission.
            switchedPlan = compilation;
            baselineSeed = new FreshBuildSnapshot(baselineWorkspace, original, fingerprint, paths.Intermediate,
                copy, dependencies, packages)
            {
                Compilation = compilation with { Arguments = plan },
                ProbeValidated = true
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or
            JsonException or ArgumentException or KeyNotFoundException)
        {
            // Missing capture data leaves the normal independent seed build in place.
        }
    }

    private async Task<CompilerReplay.Evaluation?> ReadSeedEvaluationAsync(CompilerReplay capture,
        CompilerServer server, CancellationToken cancellation)
    {
        try
        {
            if (baselineSeed is not { } seed || !seed.DependenciesMatch() || !seed.PackageFilesMatch() ||
                !FreshBuildSnapshot.Fingerprint(outcomeInputs!.Root, cancellation).AsSpan()
                    .SequenceEqual(FreshBuildSnapshot.Fingerprint(baselineWorkspace.Root, cancellation)) ||
                await capture.ReadBaselineEvaluationAsync(server, baselineWorkspace.Root, cancellation) is not { } evaluation ||
                switchedTestAssembly is null || evaluation.Test != baselineWorkspace.Map(switchedTestAssembly))
                return null;
            return evaluation;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
        {
            return null;
        }
    }

    private bool TryUseBaselineSeed(CancellationToken cancellation)
    {
        if (baselineSeed is not { } seed || switchedWorkspace != baselineWorkspace ||
            switchedSuite is null || blockProbeCompiler is null || blockProbeCompiler != seedServer || blockProbeInputs is null)
            return false;
        try
        {
            if (!seed.PackageFilesMatch() || !seed.DependenciesMatch() ||
                !blockProbeInputs.AsSpan().SequenceEqual(FreshBuildSnapshot.Fingerprint(outcomeInputs!.Root, cancellation)) ||
                !blockProbeInputs.AsSpan().SequenceEqual(FreshBuildSnapshot.Fingerprint(root, cancellation)))
                return false;
            // Reset restores the pre-test build at its original absolute paths.
            // Keep the validated switched outputs independent of every reset.
            switchedWorkspace = baselineWorkspace.ForkBuild(cancellation);
            freshBuildSnapshot = seed;
            baselineSeed = null;
            freshCompilerServer = blockProbeCompiler;
            ReusedClassificationSeed = UsedCapturedFreshOutputs = OmittedWarningAnalyzer = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task InitializeFreshSnapshotAsync(bool captureCompileOnly, CancellationToken cancellation,
        bool forProbe = false)
    {
        if (!initializeFreshBuild)
            return;

        initializeFreshBuild = false;
        var started = Stopwatch.GetTimestamp();
        // An entirely cached probe set leaves the first isolated edit
        // responsible for moving the validated baseline into the fresh workspace.
        if (captureCompileOnly && (forProbe || (changedSources is not null &&
            Environment.GetEnvironmentVariable("RMUT_TRUST_PROBES") == "1")) && TryUseBaselineSeed(cancellation))
        {
            RecordPhase("baseline seed reuse", started);
            if (Environment.GetEnvironmentVariable("RMUT_LOCAL_COMPILER") == "1")
                await freshCompilerServer!.TryUseLocalHostAsync();
            return;
        }
        freshBuildSnapshot = await SeedFreshBuildAsync(captureCompileOnly, cancellation, forProbe);
        RecordPhase("snapshot seed", started);
    }

    private async Task<FreshBuildSnapshot?> SeedFreshBuildAsync(bool captureCompileOnly, CancellationToken cancellation,
        bool forProbe)
    {
        Workspace? workspace = null;
        try
        {
            if (FreshBuildSnapshot.UnsupportedInputs(root, project, testProject) is { } rejection)
            {
                FreshBuildDiagnostic = $"Fresh incremental build skipped: {rejection}";
                return null;
            }

            FreshBuildDiagnostic = "Fresh incremental build skipped: unable to validate the build snapshot.";
            var fingerprint = FreshBuildSnapshot.Fingerprint(root, cancellation);
            workspace = new Workspace(root, cancellation);
            if (!fingerprint.AsSpan().SequenceEqual(FreshBuildSnapshot.Fingerprint(workspace.Root, cancellation)))
                return null;
            var privateProject = workspace.Map(project);
            var privateTest = workspace.Map(testProject);
            if (FreshBuildSnapshot.UnsupportedInputs(workspace.Root, privateProject, privateTest) is { } privateRejection)
            {
                FreshBuildDiagnostic = $"Fresh incremental build skipped: {privateRejection}";
                return null;
            }

            // Resolve the installed SDK without launching a compiler server.
            var sdk = await CompilerServer.TryCreateAsync(Path.GetDirectoryName(privateTest)!, timeout, cancellation);
            if (sdk is null || sdk.HasSdkCommonTargetsHook() || sdk.FindSdkEnvironmentOverride() is not null)
            {
                FreshBuildDiagnostic = "Fresh incremental build skipped: unverified SDK paths or hooks.";
                return null;
            }
            char[] unsafePropertyCharacters = [';', '\'', '$', '%'];
            using var capture = captureCompileOnly && useFreshCompilerServer &&
                privateProject.IndexOfAny(unsafePropertyCharacters) < 0 && privateTest.IndexOfAny(unsafePropertyCharacters) < 0
                ? CompilerReplay.CaptureFreshBuild(privateProject, privateTest) : null;
            var sharedProbe = blockProbeCompiler is { } probe && probe.UsesSameSdk(sdk) &&
                blockProbeInputs is { } inputs && fingerprint.AsSpan().SequenceEqual(inputs) ? probe : null;
            var build = await BuildAsync(privateTest, cancellation, capture: capture,
                server: capture is null ? null : sharedProbe,
                rejectFrameworkTypeConflicts: forProbe);
            var capturedBuildPassed = build.Outcome == Outcome.Passed;
            if (build.Outcome != Outcome.Passed && capture is not null)
            {
                workspace.Dispose();
                workspace = new Workspace(root, cancellation);
                privateProject = workspace.Map(project);
                privateTest = workspace.Map(testProject);
                build = await BuildAsync(privateTest, cancellation);
            }
            if (build.Outcome != Outcome.Passed ||
                !fingerprint.AsSpan().SequenceEqual(FreshBuildSnapshot.Fingerprint(workspace.Root, cancellation)))
                return null;
            var captured = capturedBuildPassed ? capture?.ReadFreshOutputs() : null;
            var outputs = captured ?? await QueryFreshOutputsAsync(privateProject, privateTest, cancellation);
            if (outputs is not { } paths ||
                !Workspace.Contains(Path.Combine(Path.GetDirectoryName(privateProject)!, "obj"), paths.Intermediate) ||
                !File.Exists(paths.Intermediate) || !Workspace.Contains(workspace.Root, paths.Target))
                return null;
            var (intermediate, target) = paths;
            var testProductionAssembly = Path.Combine(target, Path.GetFileName(intermediate));
            if (!File.Exists(testProductionAssembly))
                return null;

            var dependencies = FreshBuildSnapshot.CaptureDependencies(privateProject, privateTest);
            var packageFiles = useFreshCompilerServer ? FreshBuildSnapshot.CapturePackageFiles(dependencies) : [];
            var compilation = capture is null || !capturedBuildPassed ? null :
                await capture.ReadFreshCompilationAsync(sdk, intermediate, cancellation);
            if (changedSources is not null && compilation is not null)
            {
                var selected = ClassificationAnalyzers.Select(compilation.Directory, compilation.Arguments, sdk.IsSdkAnalyzer);
                if (selected.Length != compilation.Arguments.Length)
                {
                    compilation = compilation with { Arguments = selected };
                    OmittedWarningAnalyzer = true;
                }
            }
            var snapshot = new Workspace(workspace.Root, cancellation, includeBuildOutputs: true);
            var result = new FreshBuildSnapshot(workspace, snapshot, fingerprint, intermediate, testProductionAssembly,
                dependencies, packageFiles) { Compilation = compilation, ProbeValidated = forProbe && compilation is not null };
            if (useFreshCompilerServer)
                freshCompilerServer = sharedProbe ?? sdk;
            UsedCapturedFreshOutputs = captured is not null;
            workspace = null;
            FreshBuildDiagnostic = null;
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception
            or XmlException or JsonException or ArgumentException or KeyNotFoundException)
        {
            FreshBuildDiagnostic = $"Fresh incremental build skipped: {ex.Message}";
            return null;
        }
        finally
        {
            workspace?.Dispose();
        }
    }

    public bool OmittedWarningAnalyzer { get; private set; }
    public bool UsedCapturedFreshOutputs { get; private set; }

    private async Task<(string Intermediate, string Target)?> QueryFreshOutputsAsync(
        string privateProject, string privateTest, CancellationToken cancellation)
    {
        var query = await DotnetProcess.RunAsync(Path.GetDirectoryName(privateProject)!, timeout, cancellation,
            "msbuild", privateProject, "-nologo", "-getItem:IntermediateAssembly");
        if (query.ExitCode != 0)
            return null;

        using var document = JsonDocument.Parse(query.Output);
        var entries = document.RootElement.GetProperty("Items").GetProperty("IntermediateAssembly");
        if (entries.GetArrayLength() != 1 || entries[0].GetProperty("FullPath").GetString() is not { } intermediate ||
            !Path.IsPathFullyQualified(intermediate))
            return null;

        var targetQuery = await DotnetProcess.RunAsync(Path.GetDirectoryName(privateTest)!, timeout, cancellation,
            "msbuild", privateTest, "-nologo", "-getProperty:TargetDir");
        var target = targetQuery.Output.Trim();
        return targetQuery.ExitCode == 0 && Path.IsPathFullyQualified(target) ? (intermediate, target) : null;
    }

    private async Task<RunResult?> TryFreshBuildAsync(FreshBuildSnapshot snapshot, int index, string mutatedSource,
        CancellationToken cancellation, bool compileOnly, bool forProbe = false, bool checkDownstream = false)
    {
        try
        {
            var workspace = snapshot.Workspace;
            var privateProject = workspace.Map(project);
            var privateTest = workspace.Map(testProject);
            var compiler = freshCompilerServer;
            var resetStarted = Stopwatch.GetTimestamp();
            FreshBuildSnapshot.MemoryPlan? memoryPlan = compileOnly && !checkDownstream && compiler?.SupportsMemoryEdits == true &&
                snapshot.Compilation is not null
                ? forProbe ? FreshBuildSnapshot.MemoryPlan.Probe : FreshBuildSnapshot.MemoryPlan.Classification
                : null;
            var reset = snapshot.Reset(root, cancellation, compileOnly, memoryPlan);
            if (snapshot.UsedMemoryPlan)
                RecordPhase("retained memory plan", resetStarted);
            RecordPhase("snapshot reset", resetStarted);
            if (snapshot.UsedVerifiedReset)
                RecordPhase("verified compile reset", resetStarted);
            if (!reset)
            {
                FreshBuildDiagnostic = "Fresh incremental build skipped: authored inputs changed.";
                freshBuildSnapshot = null;
                snapshot.Dispose();
                return null;
            }

            var validationStarted = Stopwatch.GetTimestamp();
            if (!snapshot.PackageFilesMatch())
            {
                FreshBuildDiagnostic = "Fresh incremental build skipped: resolved package files changed.";
                freshBuildSnapshot = null;
                snapshot.Dispose();
                return null;
            }
            if (FreshBuildSnapshot.UnsupportedInputs(workspace.Root, privateProject, privateTest) is not null
                || compiler?.HasSdkCommonTargetsHook() == true || compiler?.FindSdkEnvironmentOverride() is not null)
            {
                FreshBuildDiagnostic = "Fresh incremental build skipped: build hooks or SDK paths changed.";
                freshBuildSnapshot = null;
                snapshot.Dispose();
                return null;
            }
            var source = workspace.Map(originals[index]);
            // Downstream verification writes files and always requires a disk reset.
            var materialize = compileOnly && checkDownstream && compiler?.SupportsMemoryEdits == true &&
                snapshot.Compilation?.Downstream is not null;
            var submitEdit = memoryPlan.HasValue || materialize;
            if (!submitEdit)
                await File.WriteAllTextAsync(source, mutatedSource, cancellation);
            // A closure-removing repair needs the downstream project if its reference changes.
            if (compileOnly && compiler is not null && snapshot.Compilation is { } compilation &&
                (!checkDownstream || compilation.Downstream is not null) && snapshot.DependenciesMatch())
            {
                RecordPhase("pre-compile validation", validationStarted);
                var replayStarted = Stopwatch.GetTimestamp();
                var responses = compiler.ClientResponses;
                var (classification, verifiedReference, reusedReference) = await compilation.ClassifyAsync(
                    compiler, source, timeout, cancellation, forProbe, checkDownstream,
                    submitEdit ? mutatedSource : null);
                if (compiler.ClientResponses > responses)
                    RecordPhase("persistent compiler client", replayStarted, compiler.ClientResponses - responses);
                validationStarted = Stopwatch.GetTimestamp();
                if (classification is not null && snapshot.DependenciesMatch() && snapshot.PackageFilesMatch())
                {
                    RecordPhase("post-compile validation", validationStarted);
                    snapshot.MarkCompilerComplete(memoryPlan);
                    if (memoryPlan.HasValue)
                        RecordPhase("in-memory classification", replayStarted);
                    else if (materialize)
                        RecordPhase("materialized classification", replayStarted);
                    if (forProbe)
                    {
                        RecordPhase("verified block probe replay", replayStarted);
                        return classification;
                    }
                    var passed = classification.Outcome == Outcome.Passed;
                    RecordPhase(passed ? "verified compiler replay" : "compiler replay rejection", replayStarted);
                    if (reusedReference)
                    {
                        RecordPhase("verified downstream reuse", replayStarted);
                        FreshBuildDiagnostic = "Fresh compile-only classification matched a previously verified changed reference.";
                        return classification;
                    }
                    if (verifiedReference is not null)
                    {
                        if (compiler.LocalHost)
                            compilation.RememberVerifiedReference(verifiedReference);
                        RecordPhase("verified downstream replay", replayStarted);
                        FreshBuildDiagnostic = "Fresh compile-only classification recompiled tests against the changed reference.";
                        return classification;
                    }
                    FreshBuildDiagnostic = passed
                        ? "Fresh compile-only classification reused the verified test reference."
                        : "Fresh compile-only classification rejected by the production compiler.";
                    return classification;
                }
                RecordPhase("compiler replay fallback", replayStarted);

                if (forProbe)
                    return null;

                // Replay can leave compiler outputs behind, including after a failure.
                resetStarted = Stopwatch.GetTimestamp();
                reset = snapshot.Reset(root, cancellation);
                RecordPhase("snapshot reset after replay", resetStarted);
                if (!reset)
                    return null;
                await File.WriteAllTextAsync(source, mutatedSource, cancellation);
            }
            else if (submitEdit)
            {
                // A failed guard must never build the unedited disk source.
                return null;
            }

            // Ambiguous probes use the original strict build in a pristine workspace.
            if (forProbe)
                return null;

            // The reset restored the validated assets and generated NuGet imports at their original paths.
            var reuseRestore = compiler is not null && snapshot.DependenciesMatch();
            var buildStarted = Stopwatch.GetTimestamp();
            var build = await BuildAsync(privateTest, cancellation, skipRestore: reuseRestore, server: compiler);
            RecordPhase(compileOnly ? "snapshot classification build" : "snapshot selected build", buildStarted);
            if (build.Outcome == Outcome.Passed && (!snapshot.DependenciesMatch() || !snapshot.PackageFilesMatch()))
            {
                FreshBuildDiagnostic = "Fresh incremental build retried clean: restored dependency inputs changed.";
                freshBuildSnapshot = null;
                snapshot.Dispose();
                return null;
            }
            if (reuseRestore && IsCompilerRejection(build) && !File.Exists(snapshot.IntermediateAssembly)
                && snapshot.DependenciesMatch() && snapshot.PackageFilesMatch())
            {
                FreshBuildDiagnostic = "Fresh incremental build rejected by the compiler.";
                return build;
            }
            // The forced production compile must reach the assembly in the test output.
            if (build.Outcome == Outcome.Passed && File.Exists(snapshot.IntermediateAssembly)
                && File.Exists(snapshot.TestProductionAssembly) && File.ReadAllBytes(snapshot.TestProductionAssembly).AsSpan()
                    .SequenceEqual(File.ReadAllBytes(snapshot.IntermediateAssembly)))
            {
                LastEditBuilt = true;
                var result = compileOnly ? build : await TestAsync(privateTest, cancellation);
                if (result.Outcome is Outcome.Passed or Outcome.TestFailed or Outcome.TimedOut)
                {
                    FreshBuildDiagnostic = $"Fresh incremental build used: {Path.GetDirectoryName(privateTest)}";
                    return result;
                }
                FreshBuildDiagnostic = $"Fresh incremental test retried clean: {result.Outcome}.";
                return null;
            }
            FreshBuildDiagnostic = $"Fresh incremental build retried clean: {build.Outcome}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            FreshBuildDiagnostic = $"Fresh incremental build retried clean: {ex.Message}";
        }

        return null;
    }

    public async Task<SwitchedPreparation> PrepareSwitchedAsync(IReadOnlyList<InstrumentedFile> files,
        string? firstMutant, CancellationToken cancellation)
    {
        if (selector is null)
            return new(SwitchedBuild.Unavailable);

        switchedSuite = null;
        if (baselineBuildSnapshot is { } snapshot)
        {
            try
            {
                // MSBuild and NuGet intermediates can contain absolute paths.
                // Restore the pre-test contents at the exact path where they were built.
                baselineWorkspace.RestoreSnapshot(snapshot);
                var (ready, firstResult) = await ValidateSwitchedBuildAsync(
                    baselineWorkspace, files, firstMutant, cancellation, skipRestore: true);
                if (ready)
                {
                    switchedWorkspace = baselineWorkspace;
                    return new(vstestConsole is null ? SwitchedBuild.Incremental : SwitchedBuild.IncrementalWithDirectConsole,
                        firstResult);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                SwitchedPreparationDiagnostics.Add($"Incremental workspace: {ex.Message}");
            }
        }

        await StopCompilerServerAsync();
        Workspace? template = null;
        try
        {
            template = new Workspace(root, cancellation);
            var (ready, firstResult) = await ValidateSwitchedBuildAsync(
                template, files, firstMutant, cancellation, skipRestore: false);
            if (!ready)
                return new(SwitchedBuild.Unavailable);

            switchedWorkspace = template;
            template = null;
            return new(SwitchedBuild.Clean, firstResult);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            SwitchedPreparationDiagnostics.Add($"Clean workspace: {ex.Message}");
            return new(SwitchedBuild.Unavailable);
        }
        finally
        {
            template?.Dispose();
        }
    }

    private async Task<(bool Ready, RunResult? First)> ValidateSwitchedBuildAsync(
        Workspace template, IReadOnlyList<InstrumentedFile> files, string? firstMutant,
        CancellationToken cancellation, bool skipRestore)
    {
        var phase = skipRestore ? "Incremental" : "Clean";
        var originalTests = skipRestore && useXunit29 && baselineSuite is not null && firstMutant is null &&
            vstestConsole is not null && switchedTestAssembly is not null && baselineSeed is not null &&
            Environment.GetEnvironmentVariable("RMUT_MEMORY_EDITS") == "1"
            ? await Xunit29Launcher.TestFingerprintAsync(template.Map(switchedTestAssembly), cancellation) : null;
        foreach (var file in files)
            await File.WriteAllTextAsync(template.Map(originals[file.Index]), file.Content, cancellation);

        var compileStarted = Stopwatch.GetTimestamp();
        var replayed = skipRestore && compilerServer is { } server && compilerReplay is { } replay
            ? await replay.TryBuildAsync(server, timeout, cancellation)
            : null;
        if (replayed is null && replayCompiler && originalTests is not null && DirectBaselineTests > 0 &&
            seedEvaluation is { } evaluation && baselineSeed is { } seed && compilerServer is { } privateServer &&
            privateServer == seedServer && switchedPlan is { Downstream: { } downstream } plan &&
            downstream.CanReuseFor(plan.Sources) && files.All(f => plan.Sources.Contains(template.Map(originals[f.Index]))) &&
            seed.DependenciesMatch() && seed.PackageFilesMatch() && !privateServer.HasSdkCommonTargetsHook() &&
            privateServer.FindSdkEnvironmentOverride() is null)
        {
            // The baseline snapshot was restored at the captured absolute paths.
            // A failed replay may have overwritten outputs. Discard that workspace
            // and let PrepareSwitchedAsync perform a clean project build.
            var arguments = VerifiedWarningPlans &&
                Environment.GetEnvironmentVariable("RMUT_TRIM_SWITCHED_WARNINGS") == "1"
                ? ClassificationAnalyzers.Select(plan.Directory, plan.Arguments, privateServer.IsSdkAnalyzer)
                : plan.Arguments;
            var stagedClient = OperatingSystem.IsLinux() && !privateServer.LocalHost &&
                Environment.GetEnvironmentVariable("RMUT_STAGE_SELECTED") == "1" &&
                Environment.GetEnvironmentVariable("RMUT_WARM_SELECTED") == "1" &&
                Environment.GetEnvironmentVariable("RMUT_SHARE_SWITCHED_CLIENT") == "1";
            replaySetupRejection = await CompilerReplay.ReplayProductionAsync(privateServer, plan.Directory,
                arguments, plan.Assembly, plan.Reference, plan.BaselineReference, evaluation.Production,
                seed.TestProductionAssembly, timeout, cancellation, stagedClient);
            replayed = replaySetupRejection is null && seed.DependenciesMatch() && seed.PackageFilesMatch();
            stagedClientUsed = replayed == true && stagedClient && privateServer.ClientResponses == 1;
            if (replayed == true)
                SwitchedPreparationDiagnostics.Add(arguments.Length == plan.Arguments.Length
                    ? "Switched compilation replayed the full baseline production plan."
                    : "Switched compilation omitted the verified pinned warning analyzer.");
        }
        if (replayed is null)
        {
            if (switchedTestAssembly is { } assembly && File.Exists(template.Map(assembly)))
                File.Delete(template.Map(assembly));
            var build = await BuildAsync(template.Map(testProject), cancellation, rejectFrameworkTypeConflicts: true,
                skipRestore: skipRestore, server: skipRestore ? compilerServer : null, compactPhase: "switched");
            if (build.Outcome != Outcome.Passed)
            {
                SwitchedPreparationDiagnostics.Add($"{phase} switched build: {build.Outcome}{Environment.NewLine}{build.Details}");
                return (false, null);
            }
        }
        RecordPhase("switched compilation", compileStarted);
        if (skipRestore && replayed != false && compilerServer is not null &&
            changedSources is not null && outcomeInputs is not null && initializeBlockProbeCompiler &&
            useFreshCompilerServer && initializeFreshBuild)
        {
            await InitializeBlockProbeCompilerAsync(cancellation);
            initializeBlockProbeCompiler = blockProbeCompiler is null;
        }
        if (skipRestore)
            await StopCompilerServerAsync();
        if (replayed == false)
            return (false, null);
        UsedCompilerReplay = replayed == true;

        // An incremental target can decide to skip compilation. Check that the
        // production DLL loaded from the test output contains this run's selector.
        if (skipRestore)
        {
            if (productionAssemblyName is null || switchedTestAssembly is null || selector is null)
            {
                SwitchedPreparationDiagnostics.Add("Incremental switched assembly identity could not be resolved.");
                return (false, null);
            }

            var productionAssembly = Path.Combine(Path.GetDirectoryName(template.Map(switchedTestAssembly))!,
                productionAssemblyName);
            if (!File.Exists(productionAssembly) ||
                (await File.ReadAllBytesAsync(productionAssembly, cancellation)).AsSpan()
                    .IndexOf(Encoding.Unicode.GetBytes(selector)) < 0)
            {
                SwitchedPreparationDiagnostics.Add("Incremental production output did not contain the selector.");
                return (false, null);
            }
        }

        // Local classification will use a separate process after the controls.
        // Release the transferred build server now, without accepting the seed
        // or switching to the local compiler before those checks have passed.
        if (skipRestore && baselineSeed is not null && blockProbeCompiler is { } transferred &&
            transferred == seedServer && Environment.GetEnvironmentVariable("RMUT_LOCAL_COMPILER") == "1" &&
            Environment.GetEnvironmentVariable("RMUT_MEMORY_EDITS") == "1")
        {
            var shutdownStarted = Stopwatch.GetTimestamp();
            await transferred.ShutdownAsync();
            RecordPhase("pre-control compiler shutdown", shutdownStarted);
            SwitchedPreparationDiagnostics.Add("Private build compiler stopped before switched control.");
        }

        // For unchanged tests use the same isolated runner as the mutants.
        // On any mismatch the ordinary VSTest control gets a pristine copy.
        if (originalTests is not null && baselineSuite is { } original && switchedTestAssembly is not null &&
            originalTests == await Xunit29Launcher.TestFingerprintAsync(template.Map(switchedTestAssembly), cancellation) &&
            await TryXunitControlAsync(template, original, switchedTestAssembly, cancellation))
        {
            SwitchedPreparationDiagnostics.Add("Switched xUnit control verified against original project inputs.");
            return (true, null);
        }

        // Only publish the speculative mutant result if the unselected control passes.
        var controlStarted = Stopwatch.GetTimestamp();
        using var control = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
        Xunit29Launcher? observed = null;
        var controlRun = TestSwitchedAsync(template, control, cancellation,
            inventory: useXunit29 ? suite => observed = suite : null);
        var firstRun = firstMutant is null ? Task.FromResult<RunResult?>(null)
            : EvaluateSwitchedInTemplateAsync(template, firstMutant, cancellation);
        await Task.WhenAll((Task)controlRun, firstRun);
        var result = await controlRun;
        RecordPhase("switched control", controlStarted);
        if (result.Outcome == Outcome.Passed)
        {
            if (skipRestore && vstestConsole is not null && switchedTestAssembly is not null &&
                observed is not null && baselineSuite?.Matches(observed) == true)
            {
                await TryXunitControlAsync(template, observed, switchedTestAssembly, cancellation);
            }
            return (true, await firstRun);
        }

        SwitchedPreparationDiagnostics.Add($"{phase} switched control: {result.Outcome}{Environment.NewLine}{result.Details}");
        return (false, null);
    }

    private async Task<bool> TryXunitControlAsync(Workspace template, Xunit29Launcher suite,
        string testAssembly, CancellationToken cancellation)
    {
        var copyStarted = Stopwatch.GetTimestamp();
        using var independent = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
        var assembly = independent.Map(template.Map(testAssembly));
        RecordPhase("xunit control copy", copyStarted);
        var hostStarted = Stopwatch.GetTimestamp();
        var result = await suite.TryRunAsync(assembly, null, timeout, cancellation);
        RecordPhase("xunit control tests", hostStarted);
        if (result is not { Outcome: Outcome.Passed })
            return false;
        switchedSuite = suite;
        SwitchedPreparationDiagnostics.Add($"Isolated xUnit control matched {suite.Count} project tests.");
        return true;
    }

    public Task<RunResult?> EvaluateSwitchedAsync(string id, CancellationToken cancellation) =>
        switchedWorkspace is { } template
            ? EvaluateSwitchedInTemplateAsync(template, id, cancellation)
            : Task.FromResult<RunResult?>(null);

    private async Task<RunResult?> EvaluateSwitchedInTemplateAsync(Workspace template, string id,
        CancellationToken cancellation)
    {
        if (selector is null)
            return null;

        try
        {
            if (switchedSuite is { } suite && switchedTestAssembly is not null)
            {
                using var attempt = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
                var assembly = attempt.Map(template.Map(switchedTestAssembly));
                if (await suite.TryRunAsync(assembly, new(selector, id), timeout, cancellation) is { } verified)
                {
                    xunitRuns.Enqueue(id);
                    return verified;
                }
            }
            // Never retry in a workspace touched by an incomplete host.
            using var workspace = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
            var result = await TestSwitchedAsync(template, workspace, cancellation, new(selector, id));
            return result.Outcome is Outcome.Passed or Outcome.TestFailed ? result : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return null;
        }
    }

    internal async Task<bool> ReleaseSelectedCompilerAsync()
    {
        if (freshCompilerServer is not { LocalHost: false, ClientResponses: > 0 } server ||
            server != seedServer || !ReusedClassificationSeed)
            return false;
        var started = Stopwatch.GetTimestamp();
        if (stagedClientUsed && server.ClientStarts == 1 && server.ClientFailure is null)
            SharedClientResponses = server.ClientResponses;
        await server.ReleaseClientAsync();
        RecordPhase("selected compiler shutdown", started);
        return true;
    }

    private async Task StopCompilerServerAsync()
    {
        if (compilerServer is not { } server)
            return;

        await server.DisposeAsync();
        compilerServer = null;
    }

    public async ValueTask DisposeAsync()
    {
        using var inputs = outcomeInputs;
        using var baseline = baselineWorkspace;
        using var snapshot = baselineBuildSnapshot;
        using var replay = compilerReplay;
        using var fresh = freshBuildSnapshot;
        using var unusedSeed = baselineSeed;
        await using var freshCompiler = ReferenceEquals(freshCompilerServer, blockProbeCompiler) ? null : freshCompilerServer;
        await using var probeCompiler = blockProbeCompiler;
        try
        {
            await StopCompilerServerAsync();
        }
        finally
        {
            if (switchedWorkspace != baselineWorkspace)
                switchedWorkspace?.Dispose();
        }
    }

    private async Task<(RunResult Result, string[] Paths)> DiscoverSourcesAsync(
        string project, string workspace, CancellationToken cancellation)
    {
        var discovered = seedEvaluation?.Discovery;
        if (discovered is null && compilerReplay is { } replay && compilerServer is { } server)
            discovered = await replay.TryDiscoverAsync(server, cancellation);
        if (discovered is { } discovery)
        {
            ConfigureSwitchedLaunch(project, workspace, discovery.Target, discovery.Sdk, discovery.Host, discovery.Rid);
            UsedCapturedDiscovery = true;
            return (new RunResult(Outcome.Passed), discovery.Sources);
        }

        if (replayCompiler)
            CapturedDiscoveryRejection = replaySetupRejection ?? "The captured source manifest could not be validated.";

        var propertiesToQuery = reuseBaselineBuild
            ? "TargetFrameworks,TargetFileName,MSBuildBinPath,DOTNET_HOST_PATH,NETCoreSdkRuntimeIdentifier" : "TargetFrameworks";
        var process = await DotnetProcess.RunAsync(Path.GetDirectoryName(project)!, timeout, cancellation,
            "msbuild", project, "-nologo", $"-getProperty:{propertiesToQuery}", "-getItem:Compile");
        if (process.TimedOut)
            return (new RunResult(Outcome.TimedOut, "Production source discovery timed out."), []);
        if (process.ExitCode != 0)
            return (new RunResult(Outcome.RunnerError, process.Diagnostics), []);

        try
        {
            using var document = JsonDocument.Parse(process.Output);
            var properties = document.RootElement.GetProperty("Properties");
            var frameworks = properties.GetProperty("TargetFrameworks").GetString();
            if (reuseBaselineBuild)
                ConfigureSwitchedLaunch(project, workspace, properties.GetProperty("TargetFileName").GetString(),
                    properties.GetProperty("MSBuildBinPath").GetString(), properties.GetProperty("DOTNET_HOST_PATH").GetString(),
                    properties.GetProperty("NETCoreSdkRuntimeIdentifier").GetString());
            if (!string.IsNullOrWhiteSpace(frameworks))
                return (new RunResult(Outcome.RunnerError, "The production project must use TargetFramework."), []);

            var paths = document.RootElement.GetProperty("Items").GetProperty("Compile").EnumerateArray()
                .Select(item => item.GetProperty("FullPath").GetString()!)
                .Where(path => Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase))
                .Distinct()
                .Order(StringComparer.Ordinal)
                .ToArray();
            var externalSource = paths.FirstOrDefault(path => !Workspace.Contains(workspace, path));
            if (externalSource is not null)
                return (new RunResult(Outcome.RunnerError, $"Production source is outside the workspace: {externalSource}"), []);

            return (new RunResult(Outcome.Passed), paths);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return (new RunResult(Outcome.RunnerError, $"Invalid MSBuild source list: {ex.Message}"), []);
        }
    }

    private void ConfigureSwitchedLaunch(string project, string workspace, string? targetFile,
        string? sdk, string? host, string? sdkRid)
    {
        productionAssemblyName = !string.IsNullOrEmpty(targetFile) && Path.GetFileName(targetFile) == targetFile
            ? targetFile : null;
        var architecture = RuntimeInformation.ProcessArchitecture.ToString();
        if (sdkRid?.EndsWith($"-{architecture}", StringComparison.OrdinalIgnoreCase) == true &&
            sdk is not null && Path.IsPathFullyQualified(sdk) &&
            host is not null && Path.IsPathFullyQualified(host) && File.Exists(host) &&
            Path.GetDirectoryName(host) is { } dotnetRoot &&
            Environment.GetEnvironmentVariable("VSTEST_CONSOLE_PATH") is null &&
            Environment.GetEnvironmentVariable("DOTNET_TEST_RUNNER") is null &&
            baselineBuildSnapshot is { } snapshot &&
            !HasWorkspaceSdkOverride(project, workspace) &&
            !HasWorkspaceSdkOverride(baselineWorkspace.Map(testProject), workspace) &&
            !HasWorkspaceSdkOverride(snapshot.Map(project), snapshot.Root) &&
            !HasWorkspaceSdkOverride(snapshot.Map(baselineWorkspace.Map(testProject)), snapshot.Root))
        {
            var console = Path.Combine(sdk, "vstest.console.dll");
            if (File.Exists(console))
            {
                vstestConsole = new VSTestConsole(console, new Dictionary<string, string>
                {
                    ["VSTEST_DOTNET_ROOT_PATH"] = dotnetRoot,
                    ["VSTEST_DOTNET_ROOT_ARCHITECTURE"] = architecture
                });
            }
        }
    }

    private static bool HasWorkspaceSdkOverride(string projectPath, string workspace)
    {
        for (var directory = Path.GetDirectoryName(projectPath);
            directory is not null && Workspace.Contains(workspace, directory);
            directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(Path.Combine(directory, "global.json")))
                return true;
        }

        return false;
    }

    private async Task<RunResult> EvaluateAsync(string testProject, CancellationToken cancellation)
    {
        var build = await BuildAsync(testProject, cancellation);
        LastEditBuilt = build.Outcome == Outcome.Passed;
        return LastEditBuilt ? await TestAsync(testProject, cancellation) : build;
    }

    internal static bool ConserveBuildMemory(Func<string, string?> read) =>
        read("RMUT_COMPACT_INCREMENTAL_BUILD") == "1" &&
        read("DOTNET_GCConserveMemory") is null && read("COMPlus_GCConserveMemory") is null;

    internal static int? PrivateHeapMiB(string? phase, Func<string, string?> read)
    {
        if (read("RMUT_MEMORY_EDITS") != "1" || !ConserveBuildMemory(read))
            return null;
        foreach (var prefix in new[] { "DOTNET_", "COMPlus_" })
            foreach (var suffix in new[] { "", "SOH", "LOH", "POH" })
            {
                var key = prefix + "GCHeapHardLimit" + suffix;
                if (read(key) is not null || read(key + "Percent") is not null)
                    return null;
            }
        // The switched MSBuild process reuses the baseline compiler and skips restore.
        return phase switch { "baseline" => 128, "switched" => 64, "classification" => 96, _ => null };
    }

    internal List<string> PrivateHeapRequests { get; } = [];
    internal int BuildsWithoutTieredPgo { get; private set; }
    internal bool UsedCompactBuild { get; private set; }

    private async Task<RunResult> BuildAsync(string testProject, CancellationToken cancellation,
        bool rejectFrameworkTypeConflicts = false, bool skipRestore = false, CompilerServer? server = null,
        BaselineBuildMode mode = BaselineBuildMode.Default, CompilerReplay? capture = null, string? compactPhase = null)
    {
        string[] arguments = server is null
            ? ["build", testProject, "--disable-build-servers", "--nologo"]
            : ["build", testProject, "--nologo", .. server.BuildArguments];
        var environment = server is null ? null : new Dictionary<string, string>
        {
            ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
            ["MSBUILDUSESERVER"] = "0",
            ["MSBUILDDISABLENODEREUSE"] = "1"
        };
        if (environment is not null && changedSources is not null && useFreshCompilerServer)
        {
            arguments = [.. arguments, "-maxcpucount:1"];
            // Private builds only. Allow the compiler to grow for large inputs and
            // keep the caller's test processes and standalone retries unchanged.
            if (ConserveBuildMemory(Environment.GetEnvironmentVariable))
            {
                environment["DOTNET_GCConserveMemory"] = "9";
                UsedCompactBuild = true;
                if (PrivateHeapMiB(compactPhase, Environment.GetEnvironmentVariable) is { } limit)
                {
                    environment["DOTNET_GCHeapHardLimit"] = $"0x{limit << 20:X}";
                    PrivateHeapRequests.Add($"Private {compactPhase} build requested {limit} MiB managed heap per process.");
                }
                // This dictionary is private to restore/build. Do not change
                // the test host, standalone fallback or caller environment.
                if (CompilerClient.DisableTieredPgo(Environment.GetEnvironmentVariable))
                {
                    environment["DOTNET_TieredPGO"] = "0";
                    BuildsWithoutTieredPgo++;
                }
            }
            if (Environment.GetEnvironmentVariable("DOTNET_GCHeapCount") is null &&
                Environment.GetEnvironmentVariable("COMPlus_GCHeapCount") is null)
                environment["DOTNET_GCHeapCount"] = "1";
        }
        var directory = Path.GetDirectoryName(testProject)!;
        if (mode == BaselineBuildMode.SeparateRestore && server is not null)
        {
            var restoreStarted = Stopwatch.GetTimestamp();
            var restore = await DotnetProcess.RunAsync(directory, timeout, cancellation, environment,
                ["restore", testProject, "--nologo", .. server.BuildArguments]);
            RecordPhase("separate restore", restoreStarted);
            if (restore.TimedOut)
                return new RunResult(Outcome.TimedOut, "Restore timed out.");
            if (restore.ExitCode != 0)
                return new RunResult(Outcome.BuildFailed, restore.Diagnostics);
            skipRestore = true;
        }
        if (skipRestore)
            arguments = [.. arguments, "--no-restore"];
        if (capture is not null)
            arguments = [.. arguments, .. capture.CaptureArguments];
        if (rejectFrameworkTypeConflicts)
            arguments = [.. arguments, "-warnaserror:CS0436"];
        var profile = compactPhase == "baseline" && changedSources is not null &&
            Environment.GetEnvironmentVariable("RMUT_PROFILE_BUILD") == "1";
        if (profile)
            arguments = [.. arguments, "-clp:PerformanceSummary", "--tl:off"];
        var build = await DotnetProcess.RunAsync(directory, timeout, cancellation, environment, arguments);
        if (profile && build.ExitCode == 0)
            baselineTasks = BaselineTasks(build.Output).ToArray();
        if (build.TimedOut)
            return new RunResult(Outcome.TimedOut, "Build timed out.");
        return build.ExitCode == 0 ? new RunResult(Outcome.Passed) : new RunResult(Outcome.BuildFailed, build.Diagnostics);
    }

    private Task<RunResult> TestSwitchedAsync(Workspace template, Workspace workspace,
        CancellationToken cancellation, KeyValuePair<string, string>? selection = null,
        Action<Xunit29Launcher>? inventory = null)
    {
        var privateProject = workspace.Map(template.Map(testProject));
        var privateAssembly = switchedTestAssembly is null ? null : workspace.Map(template.Map(switchedTestAssembly));
        if (privateAssembly is not null && !File.Exists(privateAssembly))
            return Task.FromResult(new RunResult(Outcome.RunnerError, "Switched test assembly is missing from the build copy."));

        var console = template == baselineWorkspace || (ReusedClassificationSeed && template == switchedWorkspace)
            ? vstestConsole : null;
        return TestAsync(privateProject, cancellation, selection, privateAssembly, console, inventory);
    }

    private async Task<RunResult> TestAsync(string testProject, CancellationToken cancellation,
        KeyValuePair<string, string>? selection = null, string? assembly = null, VSTestConsole? console = null,
        Action<Xunit29Launcher>? inventory = null)
    {
        var directory = Path.GetDirectoryName(testProject)!;
        var results = Path.Combine(directory, "TestResults", Guid.NewGuid().ToString("N"));
        string[] arguments;
        if (assembly is null)
        {
            arguments = ["test", testProject, "--no-build", "--no-restore",
                "--logger", "trx;LogFilePrefix=rm", "--results-directory", results];
        }
        else if (console is null)
        {
            arguments = ["test", assembly, "--logger", "trx;LogFilePrefix=rm", "--results-directory", results];
        }
        else
        {
            arguments = ["exec", console.Path, assembly, "--logger:trx;LogFilePrefix=rm", $"--resultsdirectory:{results}"];
        }

        if (selection is { } selector)
        {
            var assignment = $"{selector.Key}={selector.Value}";
            arguments = console is null
                ? [.. arguments, "--environment", assignment]
                : [.. arguments, $"--environment:{assignment}"];
        }
        var test = await DotnetProcess.RunAsync(directory, timeout, cancellation, console?.Environment, arguments);
        if (test.TimedOut)
            return new RunResult(Outcome.TimedOut, "Tests timed out.");

        try
        {
            if (!Directory.Exists(results))
                return new RunResult(Outcome.RunnerError, test.Diagnostics);

            var total = 0;
            var failed = 0;
            var reports = Directory.GetFiles(results, "*.trx");
            foreach (var path in reports)
            {
                var root = XDocument.Load(path).Root;
                var summary = root?.Elements()
                    .SingleOrDefault(element => element.Name.LocalName == "ResultSummary");
                var counters = summary?.Elements().SingleOrDefault(element => element.Name.LocalName == "Counters");
                if (counters is null || (string?)summary?.Attribute("outcome") is not ("Completed" or "Failed" or "Passed") ||
                    summary.Descendants().Any(IsInfrastructureError) ||
                    counters.Attributes().Any(attribute =>
                        attribute.Name.LocalName is ("error" or "timeout" or "aborted" or "notRunnable" or
                            "passedButRunAborted" or "disconnected") &&
                        (int)attribute != 0))
                    return new RunResult(Outcome.RunnerError, test.Diagnostics);

                total += (int)counters.Attribute("executed")!;
                failed += (int)counters.Attribute("failed")!;
                if (inventory is not null && reports.Length == 1 && root is not null &&
                    Xunit29Launcher.Read(root) is { } suite && suite.Count == total)
                    inventory(suite);
            }

            return (test.ExitCode, total, failed) switch
            {
                (0, > 0, 0) => new RunResult(Outcome.Passed),
                (1, > 0, > 0) => new RunResult(Outcome.TestFailed, test.Diagnostics),
                _ => new RunResult(Outcome.RunnerError, test.Diagnostics)
            };
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException or FormatException or ArgumentNullException)
        {
            return new RunResult(Outcome.RunnerError, $"Invalid test results: {ex.Message}");
        }
    }

    private static bool IsInfrastructureError(XElement element)
    {
        if (element.Name.LocalName != "RunInfo" ||
            (string?)element.Attribute("outcome") is not ("Error" or "Aborted" or "Timeout"))
            return false;

        // The xUnit adapter logs an error for each failed test in addition to its result.
        var message = element.Elements().FirstOrDefault(child => child.Name.LocalName == "Text")?.Value.Trim();
        return (string?)element.Attribute("outcome") != "Error" ||
            message is null || !message.StartsWith("[xUnit.net ", StringComparison.Ordinal) ||
            !message.EndsWith(" [FAIL]", StringComparison.Ordinal);
    }

    private static string ResolveProject(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!Path.GetExtension(fullPath).Equals(".csproj", StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
            throw new IOException($"C# project not found: {path}");
        return fullPath;
    }
}
