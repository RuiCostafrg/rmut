using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Rmut.Cli;

internal sealed record SourceFile(string Path, string Content);
internal sealed record SourceList(RunResult Result, IReadOnlyList<SourceFile> Paths, string? Selector, bool SwitchedCache, int SwitchedWorkers = 1, IReadOnlyList<string>? SelectorGuardSources = null, bool AllOperators = false, bool AttributeCoverage = false, bool IncludeRelationalReversals = false);
internal sealed record InstrumentedFile(int Index, string Content);

internal sealed class EvaluationSession : IAsyncDisposable
{
    private readonly string project;
    private readonly string testProject;
    private readonly string root;
    private readonly string? mutateFile;
    private readonly string? projectFramework;
    private readonly string? testFramework;
    private readonly bool includeRelationalReversals;
    private readonly bool reuseProjectBuild;
    private readonly bool useProjectCompilerServer;
    private readonly bool singleBuildNode;
    private readonly ProjectBuildArtifacts? projectArtifacts;
    private (string[] Sources, string Target, CacheAttribution Attribution)? editedProject;
    private Workspace? projectBuildSnapshot;
    private string? productionTargetPath;
    private readonly bool profilePhases = Environment.GetEnvironmentVariable("RMUT_PROFILE_PHASES") == "1";
    private readonly bool allOperators;
    private readonly string? switchedTestAssembly;
    private readonly Workspace baselineWorkspace;
    private readonly Workspace? inputSnapshot;
    private readonly OutcomeCache? cache;
    private readonly TimeSpan timeout;
    private readonly List<string> originals = [];
    private readonly string? selector;
    private Workspace? switchedWorkspace;
    private readonly string? coveragePath;
    private HashSet<string>? controlHits;
    private readonly bool xunitFrameworkLaunch;
    private XunitLauncher? xunitLauncher;
    private readonly bool directAssemblyLaunch;
    private readonly bool nunitFrameworkLaunch;
    private NUnitLauncher? nunitLauncher;
    private readonly NUnitWorkspaceQueue nunitWorkspaces = new();
    private AssemblyTestLauncher? assemblyLauncher;
    private (string Assembly, IReadOnlyList<ExecutedTest> Tests)? projectTestSuite;
    private readonly List<ExecutedTest> baselineTests = [];
    private Dictionary<string, IReadOnlyList<ExecutedTest>>? coveringTests;
    private IReadOnlyList<ExecutedTest>? sharedCoverageTests;
    private readonly HashSet<string> sharedCoverageWitnesses = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> validatedFilters = new(StringComparer.Ordinal);
    private readonly bool replayCompiler;
    private readonly bool captureCacheAttribution;
    private CacheAttribution? cachedAttribution;
    private readonly bool separateRestore;
    private readonly bool standaloneReplay;
    public int SwitchedWorkers { get; }
    private readonly bool replayBeforeBaselineTest;
    private readonly bool overlapCacheValidation;
    private Task<(long Finished, long HashStarted, long HashFinished, List<string> Messages)>? pendingCacheValidation;
    private long cacheValidationStarted;
    private long replayStarted;
    private string? evaluatedTestTarget;
    private (string Production, string Test, string[] Sources)? cleanProjectInputs;
    private long replayPreparationFinished;
    private readonly bool directBaseline;
    private readonly bool directSwitchedTests;
    private BaselineTestPlan? directTestPlan;
    private bool baselinePending;
    private readonly bool baselineAfterBuild;
    private RunResult? deferredBaseline;
    private readonly Action<string>? log;
    private Workspace? replaySnapshot;
    private CompilerServer? compilerServer;
    private CompilerServer? replayCompilerSdk;
    private CompilerReplay? compilerReplay;
    public bool AttributedCoverageEnabled => coveragePath is not null;
    public bool UsedCapturedDiscovery { get; private set; }
    public bool UsedCompilerReplay { get; private set; }
    public string? CompilerReplayRejection { get; private set; }

    public EvaluationSession(RunOptions options, TimeSpan timeout, CancellationToken cancellation, Action<string>? log = null)
    {
        if (log is not null)
        {
            var logLock = new object();
            this.log = message => { lock (logLock) log(message); };
        }
        project = ResolveProject(options.Project);
        testProject = ResolveProject(options.TestProject);
        root = Workspace.FindRoot(project, testProject);
        allOperators = options.AllOperators;
        xunitFrameworkLaunch = options.XunitFrameworkLaunch;
        directAssemblyLaunch = options.DirectAssemblyLaunch;
        nunitFrameworkLaunch = options.NUnitFrameworkLaunch;
        mutateFile = options.MutateFile is { } path ? Path.GetFullPath(path) : null;
        if (options.SwitchedTestAssembly is { } relativeAssembly)
        {
            var testDirectory = Path.GetDirectoryName(testProject)!;
            switchedTestAssembly = Path.GetFullPath(relativeAssembly, testDirectory);
            if (Path.IsPathRooted(relativeAssembly) || !Workspace.Contains(testDirectory, switchedTestAssembly))
                throw new IOException("The switched test assembly must be relative to and inside the test project directory.");
        }
        replayCompiler = options.ReplayCompiler;
        captureCacheAttribution = options.OutcomeCache?.CaptureAttribution == true;
        overlapCacheValidation = options.OutcomeCache?.OverlapValidation == true;
        separateRestore = options.SeparateRestore;
        standaloneReplay = options.StandaloneReplay;
        SwitchedWorkers = options.SwitchedWorkers;
        replayBeforeBaselineTest = options.ReplayBeforeBaselineTest;
        baselineAfterBuild = options.BaselineAfterBuild;
        directBaseline = options.DirectBaseline;
        directSwitchedTests = options.DirectSwitchedTests;
        var execution = options.Switched ? $"switched:{options.SwitchedTestAssembly}:{replayCompiler}:{separateRestore}:{standaloneReplay}:{replayBeforeBaselineTest}:{SwitchedWorkers}" : "fresh";
        if (baselineAfterBuild)
            execution += ":baseline-after-build";
        if (directSwitchedTests)
            execution += ":direct-all";
        else if (directBaseline)
            execution += ":direct-baseline";
        if (mutateFile is not null)
            execution += $":mutate-file:{Path.GetRelativePath(root, mutateFile)}";
        projectFramework = options.ProjectFramework;
        testFramework = options.TestFramework;
        if (projectFramework is not null || testFramework is not null)
            execution += $":frameworks:{projectFramework}:{testFramework}";
        includeRelationalReversals = options.IncludeRelationalReversals;
        if (includeRelationalReversals)
            execution += ":relational-reversals";
        if (allOperators)
            execution += ":all-operators";
        if (options.AttributeCoverage)
            execution += ":attributed-coverage-v2";
        reuseProjectBuild = options.ReuseProjectBuild;
        if (reuseProjectBuild)
            execution += ":reuse-project-build";
        singleBuildNode = options.SingleBuildNode;
        if (singleBuildNode)
            execution += ":single-build-node";
        useProjectCompilerServer = options.UseProjectCompilerServer;
        if (useProjectCompilerServer)
            execution += ":private-project-compiler";
        if (options.ProjectArtifacts is not null)
            execution += ":seeded-project-artifacts";
        if (xunitFrameworkLaunch)
            execution += ":xunit-serial-2.2";
        if (directAssemblyLaunch)
            execution += ":direct-assembly-launch";
        if (nunitFrameworkLaunch)
            execution += ":nunit-framework-default-settings";
        cache = OutcomeCache.Open(options.OutcomeCache, root, project, testProject, execution);
        var workspaceStarted = Stopwatch.GetTimestamp();
        if (cache is not null)
            inputSnapshot = new Workspace(root, cancellation);
        try
        {
            if (options.ProjectArtifacts is { } artifacts)
                projectArtifacts = ProjectBuildArtifacts.TryOpen(artifacts, root, mutateFile!,
                    options.OutcomeCache!.InputsPath, $"{execution}:{project}:{testProject}");
            baselineWorkspace = new Workspace(inputSnapshot?.Root ?? root, cancellation,
                destination: projectArtifacts?.BuildRoot);
        }
        catch
        {
            projectArtifacts?.Dispose();
            inputSnapshot?.Dispose();
            throw;
        }
        LogProfilePhase("Baseline workspace", workspaceStarted);
        this.timeout = timeout;
        selector = options.Switched ? $"RMUT_MUTANT_{Guid.NewGuid():N}" : null;
        if (options.AttributeCoverage)
            coveragePath = Path.Combine(baselineWorkspace.Root, $".rmut-coverage-{Guid.NewGuid():N}");
    }

    public async Task<RunResult> BaselineAsync(CancellationToken cancellation)
    {
        var privateProject = baselineWorkspace.Map(InputPath(testProject));
        if (!replayCompiler || switchedTestAssembly is null)
        {
            var started = Stopwatch.GetTimestamp();
            var buildResult = await BuildOriginalProjectAsync(privateProject, cancellation);
            if (buildResult.Outcome != Outcome.Passed)
                return buildResult;

            if (reuseProjectBuild)
            {
                var snapshotStarted = Stopwatch.GetTimestamp();
                try
                {
                    projectBuildSnapshot = new Workspace(baselineWorkspace.Root, cancellation, includeBuildOutputs: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log?.Invoke($"Baseline build snapshot unavailable: {ex.Message}");
                }
                LogProfilePhase("Baseline build snapshot", snapshotStarted);
            }
            var deferNUnit = nunitFrameworkLaunch && cleanProjectInputs is not null && projectArtifacts is null;
            if ((deferNUnit || (baselineAfterBuild && coveragePath is not null)) && compilerServer is not null &&
                projectBuildSnapshot is { SkippedLinks: false } && !baselineWorkspace.SkippedLinks)
            {
                // Keep the original snapshot untouched until the compiler exits.
                baselinePending = true;
                return buildResult;
            }
            var storeStarted = Stopwatch.GetTimestamp();
            using var seed = projectArtifacts is not null &&
                inputSnapshot is { } inputs && projectBuildSnapshot is { } artifacts
                ? await projectArtifacts.StageAsync(inputs, artifacts, privateProject, timeout, cancellation)
                : null;
            if (seed is not null)
                LogProfilePhase("Seed artifact staging", storeStarted);
            var result = await TestAsync(privateProject, cancellation,
                executedTests: coveragePath is not null || nunitFrameworkLaunch ? baselineTests : null);
            if (result.Outcome == Outcome.Passed)
                seed?.Commit();
            LogProfilePhase("Baseline total", started);
            return result;
        }

        var server = await CompilerServer.TryCreateAsync(Path.GetDirectoryName(privateProject)!, timeout, cancellation);
        if (server is null)
        {
            CompilerReplayRejection = "Could not resolve the private compiler.";
            return await EvaluateAsync(privateProject, cancellation);
        }

        compilerReplay = CompilerReplay.TryCreate(baselineWorkspace.Map(InputPath(project)), privateProject,
            baselineWorkspace.Map(InputPath(switchedTestAssembly)), server, captureCacheAttribution, directBaseline, out var rejection);
        if (compilerReplay is null)
        {
            CompilerReplayRejection = rejection;
            return await EvaluateAsync(privateProject, cancellation);
        }

        compilerServer = server;
        replayCompilerSdk = server;
        var build = await BuildAsync(privateProject, cancellation, capture: compilerReplay, server: server);
        if (build.Outcome != Outcome.Passed)
        {
            CompilerReplayRejection = "The baseline capture build failed.";
            await TryStopCompilerAsync();
            using var clean = new Workspace(inputSnapshot?.Root ?? root, cancellation);
            baselineWorkspace.RestoreSnapshot(clean);
            return await EvaluateAsync(privateProject, cancellation);
        }

        if (!standaloneReplay || await TryStopCompilerAsync())
        {
            replaySnapshot = new Workspace(baselineWorkspace.Root, cancellation, includeBuildOutputs: true);
            if (standaloneReplay)
                log?.Invoke("Private compiler stopped before baseline tests.");
        }
        if (replayBeforeBaselineTest && replaySnapshot is not null)
        {
            baselinePending = true;
            return build;
        }
        return await TestOriginalAsync(privateProject, cancellation);
    }

    private async Task<RunResult> BuildOriginalProjectAsync(string privateProject, CancellationToken cancellation)
    {
        if (projectArtifacts is not null)
        {
            var validationStarted = Stopwatch.GetTimestamp();
            var restored = await projectArtifacts.TryRestoreAsync(baselineWorkspace, privateProject, timeout, cancellation);
            LogProfilePhase("Seed artifact validation", validationStarted);
            if (restored)
            {
                var production = baselineWorkspace.Map(InputPath(project));
                var verified = overlapCacheValidation && nunitFrameworkLaunch && singleBuildNode
                    ? await TryBuildEditedProjectAsync(production, privateProject, cancellation)
                    : await TryBuildSeedAsync(production, privateProject, cancellation);
                if (verified)
                {
                    log?.Invoke("MSBuild reused seed compilation artifacts for the edited baseline.");
                    return new RunResult(Outcome.Passed);
                }
                baselineWorkspace.RestoreCleanInputs(cancellation);
                log?.Invoke("Seed compilation artifacts rejected. Building a pristine baseline.");
            }
        }

        return useProjectCompilerServer
            ? await BuildProjectWithPrivateCompilerAsync(privateProject, cancellation)
            : await BuildAsync(privateProject, cancellation);
    }

    private async Task<bool> TryBuildSeedAsync(string production, string privateProject, CancellationToken cancellation)
    {
        var targetQuery = QueryTargetPathAsync(production, projectFramework, cancellation);
        if (!overlapCacheValidation)
            await targetQuery;
        var testQuery = QueryTargetPathAsync(privateProject, testFramework, cancellation);
        await Task.WhenAll(targetQuery, testQuery);
        if (await targetQuery is not { } target || await testQuery is not { } testTarget || !File.Exists(target))
            return false;
        var before = ProjectBuildArtifacts.Digest(target);
        var build = await BuildAsync(privateProject, cancellation);
        return build.Outcome == Outcome.Passed && ProjectBuildArtifacts.UpdatedDependency(target, testTarget, before);
    }

    private async Task<bool> TryBuildEditedProjectAsync(string production, string privateProject,
        CancellationToken cancellation)
    {
        try
        {
            // The restored seed has already passed the whole-tree fingerprint and link checks.
            // Retain digests only. Resolve the actual paths once, against the edited build.
            var before = ProjectBuildArtifacts.SeedAssemblies(production, cancellation);
            if (before.Count == 0 || (await BuildAsync(privateProject, cancellation)).Outcome != Outcome.Passed)
                return false;
            var discovery = DiscoverSourcesAsync(production, baselineWorkspace.Root, cancellation);
            var attribution = OutcomeCache.TryEvaluateAttributionAsync(privateProject, testFramework, timeout, cancellation);
            await Task.WhenAll(discovery, attribution);
            var (result, sources, target) = await discovery;
            if (result.Outcome != Outcome.Passed || target is null || !before.TryGetValue(target, out var digest) ||
                await attribution is not { } inputs || !Path.IsPathFullyQualified(inputs.TestAssembly) ||
                !Workspace.Contains(baselineWorkspace.Root, inputs.TestAssembly) || !File.Exists(inputs.TestAssembly) ||
                !ProjectBuildArtifacts.UpdatedDependency(target, inputs.TestAssembly, digest))
                return false;
            editedProject = (sources, target, inputs);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            log?.Invoke($"Edited project validation unavailable: {ex.Message}");
            return false;
        }
    }

    internal async Task<string?> QueryTargetPathAsync(string projectPath, string? framework, CancellationToken cancellation)
    {
        string[] query = ["msbuild", projectPath, "-nologo", "-getProperty:TargetPath"];
        if (framework is not null)
            query = [.. query, $"-property:TargetFramework={framework}"];
        try
        {
            var evaluated = await DotnetProcess.RunAsync(Path.GetDirectoryName(projectPath)!, timeout, cancellation, query);
            var target = evaluated.Output.Trim();
            return evaluated.ExitCode == 0 && !evaluated.TimedOut && Path.IsPathFullyQualified(target) &&
                Workspace.Contains(baselineWorkspace.Root, target) ? target : null;
        }
        catch (Exception ex) when (ex is IOException or Win32Exception)
        {
            cancellation.ThrowIfCancellationRequested();
            log?.Invoke($"Optional MSBuild target lookup unavailable: {ex.Message}");
            return null;
        }
    }

    private async Task<RunResult> BuildProjectWithPrivateCompilerAsync(string privateProject,
        CancellationToken cancellation)
    {
        compilerServer = await CompilerServer.TryCreateAsync(Path.GetDirectoryName(privateProject)!, timeout, cancellation);
        if (compilerServer is null)
            return await BuildAsync(privateProject, cancellation);

        RunResult build;
        var stopped = false;
        var retainForRebuild = false;
        try
        {
            using var discovery = singleBuildNode && cache is null && nunitFrameworkLaunch &&
                projectFramework is not null && projectFramework == testFramework && mutateFile is not null &&
                !baselineWorkspace.SkippedLinks
                ? await ProjectDiscovery.TryCreateAsync(baselineWorkspace.Root, baselineWorkspace.Map(project),
                    privateProject, projectFramework, compilerServer, cancellation, log) : null;
            build = await BuildAsync(privateProject, cancellation, server: compilerServer, discovery: discovery);
            if (build.Outcome == Outcome.Passed)
            {
                cleanProjectInputs = discovery is null ? null : await discovery.ReadAsync(cancellation);
                if (cleanProjectInputs is { } inputs &&
                    inputs.Sources.Contains(baselineWorkspace.Map(mutateFile!), ProjectDiscovery.PathComparer))
                {
                    log?.Invoke($"NUnit baseline compiler pipe: {compilerServer.PipeName}");
                    retainForRebuild = true;
                    return build;
                }
                if (singleBuildNode && coveragePath is not null && !baselineWorkspace.SkippedLinks)
                {
                    // Both builds run at the original absolute paths. The snapshot
                    // restores the SDK selection and inputs before the second build.
                    log?.Invoke($"Attributed baseline compiler pipe: {compilerServer.PipeName}");
                    retainForRebuild = true;
                    return build;
                }
            }
        }
        finally
        {
            if (!retainForRebuild)
            {
                var shutdownStarted = Stopwatch.GetTimestamp();
                stopped = await TryStopCompilerAsync();
                LogProfilePhase("Baseline compiler shutdown", shutdownStarted);
            }
        }
        if (!stopped)
            return new RunResult(Outcome.RunnerError, "The private compiler did not stop before baseline tests.");
        if (build.Outcome == Outcome.Passed)
        {
            log?.Invoke("MSBuild private baseline compiler stopped before tests.");
            return build;
        }

        // A failed build may leave partially produced assets and intermediates.
        using var clean = new Workspace(inputSnapshot?.Root ?? root, cancellation);
        baselineWorkspace.RestoreSnapshot(clean);
        return await BuildAsync(privateProject, cancellation);
    }

    private async Task<RunResult> TestOriginalAsync(string privateProject, CancellationToken cancellation)
    {
        BaselineTestPlan? plan = null;
        if (directBaseline && compilerReplay is { } replay && replayCompilerSdk is { } server &&
            switchedTestAssembly is { } assembly)
            plan = await BaselineTestPlan.TryReadAsync(replay, server, privateProject,
                baselineWorkspace.Map(InputPath(assembly)),
                reason => log?.Invoke($"Direct baseline rejected: {reason}"), cancellation);
        if (plan is not null)
            log?.Invoke("Guarded direct baseline used.");
        var started = Stopwatch.GetTimestamp();
        var result = await TestAsync(privateProject, cancellation, baseline: plan,
            executedTests: nunitFrameworkLaunch || baselineAfterBuild ? baselineTests : null);
        if (directSwitchedTests && result.Outcome == Outcome.Passed)
            directTestPlan = plan;
        log?.Invoke(FormattableString.Invariant(
            $"Original baseline test: {Stopwatch.GetElapsedTime(started).TotalSeconds:F6} s"));
        return result;
    }

    public bool RetryWithFreshExecution { get; private set; }

    public bool BaselineDeferred => baselinePending || deferredBaseline is not null;

    public async Task<RunResult?> ValidateDeferredBaselineAsync(CancellationToken cancellation)
    {
        await CompleteCacheValidationAsync();
        if (!baselinePending)
            return deferredBaseline;

        if (!await TryStopCompilerAsync())
            deferredBaseline = new RunResult(Outcome.RunnerError, "Private compiler could not be stopped before the baseline test.");
        else
        {
            if (baselineAfterBuild || (nunitFrameworkLaunch && cleanProjectInputs is not null))
            {
                baselineWorkspace.RestoreSnapshot(projectBuildSnapshot!);
                log?.Invoke(baselineAfterBuild ? "Restored original attributed build before baseline tests." :
                    "Restored original NUnit build before baseline tests.");
            }
            deferredBaseline = await TestOriginalAsync(baselineWorkspace.Map(InputPath(testProject)), cancellation);
            if (deferredBaseline.Outcome == Outcome.Passed && UsedCapturedDiscovery &&
                compilerReplay is { } replay && replayCompilerSdk is { } server &&
                (await replay.TryDiscoverAsync(server, cancellation) is null ||
                 (cachedAttribution is not null &&
                  await replay.TryReadCacheAttributionAsync(server, cancellation) != cachedAttribution)))
            {
                RetryWithFreshExecution = true;
                deferredBaseline = new RunResult(Outcome.RunnerError, "Baseline tests changed captured source inputs or cache attribution.");
            }
        }

        baselinePending = false;
        log?.Invoke($"Baseline: {deferredBaseline.Outcome}");
        if (deferredBaseline.Details is { } details)
            log?.Invoke(details);
        return deferredBaseline;
    }

    public bool TryReuse(string key, [NotNullWhen(true)] out RunResult? result)
    {
        result = selector is null || allOperators ? cache?.Find(key) : null;
        return result is not null;
    }

    public Dictionary<string, RunResult>? ReuseSwitched(string[] ids) =>
        selector is not null && pendingCacheValidation is null ? cache?.FindComplete(ids) : null;

    public void Remember(string key, RunResult result, bool switched = false)
    {
        if ((allOperators || switched == (selector is not null)) && (!replayCompiler || UsedCompilerReplay))
            cache?.Remember(key, result);
    }

    public RunReport Complete(RunReport report, CancellationToken cancellation, bool publish)
    {
        if (cache is null)
            return report;

        var started = Stopwatch.GetTimestamp();
        var saved = cache.Complete(report, cancellation, publish);
        log?.Invoke(FormattableString.Invariant(
            $"Outcome cache save: {Stopwatch.GetElapsedTime(started).TotalSeconds:F6} s"));
        return saved;
    }

    public bool ReusedOutcomesStillValid(CancellationToken cancellation) =>
        cache?.ReusedOutcomesStillValid(cancellation) ?? true;

    private void LogCacheValidation(long started) => log?.Invoke(FormattableString.Invariant(
        $"Outcome cache validation: {Stopwatch.GetElapsedTime(started).TotalSeconds:F6} s"));

    private Task FinishReplayPreparationAsync()
    {
        replayPreparationFinished = Stopwatch.GetTimestamp();
        return CompleteCacheValidationAsync();
    }

    private async Task CompleteCacheValidationAsync()
    {
        if (pendingCacheValidation is not { } pending)
            return;

        pendingCacheValidation = null;
        var (finished, hashStarted, hashFinished, messages) = await pending;
        foreach (var message in messages)
            log?.Invoke(message);
        log?.Invoke(FormattableString.Invariant(
            $"Outcome cache validation: {Stopwatch.GetElapsedTime(cacheValidationStarted, finished).TotalSeconds:F6} s"));
        if (replayPreparationFinished != 0 && hashFinished != 0)
        {
            var start = Math.Max(hashStarted, replayStarted);
            var end = Math.Max(start, Math.Min(hashFinished, replayPreparationFinished));
            var phase = reuseProjectBuild ? "project" : "replay";
            log?.Invoke(FormattableString.Invariant(
                $"Outcome cache {phase} preparation overlap: {Stopwatch.GetElapsedTime(start, end).TotalSeconds:F6} s"));
        }
    }

    private string InputPath(string path) => inputSnapshot?.Map(path) ?? path;

    public async Task<SourceList> DiscoverAsync(CancellationToken cancellation)
    {
        var production = baselineWorkspace.Map(InputPath(project));
        var captured = compilerReplay is { } replay && replaySnapshot is not null && replayCompilerSdk is { } server
            ? await replay.TryDiscoverAsync(server, cancellation)
            : null;
        UsedCapturedDiscovery = captured is not null;
        if (captured is null && cleanProjectInputs is null && baselinePending && !baselineAfterBuild &&
            (await ValidateDeferredBaselineAsync(cancellation))?.Outcome != Outcome.Passed)
            return new SourceList(new RunResult(Outcome.RunnerError, "Original baseline tests did not pass."), [], null, false);

        var (result, paths, targetPath) = editedProject is { } edited
            ? (new RunResult(Outcome.Passed), edited.Sources, edited.Target)
            : captured is null
                ? await DiscoverProjectAsync(production, cancellation)
                : (new RunResult(Outcome.Passed), captured.Sources, captured.TargetPath);
        if (result.Outcome == Outcome.Passed && inputSnapshot is { SkippedLinks: false } snapshot)
        {
            var started = Stopwatch.GetTimestamp();
            cachedAttribution = captured is not null && compilerReplay is { } plan &&
                replayCompilerSdk is { } sdk
                ? await plan.TryReadCacheAttributionAsync(sdk, cancellation)
                : null;
            var precheckStarted = Stopwatch.GetTimestamp();
            var baselineProject = baselineWorkspace.Map(InputPath(testProject));
            // Resolve all paths and read baseline outputs before the build workspace
            // can be restored. Only the immutable input snapshot and dependencies
            // may be hashed concurrently with switched project preparation.
            if (overlapCacheValidation && projectBuildSnapshot is { SkippedLinks: false })
            {
                cachedAttribution = editedProject?.Attribution ?? await OutcomeCache.TryEvaluateAttributionAsync(
                    baselineProject, testFramework, timeout, cancellation);
                if (editedProject is not null)
                    log?.Invoke("Reused edited baseline discovery and test attribution.");
                if (cachedAttribution?.TestAssembly is { } path && Path.IsPathFullyQualified(path) &&
                    Workspace.Contains(baselineWorkspace.Root, path) && File.Exists(path))
                    evaluatedTestTarget = path;
            }
            var overlap = overlapCacheValidation && (baselinePending || evaluatedTestTarget is not null) &&
                cachedAttribution is not null && cache!.CanDeferMiss(snapshot.Root, cancellation);
            if (overlapCacheValidation)
                log?.Invoke(FormattableString.Invariant(
                    $"Outcome cache precheck: {Stopwatch.GetElapsedTime(precheckStarted).TotalSeconds:F6} s"));
            var selectedAssembly = switchedTestAssembly is { } assembly ? baselineWorkspace.Map(InputPath(assembly)) : null;
            if (overlap)
            {
                cacheValidationStarted = Stopwatch.GetTimestamp();
                pendingCacheValidation = LoadDeferredAsync();
            }
            else
            {
                await cache!.LoadAsync(snapshot.Root, baselineWorkspace.Root, baselineProject, production,
                    targetPath, selectedAssembly, timeout, cancellation, cachedAttribution, log, testFramework: testFramework, evaluatedProject: reuseProjectBuild, productionSources: paths);
                LogCacheValidation(started);
            }

            async Task<(long Finished, long HashStarted, long HashFinished, List<string> Messages)> LoadDeferredAsync()
            {
                var messages = new List<string>();
                long hashStarted = 0, hashFinished = 0;
                // With captured attribution, LoadAsync reads the baseline outputs before yielding
                // to the fingerprint task. Replay can then modify only its build workspace.
                await cache!.LoadAsync(snapshot.Root, baselineWorkspace.Root, baselineProject, production,
                    targetPath, selectedAssembly, timeout, cancellation, cachedAttribution, messages.Add,
                    (begin, end) => (hashStarted, hashFinished) = (begin, end), testFramework, evaluatedProject: reuseProjectBuild, productionSources: paths);
                return (Stopwatch.GetTimestamp(), hashStarted, hashFinished, messages);
            }
        }
        productionTargetPath = targetPath;
        var files = new List<SourceFile>();
        var selectorGuardSources = new List<string>();
        originals.Clear();
        foreach (var source in paths)
        {
            cancellation.ThrowIfCancellationRequested();
            var relativePath = Path.GetRelativePath(baselineWorkspace.Root, source);
            var originalPath = Path.Combine(root, relativePath);
            var inputPath = InputPath(originalPath);
            if (!File.Exists(inputPath))
                continue;

            if (mutateFile is not null && !ProjectDiscovery.PathComparer.Equals(mutateFile, originalPath))
            {
                if (selector is not null)
                {
                    var guardSource = await File.ReadAllTextAsync(inputPath, cancellation);
                    if (guardSource.Contains("Environment", StringComparison.Ordinal) ||
                        guardSource.Contains(@"\u", StringComparison.Ordinal) ||
                        guardSource.Contains(@"\U", StringComparison.Ordinal))
                        selectorGuardSources.Add(guardSource);
                }
                continue;
            }

            var displayPath = relativePath.Replace(Path.DirectorySeparatorChar, '/');
            var content = await File.ReadAllTextAsync(inputPath, cancellation);
            originals.Add(originalPath);
            files.Add(new SourceFile(displayPath, content));
        }

        if (result.Outcome == Outcome.Passed && mutateFile is not null && files.Count == 0)
            result = new RunResult(Outcome.RunnerError, $"No mutable compiler input matches {mutateFile}.");
        return new SourceList(result, files, selector, selector is not null && cache is not null, SwitchedWorkers, selectorGuardSources, allOperators, coveragePath is not null, includeRelationalReversals);
    }

    public async Task<RunResult> EvaluateMutantAsync(int index, string mutatedSource, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        await CompleteCacheValidationAsync();
        try
        {
            using var workspace = new Workspace(inputSnapshot?.Root ?? root, cancellation);
            await File.WriteAllTextAsync(workspace.Map(InputPath(originals[index])), mutatedSource, cancellation);
            return await EvaluateAsync(workspace.Map(InputPath(testProject)), cancellation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return new RunResult(Outcome.RunnerError, ex.Message);
        }
    }

    public async Task<bool> PrepareSwitchedAsync(IReadOnlyList<InstrumentedFile> files, CancellationToken cancellation)
    {
        controlHits = null;
        xunitLauncher = null;
        nunitLauncher = null;
        nunitWorkspaces.Dispose();
        if (selector is null)
            return false;

        if (replaySnapshot is { } snapshot && replayCompilerSdk is { } server && compilerReplay is { } replay)
        {
            Workspace? original = null;
            Workspace? staged = null;
            try
            {
                if (pendingCacheValidation is not null)
                    replayStarted = Stopwatch.GetTimestamp();
                if (baselinePending)
                    original = new Workspace(baselineWorkspace.Root, cancellation, includeBuildOutputs: true);
                bool? replayed;
                bool compilerStopped;
                try
                {
                    baselineWorkspace.RestoreSnapshot(snapshot);
                    foreach (var file in files)
                        await File.WriteAllTextAsync(baselineWorkspace.Map(InputPath(originals[file.Index])),
                            file.Content, cancellation);

                    replayed = await replay.TryBuildAsync(server, timeout, cancellation, standaloneReplay,
                        pendingCacheValidation is null ? null : FinishReplayPreparationAsync, log);
                    CompilerReplayRejection = replay.Rejection;
                }
                finally
                {
                    compilerStopped = await TryStopCompilerAsync();
                }

                if (!compilerStopped)
                    CompilerReplayRejection = "The private compiler did not shut down before validation.";
                if (replayed == true && compilerStopped && original is not null)
                {
                    staged = new Workspace(baselineWorkspace.Root, cancellation, includeBuildOutputs: true);
                    baselineWorkspace.RestoreSnapshot(original);
                    original = null;
                    log?.Invoke("Shared compiler replay completed before baseline tests.");
                    if ((await ValidateDeferredBaselineAsync(cancellation))?.Outcome != Outcome.Passed)
                        return false;
                }
                var replayTemplate = staged ?? baselineWorkspace;
                if (replayed == true && compilerStopped && await ValidateReplayAsync(replayTemplate, cancellation))
                {
                    UsedCompilerReplay = true;
                    switchedWorkspace = replayTemplate;
                    staged = null;
                    return true;
                }
                CompilerReplayRejection ??= "The replay output or unselected control failed validation.";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                CompilerReplayRejection = ex.Message;
            }
            finally
            {
                staged?.Dispose();
                if (original is not null)
                {
                    using (original)
                        baselineWorkspace.RestoreSnapshot(original);
                }
            }
        }

        if (!reuseProjectBuild && (await ValidateDeferredBaselineAsync(cancellation)) is { Outcome: not Outcome.Passed })
            return false;

        if (coveragePath is null && projectBuildSnapshot is { SkippedLinks: false } projectSnapshot &&
            productionTargetPath is { } targetPath &&
            await TryPrepareIncrementalProjectAsync(projectSnapshot, targetPath, files, cancellation))
            return true;

        if (cleanProjectInputs is not null &&
            (await ValidateDeferredBaselineAsync(cancellation)) is { Outcome: not Outcome.Passed })
            return false;

        // A missing snapshot or rejected target can bypass the incremental build.
        if (coveragePath is null && cleanProjectInputs is not null && !await TryStopCompilerAsync())
            return false;

        if (pendingCacheValidation is not null && baselineAfterBuild)
            replayStarted = Stopwatch.GetTimestamp();
        else
            await CompleteCacheValidationAsync();
        Workspace? template = null;
        try
        {
            template = await TryReuseCoverageBuildAsync(files, cancellation);
            if (pendingCacheValidation is not null)
                await FinishReplayPreparationAsync();
            if (coveragePath is not null && compilerServer is not null)
            {
                if (!await TryStopCompilerAsync())
                    return false;
                log?.Invoke("Attributed compiler stopped before switched control.");
            }
            if (baselinePending && baselineAfterBuild &&
                (await ValidateDeferredBaselineAsync(cancellation))?.Outcome != Outcome.Passed)
                return false;
            var reusedCoverageBuild = template is not null;
            if (template is null)
            {
                var workspaceStarted = Stopwatch.GetTimestamp();
                template = new Workspace(inputSnapshot?.Root ?? root, cancellation);
                LogProfilePhase("Switched source workspace", workspaceStarted);
                if (switchedTestAssembly is { } assembly)
                {
                    // Custom output directories may already contain artifacts in the input.
                    var templateAssembly = template.Map(InputPath(assembly));
                    if (File.Exists(templateAssembly))
                        File.Delete(templateAssembly);
                }

                if (!await BuildInstrumentedAsync(template, files, skipRestore: false, cancellation))
                    return false;
            }

            if (directAssemblyLaunch)
                assemblyLauncher = await AssemblyTestLauncher.TryCreateAsync(
                    Path.GetDirectoryName(Path.Combine(template.Root, Path.GetRelativePath(root, testProject)))!, timeout, cancellation);

            // Run a control with every switch off in the same kind of private copy
            // used for mutants. Keep the compiled template pristine.
            var controlStarted = Stopwatch.GetTimestamp();
            using var control = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
            LogProfilePhase("Switched control workspace", controlStarted);
            var observed = coveragePath is null ? null : new List<ExecutedTest>();
            var result = await TestSwitchedAsync(template, control, cancellation, executedTests: observed);
            if (coveragePath is not null)
            {
                var matchesBaseline = result.Outcome == Outcome.Passed && observed is not null &&
                    baselineTests.Count > 0 && AttributedCoverage.SameTests(observed, baselineTests);
                if (reusedCoverageBuild && !matchesBaseline)
                    return false;
                if (reusedCoverageBuild)
                    log?.Invoke($"Reused attributed build matched {baselineTests.Count} original project tests.");
                if (matchesBaseline)
                {
                    try
                    {
                        if (AttributedCoverage.ReadHits(coveragePath) is { } hits)
                        {
                            if (reusedCoverageBuild && hits.Count > 0)
                                controlHits = hits.Keys.ToHashSet(StringComparer.Ordinal);
                            coveringTests = AttributedCoverage.AttributeHits(hits, baselineTests);
                            sharedCoverageTests = AttributedCoverage.SharedControl(coveringTests, baselineTests);
                            if (sharedCoverageTests is not null)
                                await FindSharedCoverageWitnessesAsync(template, coveragePath, hits, sharedCoverageTests, cancellation);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        log?.Invoke($"Coverage attribution unavailable: {ex.Message}");
                    }
                }

                if (result.Outcome != Outcome.Passed)
                {
                    using var fallback = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
                    result = await TestSwitchedAsync(template, fallback, cancellation, new(selector, "off"));
                }
                if (result.Outcome == Outcome.Passed && SwitchedWorkers == 2 && sharedCoverageTests is { } cohort)
                {
                    var filter = AttributedCoverage.Filter(cohort);
                    if (!await ValidateCoverageControlAsync(template, cohort, filter, cancellation))
                        sharedCoverageTests = null;
                    else if (xunitFrameworkLaunch && assemblyLauncher is not null && switchedTestAssembly is not null)
                    {
                        var candidate = new XunitLauncher(cohort);
                        using var independent = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
                        var target = independent.Map(Path.Combine(template.Root, Path.GetRelativePath(root, switchedTestAssembly)));
                        if (await candidate.TryRunAsync(target, new(selector, "off"), timeout, cancellation) is [])
                        {
                            xunitLauncher = candidate;
                            log?.Invoke($"xUnit control matched {cohort.Count} filtered tests.");
                        }
                    }
                }
                log?.Invoke($"Attributed coverage: {coveringTests?.Count ?? 0} mutants, {baselineTests.Count} baseline tests.");
            }
            if (result.Outcome != Outcome.Passed)
                return false;

            if (switchedTestAssembly is null)
                log?.Invoke("MSBuild switched project control passed.");
            switchedWorkspace = template;
            template = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return false;
        }
        finally
        {
            template?.Dispose();
        }
    }

    private async Task<bool> BuildInstrumentedAsync(Workspace template, IReadOnlyList<InstrumentedFile> files,
        bool skipRestore, CancellationToken cancellation)
    {
        foreach (var file in files)
        {
            var content = file.Content;
            if (coveragePath is not null)
                content += AttributedCoverage.ProbeSource(selector!, coveragePath, Path.GetFileNameWithoutExtension(switchedTestAssembly!));
            await File.WriteAllTextAsync(template.Map(InputPath(originals[file.Index])), content, cancellation);
        }

        var buildStarted = Stopwatch.GetTimestamp();
        var server = skipRestore && coveragePath is not null ? compilerServer : null;
        if (server is not null)
            log?.Invoke($"Attributed switched compiler pipe: {server.PipeName}");
        var build = await BuildAsync(template.Map(InputPath(testProject)), cancellation,
            rejectFrameworkTypeConflicts: true, server: server, skipRestore: skipRestore);
        if (coveragePath is not null)
            log?.Invoke(FormattableString.Invariant($"Switched build: {Stopwatch.GetElapsedTime(buildStarted).TotalSeconds:F6} s"));
        return build.Outcome == Outcome.Passed;
    }

    private async Task<Workspace?> TryReuseCoverageBuildAsync(IReadOnlyList<InstrumentedFile> files,
        CancellationToken cancellation)
    {
        if (coveragePath is null || selector is null || (baselineTests.Count == 0 && !baselinePending) ||
            projectBuildSnapshot is not { SkippedLinks: false } snapshot || baselineWorkspace.SkippedLinks ||
            productionTargetPath is not { } target || !Path.IsPathFullyQualified(target) ||
            !Workspace.Contains(baselineWorkspace.Root, target) || switchedTestAssembly is null)
            return null;

        try
        {
            // Deferred runs already have pristine intermediates at the original
            // paths and need the untouched snapshot for their baseline tests.
            if (!baselinePending)
                baselineWorkspace.RestoreSnapshot(snapshot);
            var assembly = baselineWorkspace.Map(InputPath(switchedTestAssembly));
            var testBuild = await AttributedCoverage.TestBuild.CaptureAsync(
                baselineWorkspace.Map(InputPath(testProject)), assembly, cancellation);
            if (testBuild is null)
                return null;
            // MSBuild must repopulate the selected output from its intermediate assembly.
            File.Delete(assembly);
            if (!await BuildInstrumentedAsync(baselineWorkspace, files, skipRestore: true, cancellation) ||
                !await testBuild.VerifyAsync(target, selector, cancellation))
                return null;

            // Keep the marker directory outside the immutable switched template.
            return new Workspace(baselineWorkspace.Root, cancellation, includeBuildOutputs: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            log?.Invoke($"Attributed build reuse unavailable: {ex.Message}");
            return null;
        }
    }

    private async Task<bool> TryPrepareIncrementalProjectAsync(Workspace snapshot, string targetPath,
        IReadOnlyList<InstrumentedFile> files, CancellationToken cancellation)
    {
        if (!Path.IsPathFullyQualified(targetPath) || !Workspace.Contains(baselineWorkspace.Root, targetPath))
            return false;

        try
        {
            var privateProject = baselineWorkspace.Map(InputPath(testProject));
            var testTarget = evaluatedTestTarget ?? await QueryTargetPathAsync(privateProject, testFramework, cancellation);
            if (evaluatedTestTarget is not null)
                log?.Invoke("Reused evaluated test target for switched project.");
            if (testTarget is null)
                return false;

            // The snapshot predates the original test run and is consumed by RestoreSnapshot.
            var originalFingerprint = nunitFrameworkLaunch && (baselinePending || baselineTests.Count > 0) &&
                Workspace.Contains(baselineWorkspace.Root, testTarget)
                ? await NUnitLauncher.TestFingerprintAsync(snapshot.Map(testTarget), cancellation) : null;
            var restoreStarted = Stopwatch.GetTimestamp();
            if (pendingCacheValidation is not null)
                replayStarted = restoreStarted;
            if (!baselinePending)
            {
                baselineWorkspace.RestoreSnapshot(snapshot);
                LogProfilePhase("Restore baseline build snapshot", restoreStarted);
            }
            foreach (var file in files)
                await File.WriteAllTextAsync(baselineWorkspace.Map(InputPath(originals[file.Index])), file.Content, cancellation);

            var server = ProjectDiscovery.PathComparer.Equals(cleanProjectInputs?.Test, testTarget) ? compilerServer : null;
            if (server is not null)
                log?.Invoke($"NUnit switched compiler pipe: {server.PipeName}");
            var build = await BuildAsync(privateProject, cancellation, rejectFrameworkTypeConflicts: true,
                server: server, skipRestore: true);
            if (cleanProjectInputs is not null && compilerServer is not null)
            {
                if (!await TryStopCompilerAsync())
                    return false;
                log?.Invoke("NUnit compiler stopped before switched control.");
                if (baselinePending)
                {
                    if (build.Outcome != Outcome.Passed)
                        return false;
                    // Keep both builds at their original absolute paths when running tests.
                    using var instrumented = new Workspace(baselineWorkspace.Root, cancellation, includeBuildOutputs: true);
                    if (instrumented.SkippedLinks ||
                        (await ValidateDeferredBaselineAsync(cancellation))?.Outcome != Outcome.Passed)
                        return false;
                    baselineWorkspace.RestoreSnapshot(instrumented);
                }
            }
            if (pendingCacheValidation is not null)
                await FinishReplayPreparationAsync();
            var testDependency = Path.Combine(Path.GetDirectoryName(testTarget)!, Path.GetFileName(targetPath));
            if (build.Outcome != Outcome.Passed || !File.Exists(testTarget) || !File.Exists(testDependency))
            {
                if (build.Details is { } details)
                    log?.Invoke($"Incremental switched MSBuild failed: {details}");
                return false;
            }

            var bytes = await File.ReadAllBytesAsync(testDependency, cancellation);
            var productionBytes = await File.ReadAllBytesAsync(targetPath, cancellation);
            if (bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(selector!)) < 0 ||
                !bytes.AsSpan().SequenceEqual(productionBytes))
                return false;

            var verifiedInputs = nunitFrameworkLaunch && originalFingerprint is not null &&
                originalFingerprint == await NUnitLauncher.TestFingerprintAsync(testTarget, cancellation);
            var verifiedControl = false;
            if (verifiedInputs && ProjectDiscovery.PathComparer.Equals(cleanProjectInputs?.Test, testTarget))
            {
                var started = Stopwatch.GetTimestamp();
                verifiedControl = await TryNUnitControlAsync(testTarget, baselineTests, cancellation);
                if (verifiedControl)
                {
                    LogSwitchedTestTime(null, started);
                    log?.Invoke("Switched NUnit control verified against the original project inventory.");
                }
            }

            if (!verifiedControl && !await TryProjectControlAsync(privateProject, testTarget,
                    verifiedInputs && cleanProjectInputs is null, cancellation))
                return false;

            log?.Invoke("MSBuild reused baseline build for switched project.");
            log?.Invoke("MSBuild switched project control passed.");
            switchedWorkspace = baselineWorkspace;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            log?.Invoke($"Incremental switched project unavailable: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> TryNUnitControlAsync(string target, List<ExecutedTest> tests, CancellationToken cancellation)
    {
        if (!nunitFrameworkLaunch || tests.Count == 0 || tests.Any(test => test.NUnitName is null))
            return false;
        var candidate = new NUnitLauncher(target, tests);
        using var independent = new Workspace(baselineWorkspace.Root, cancellation, includeBuildOutputs: true);
        var control = candidate.TryRunAsync(independent, null, timeout, cancellation);
        if (SwitchedWorkers == 1 && cleanProjectInputs is not null)
            nunitWorkspaces.Prepare(baselineWorkspace.Root, cancellation);
        if (await control is not { Outcome: Outcome.Passed })
            return false;
        nunitLauncher = candidate;
        log?.Invoke($"NUnit framework control matched {tests.Count} project tests.");
        return true;
    }

    private async Task<bool> TryProjectControlAsync(string privateProject, string testTarget, bool verifiedInputs,
        CancellationToken cancellation)
    {
        var controlStarted = Stopwatch.GetTimestamp();
        using var control = new Workspace(baselineWorkspace.Root, cancellation, includeBuildOutputs: true);
        LogProfilePhase("Switched control workspace", controlStarted);
        var tests = directAssemblyLaunch || nunitFrameworkLaunch ? new List<ExecutedTest>() : null;
        if ((await TestSwitchedAsync(baselineWorkspace, control, cancellation, executedTests: tests)).Outcome != Outcome.Passed)
            return false;
        if (nunitFrameworkLaunch && tests is not null)
        {
            if (tests.Count > 0 && baselineTests.Count > 0 && !AttributedCoverage.SameTests(tests, baselineTests))
                return false;
            if (verifiedInputs && tests.Count > 0 && baselineTests.Count > 0)
                await TryNUnitControlAsync(testTarget, baselineTests, cancellation);
        }
        else if (directAssemblyLaunch && tests is { Count: > 0 } && await AssemblyTestLauncher.TryCreateAsync(
                Path.GetDirectoryName(privateProject)!, timeout, cancellation) is { } launcher)
        {
            assemblyLauncher = launcher;
            projectTestSuite = (testTarget, tests);
        }

        return true;
    }

    internal static async Task<bool> ContainsSwitchAsync(Workspace template, string target, string id,
        CancellationToken cancellation)
    {
        // The deferred baseline restores the original DLL at target. Inspect
        // the immutable instrumented copy from which each test workspace is made.
        if (!Workspace.Contains(template.SourceRoot, target))
            return false;
        var assembly = template.Map(target);
        return File.Exists(assembly) &&
            (await File.ReadAllBytesAsync(assembly, cancellation)).AsSpan().IndexOf(Encoding.Unicode.GetBytes(id)) >= 0;
    }

    public bool CanQueueCoverage => xunitLauncher is not null && controlHits is not null;

    public IReadOnlyList<string> CoverageBatchIds() => sharedCoverageTests is not null &&
        coveringTests is not null ? [.. coveringTests.Keys, .. sharedCoverageWitnesses] : [];

    public async Task<RunResult?> EvaluateSwitchedAsync(string id, CancellationToken cancellation,
        bool filteredOnly = false, bool skipCoverage = false, bool prepareNext = false)
    {
        if (switchedWorkspace is not { } template || selector is null)
            return null;

        try
        {
            var covered = coveringTests?.GetValueOrDefault(id);
            var witness = sharedCoverageWitnesses.Contains(id) ? sharedCoverageTests : null;
            if (!skipCoverage && (covered ?? witness) is { } eligible)
            {
                var selected = sharedCoverageTests ?? eligible;
                var filter = AttributedCoverage.Filter(selected);
                var validated = filteredOnly
                    ? sharedCoverageTests is not null && validatedFilters.GetValueOrDefault(filter)
                    : await ValidateCoverageControlAsync(template, selected, filter, cancellation);
                if (!validated && !filteredOnly && sharedCoverageTests is not null && covered is not null)
                {
                    selected = covered;
                    filter = AttributedCoverage.Filter(selected);
                    validated = await ValidateCoverageControlAsync(template, selected, filter, cancellation);
                }
                if (validated)
                {
                    using var filteredWorkspace = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
                    var observed = new List<ExecutedTest>();
                    var failed = new List<ExecutedTest>();
                    var filtered = await TestSwitchedAsync(template, filteredWorkspace, cancellation, new(selector, id),
                        executedTests: observed, filter: filter, failedTests: failed);
                    // The unchanged filtered control passed this exact cohort. A
                    // witnessed failure is enough for a kill. All other outcomes
                    // still require the full suite.
                    if (filtered.Outcome == Outcome.TestFailed && AttributedCoverage.SameTests(observed, selected) &&
                        failed.Any(eligible.Contains))
                    {
                        log?.Invoke($"Selected {selected.Count} of {baselineTests.Count} tests for {id}");
                        return filtered;
                    }
                }
            }

            if (filteredOnly)
                return null;

            var workspaceStarted = Stopwatch.GetTimestamp();
            // Missing control markers alone are insufficient. Verify the switch is
            // in the compiled product and repeat coverage with the mutant enabled.
            var verification = $"{coveragePath}-verify-{id}";
            var verify = controlHits is not null && !controlHits.Contains(id) &&
                !sharedCoverageWitnesses.Contains(id) && !Path.Exists(verification) &&
                productionTargetPath is { } target &&
                await ContainsSwitchAsync(template, target, id, cancellation);
            if (verify && baselineAfterBuild && xunitLauncher is not null && switchedTestAssembly is { } assembly)
            {
                using var independent = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
                var targetAssembly = independent.Map(Path.Combine(template.Root, Path.GetRelativePath(root, assembly)));
                var full = new XunitLauncher(baselineTests);
                var started = Stopwatch.GetTimestamp();
                var passed = await full.TryRunAsync(targetAssembly, new(selector, "~" + id), timeout, cancellation, full: true);
                var finished = Stopwatch.GetTimestamp();
                var repeated = AttributedCoverage.ReadHits(verification);
                if (passed is [] && repeated is not null &&
                    controlHits!.Count > 0 && controlHits.SetEquals(repeated.Keys))
                {
                    var elapsed = Stopwatch.GetElapsedTime(started, finished).TotalSeconds;
                    log?.Invoke($"xUnit verification matched {baselineTests.Count} tests for {id}.");
                    log?.Invoke($"Test cases executed: {baselineTests.Count} (full).");
                    log?.Invoke(FormattableString.Invariant($"Coverage test phase: full mutant, {elapsed:F6} s."));
                    log?.Invoke(FormattableString.Invariant($"Full test window: {id}, {started}, {finished}, {Stopwatch.Frequency}."));
                    LogSwitchedTestTime(new(selector, "~" + id), started, finished);
                    log?.Invoke($"Verified uncovered {id} with {baselineTests.Count} passing tests.");
                    return new RunResult(Outcome.NoCoverage, "Full suite passed without reaching the selected edit.");
                }
                // A direct hit rules out reporting this edit as uncovered even if VSTest misses it.
                if (repeated is null || repeated.ContainsKey(id))
                    verify = false;
                // VSTest must produce all its own coverage evidence on retry.
                if (Directory.Exists(verification))
                    Directory.Move(verification, verification + "-discarded");
                log?.Invoke("Retrying full xUnit verification through VSTest.");
            }
            var serialNUnit = SwitchedWorkers == 1 && nunitLauncher is not null && cleanProjectInputs is not null;
            var prepared = serialNUnit ? nunitWorkspaces.Take(template.Root) : null;
            using var workspace = prepared ?? new Workspace(template.Root, cancellation, includeBuildOutputs: true);
            if (prepared is not null)
                log?.Invoke($"Prepared NUnit workspace consumed {id}");
            LogProfilePhase("Switched mutant workspace", workspaceStarted);
            var observedFull = verify ? new List<ExecutedTest>() : null;
            var execution = TestSwitchedAsync(template, workspace, cancellation, new(selector, verify ? "~" + id : id),
                useDirectPlan: UsedCompilerReplay, executedTests: observedFull);
            if (serialNUnit && prepareNext)
                nunitWorkspaces.Prepare(template.Root, cancellation);
            var result = await execution;
            if (result.Outcome == Outcome.Passed && observedFull is not null &&
                AttributedCoverage.ConfirmUncovered(id, controlHits!, verification, baselineTests, observedFull))
            {
                log?.Invoke($"Verified uncovered {id} with {observedFull.Count} passing tests.");
                return new RunResult(Outcome.NoCoverage, "Full suite passed without reaching the selected edit.");
            }
            return result.Outcome is Outcome.Passed or Outcome.TestFailed ? result : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return null;
        }
    }

    private async Task FindSharedCoverageWitnessesAsync(Workspace template, string markerPath,
        Dictionary<string, HashSet<string>> initialHits, IReadOnlyList<ExecutedTest> cohort, CancellationToken cancellation)
    {
        var candidates = initialHits.Where(pair => !coveringTests!.ContainsKey(pair.Key) &&
            !pair.Value.Contains("static-initialization")).Select(pair => pair.Key).ToArray();
        if (candidates.Length == 0)
            return;

        // Read a fresh set of markers from the filtered control. Hits here only
        // establish that the cohort exercises the mutant, so a passing filtered
        // mutation run still falls through to the full suite.
        Directory.Move(markerPath, $"{markerPath}-initial");
        var observed = new List<ExecutedTest>();
        using var insideWorkspace = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
        var filter = AttributedCoverage.Filter(cohort);
        var inside = await TestSwitchedAsync(template, insideWorkspace, cancellation,
            executedTests: observed, filter: filter);
        if (inside.Outcome != Outcome.Passed || !AttributedCoverage.SameTests(observed, cohort) ||
            AttributedCoverage.ReadHits(markerPath) is not { } insideHits)
            return;

        // A filtered control can disprove a full-suite miss.
        if (controlHits is not null && !controlHits.IsSupersetOf(insideHits.Keys))
            controlHits = null;

        validatedFilters[filter] = true;
        foreach (var id in candidates)
        {
            if (insideHits.TryGetValue(id, out var hits) && !hits.Contains("static-initialization"))
            {
                sharedCoverageWitnesses.Add(id);
                log?.Invoke($"Coverage cohort hit {id} ({cohort.Count} test cases).");
            }
        }
    }

    private async Task<bool> ValidateCoverageControlAsync(Workspace template, IReadOnlyList<ExecutedTest> expected,
        string filter, CancellationToken cancellation)
    {
        if (validatedFilters.TryGetValue(filter, out var validated))
            return validated;

        using var control = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
        var observed = new List<ExecutedTest>();
        var result = await TestSwitchedAsync(template, control, cancellation, new(selector!, "off"),
            executedTests: observed, filter: filter);
        validated = result.Outcome == Outcome.Passed && AttributedCoverage.SameTests(observed, expected);
        validatedFilters.Add(filter, validated);
        return validated;
    }

    private async Task<bool> ValidateReplayAsync(Workspace template, CancellationToken cancellation)
    {
        var testAssembly = Path.Combine(template.Root, Path.GetRelativePath(root, switchedTestAssembly!));
        var production = Path.Combine(Path.GetDirectoryName(testAssembly)!,
            Path.GetFileNameWithoutExtension(project) + ".dll");
        if (!File.Exists(production) ||
            (await File.ReadAllBytesAsync(production, cancellation)).AsSpan()
                .IndexOf(Encoding.Unicode.GetBytes(selector!)) < 0)
            return false;

        using var control = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
        return (await TestSwitchedAsync(template, control, cancellation, useDirectPlan: true)).Outcome == Outcome.Passed;
    }

    public async Task<bool> TryStopCompilerAsync()
    {
        if (compilerServer is not { } server)
            return true;

        try
        {
            await server.DisposeAsync();
            compilerServer = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            log?.Invoke($"Private compiler cleanup failed: {ex.Message}");
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        using var prepared = nunitWorkspaces;
        using var artifactLease = projectArtifacts;
        using var snapshot = inputSnapshot;
        using var baseline = baselineWorkspace;
        using var replayInputs = replaySnapshot;
        using var projectSnapshot = projectBuildSnapshot;
        using var replay = compilerReplay;
        using var switched = switchedWorkspace;
        try
        {
            await CompleteCacheValidationAsync();
        }
        catch (OperationCanceledException)
        {
            // A canceled fingerprint must finish before the snapshot is deleted.
        }
        finally
        {
            await TryStopCompilerAsync();
        }
    }

    private async Task<(RunResult Result, string[] Paths, string? TargetPath)> DiscoverProjectAsync(
        string production, CancellationToken cancellation)
    {
        if (cleanProjectInputs is { } inputs &&
            inputs.Sources.Contains(baselineWorkspace.Map(mutateFile!), ProjectDiscovery.PathComparer))
        {
            evaluatedTestTarget = inputs.Test;
            log?.Invoke("Captured clean project sources and targets during baseline compilation.");
            return (new RunResult(Outcome.Passed), inputs.Sources, inputs.Production);
        }

        if (coveragePath is not null || cache is not null || !singleBuildNode || projectBuildSnapshot is null ||
            !(directAssemblyLaunch || nunitFrameworkLaunch))
            return await DiscoverSourcesAsync(production, baselineWorkspace.Root, cancellation);

        // These are evaluation-only queries against the same completed baseline.
        // Join both before restoring the snapshot or writing any switched sources.
        var discovery = DiscoverSourcesAsync(production, baselineWorkspace.Root, cancellation);
        var target = QueryTargetPathAsync(baselineWorkspace.Map(InputPath(testProject)), testFramework, cancellation);
        await Task.WhenAll(discovery, target);
        if (await target is { } path && File.Exists(path))
        {
            evaluatedTestTarget = path;
            log?.Invoke("Resolved clean test target alongside production discovery.");
        }
        return await discovery;
    }

    private async Task<(RunResult Result, string[] Paths, string? TargetPath)> DiscoverSourcesAsync(
        string project, string workspace, CancellationToken cancellation)
    {
        var propertiesToQuery = cache is null && !reuseProjectBuild ? "TargetFrameworks" : "TargetFrameworks,TargetPath";
        string[] arguments = ["msbuild", project, "-nologo", $"-getProperty:{propertiesToQuery}", "-getItem:Compile"];
        if (projectFramework is not null)
            arguments = [.. arguments, $"-property:TargetFramework={projectFramework}"];
        var process = await DotnetProcess.RunAsync(Path.GetDirectoryName(project)!, timeout, cancellation, arguments);
        if (process.TimedOut)
            return (new RunResult(Outcome.TimedOut, "Production source discovery timed out."), [], null);
        if (process.ExitCode != 0)
            return (new RunResult(Outcome.RunnerError, process.Diagnostics), [], null);

        try
        {
            using var document = JsonDocument.Parse(process.Output);
            var properties = document.RootElement.GetProperty("Properties");
            var frameworks = properties.GetProperty("TargetFrameworks").GetString();
            if (projectFramework is null && !string.IsNullOrWhiteSpace(frameworks))
                return (new RunResult(Outcome.RunnerError, "Use --project-framework to select a production target."), [], null);
            if (projectFramework is not null && !string.IsNullOrWhiteSpace(frameworks) &&
                !frameworks.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Contains(projectFramework, StringComparer.OrdinalIgnoreCase))
                return (new RunResult(Outcome.RunnerError, $"Production project does not target {projectFramework}."), [], null);

            var paths = document.RootElement.GetProperty("Items").GetProperty("Compile").EnumerateArray()
                .Select(item => item.GetProperty("FullPath").GetString()!)
                .Where(path => Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase))
                .Distinct()
                .Order(StringComparer.Ordinal)
                .ToArray();
            var externalSource = paths.FirstOrDefault(path => !Workspace.Contains(workspace, path));
            if (externalSource is not null)
                return (new RunResult(Outcome.RunnerError, $"Production source is outside the workspace: {externalSource}"), [], null);

            var targetPath = properties.TryGetProperty("TargetPath", out var target) ? target.GetString() : null;
            return (new RunResult(Outcome.Passed), paths, targetPath);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return (new RunResult(Outcome.RunnerError, $"Invalid MSBuild source list: {ex.Message}"), [], null);
        }
    }

    private async Task<RunResult> EvaluateAsync(string testProject, CancellationToken cancellation, List<ExecutedTest>? executedTests = null)
    {
        var build = await BuildAsync(testProject, cancellation);
        return build.Outcome == Outcome.Passed ? await TestAsync(testProject, cancellation, executedTests: executedTests) : build;
    }

    internal static bool CanLimitCompilerHeap(Func<string, string?> read, bool attributed = false) =>
        (!attributed || read("RMUT_LIMIT_ATTRIBUTED_BUILD_HEAP") == "1") &&
        new[] { "DOTNET_", "COMPlus_" }.All(prefix =>
            new[] { "", "SOH", "LOH", "POH" }.All(heap =>
                read(prefix + "GCHeapHardLimit" + heap) is null &&
                read(prefix + "GCHeapHardLimit" + heap + "Percent") is null));

    private async Task<RunResult> BuildAsync(string testProject, CancellationToken cancellation,
        bool rejectFrameworkTypeConflicts = false, CompilerReplay? capture = null, CompilerServer? server = null, bool skipRestore = false,
        ProjectDiscovery? discovery = null)
    {
        string[] arguments = server is null
            ? ["build", testProject, "--disable-build-servers", "--nologo"]
            : ["build", testProject, "--nologo", .. server.BuildArguments];
        if (testFramework is not null)
            arguments = [.. arguments, "--framework", testFramework];
        if (capture is not null)
            arguments = [.. arguments, .. capture.CaptureArguments];
        if (discovery is not null)
            arguments = [.. arguments, discovery.Argument];
        var environment = server is null ? null : new Dictionary<string, string>
        {
            ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
            ["MSBUILDUSESERVER"] = "0",
            ["MSBUILDDISABLENODEREUSE"] = "1"
        };
        var nunitRebuild = skipRestore && baselinePending && cleanProjectInputs is not null &&
            nunitFrameworkLaunch && server is not null && server == compilerServer;
        var privateNUnit = discovery is not null || nunitRebuild;
        if (environment is not null && (privateNUnit || (singleBuildNode && coveragePath is not null)))
        {
            // The private compiler serves one project at a time. Avoid reserving
            // a server GC heap per processor for this short-lived build.
            SetDefault("GCHeapCount", "1");
            // NUnit builds already have separate heap caps. Let the runtime
            // schedule collections within those limits during compilation.
            if (!privateNUnit)
                SetDefault("GCConserveMemory", "5");

            void SetDefault(string key, string value)
            {
                if (Environment.GetEnvironmentVariable($"DOTNET_{key}") is null &&
                    Environment.GetEnvironmentVariable($"COMPlus_{key}") is null)
                    environment[$"DOTNET_{key}"] = value;
            }
        }
        // The private NUnit compiler lives for only two builds.
        if (privateNUnit && environment is not null &&
            Environment.GetEnvironmentVariable("DOTNET_TieredPGO") is null &&
            Environment.GetEnvironmentVariable("COMPlus_TieredPGO") is null)
        {
            environment["DOTNET_TieredPGO"] = "0";
            log?.Invoke(nunitRebuild ? "Private NUnit rebuild dynamic PGO disabled." :
                "Private NUnit baseline build dynamic PGO disabled.");
        }
        if (privateNUnit && environment is not null &&
            CanLimitCompilerHeap(Environment.GetEnvironmentVariable))
        {
            // Build processes only. Tests and standalone retries inherit the caller's settings.
            // The no-restore MSBuild client reuses the already running compiler.
            environment["DOTNET_GCHeapHardLimit"] = nunitRebuild ? "0x4000000" : "0x8000000";
            log?.Invoke(nunitRebuild ? "Private NUnit rebuild heap limit: 64 MiB per process." :
                "Private NUnit baseline build heap limit: 128 MiB per process.");
        }
        else if (!privateNUnit && environment is not null && singleBuildNode && coveragePath is not null &&
            CanLimitCompilerHeap(Environment.GetEnvironmentVariable, attributed: true))
        {
            environment["DOTNET_GCHeapHardLimit"] = "0xA000000";
            log?.Invoke("Private attributed build heap limit: 160 MiB per process.");
        }
        if (rejectFrameworkTypeConflicts)
            arguments = [.. arguments, "-warnaserror:CS0436"];
        var directory = Path.GetDirectoryName(testProject)!;
        var remaining = timeout;
        var usedSeparateRestore = separateRestore && capture is not null && server is not null;
        if (usedSeparateRestore)
        {
            var started = Stopwatch.GetTimestamp();
            var restore = await DotnetProcess.RunAsync(directory, timeout, cancellation, environment,
                ["restore", testProject, "--nologo", .. server!.BuildArguments, .. capture!.CaptureArguments]);
            if (restore.TimedOut)
                return new RunResult(Outcome.TimedOut, "Restore timed out.");
            if (restore.ExitCode != 0)
                return new RunResult(Outcome.BuildFailed, restore.Diagnostics);
            var elapsed = Stopwatch.GetElapsedTime(started);
            log?.Invoke(FormattableString.Invariant($"Original baseline restore: {elapsed.TotalSeconds:F6} s"));
            remaining -= elapsed;
            if (remaining <= TimeSpan.Zero)
                return new RunResult(Outcome.TimedOut, "Baseline build timed out after restore.");
            arguments = [.. arguments, "--no-restore"];
        }

        if (singleBuildNode)
        {
            arguments = [.. arguments, "-maxcpucount:1"];
            log?.Invoke("MSBuild limited to one build node.");
        }
        if (skipRestore)
            arguments = [.. arguments, "--no-restore"];
        if (profilePhases)
            arguments = [.. arguments, "-clp:PerformanceSummary", "--tl:off", "--verbosity", "normal"];
        var buildStarted = Stopwatch.GetTimestamp();
        var build = await DotnetProcess.RunAsync(directory, remaining, cancellation, environment, arguments);
        if (profilePhases)
        {
            LogProfilePhase(rejectFrameworkTypeConflicts ? "Switched MSBuild" : "Original MSBuild", buildStarted);
            log?.Invoke(build.Output);
        }
        if (capture is not null)
            log?.Invoke(FormattableString.Invariant(
                $"Original baseline build: {Stopwatch.GetElapsedTime(buildStarted).TotalSeconds:F6} s"));
        if (!build.TimedOut && build.ExitCode == 0 && usedSeparateRestore)
            log?.Invoke("Separate baseline restore used.");
        if (build.TimedOut)
            return new RunResult(Outcome.TimedOut, "Build timed out.");
        return build.ExitCode == 0 ? new RunResult(Outcome.Passed) : new RunResult(Outcome.BuildFailed, build.Diagnostics);
    }

    private async Task<RunResult> TestSwitchedAsync(Workspace template, Workspace workspace,
        CancellationToken cancellation, KeyValuePair<string, string>? selection = null, bool useDirectPlan = false, List<ExecutedTest>? executedTests = null, string? filter = null, List<ExecutedTest>? failedTests = null)
    {
        var privateProject = workspace.Map(Path.Combine(template.Root, Path.GetRelativePath(root, testProject)));
        var privateAssembly = switchedTestAssembly is null ? null :
            workspace.Map(Path.Combine(template.Root, Path.GetRelativePath(root, switchedTestAssembly)));
        if (privateAssembly is not null && !File.Exists(privateAssembly))
            return new RunResult(Outcome.RunnerError, "Switched test assembly is missing from the build copy.");

        BaselineTestPlan? direct = null;
        if (useDirectPlan && directTestPlan is { } plan && privateAssembly is not null &&
            File.Exists(Path.ChangeExtension(privateAssembly, ".deps.json")) &&
            File.Exists(Path.ChangeExtension(privateAssembly, ".runtimeconfig.json")))
        {
            direct = plan with { Assembly = privateAssembly };
            log?.Invoke(selection is null ? "Guarded direct switched control used." : "Guarded direct switched mutant used.");
        }
        var started = Stopwatch.GetTimestamp();
        // The project shortcuts validate their own inventory. Requests for
        // per-test coverage evidence must use a launcher that returns it.
        if (executedTests is null && selection is not null && nunitLauncher is { } nunit)
        {
            if (await nunit.TryRunAsync(workspace, selection, timeout, cancellation) is { } resultFromNUnit)
            {
                log?.Invoke("NUnit framework mutant matched the complete project suite.");
                LogSwitchedTestTime(selection, started);
                return resultFromNUnit;
            }
            // Never reuse a directory touched by a failed or incomplete host.
            nunitLauncher = null;
            log?.Invoke("NUnit framework result unavailable. Retrying through the project.");
            using var clean = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
            return await TestSwitchedAsync(template, clean, cancellation, selection);
        }
        if (executedTests is null && selection is not null &&
            projectTestSuite is { } suite && assemblyLauncher is { } projectLauncher)
        {
            var observed = new List<ExecutedTest>();
            var assembly = workspace.Map(suite.Assembly);
            if (File.Exists(assembly) && File.Exists(Path.ChangeExtension(assembly, ".deps.json")) &&
                File.Exists(Path.ChangeExtension(assembly, ".runtimeconfig.json")))
            {
                var launched = await TestAsync(privateProject, cancellation, selection, assembly,
                    executedTests: observed, launcher: projectLauncher, launchFramework: ".NETCoreApp,Version=v10.0");
                if (launched.Outcome is Outcome.Passed or Outcome.TestFailed &&
                    AttributedCoverage.SameTests(observed, suite.Tests))
                {
                    log?.Invoke("Direct project mutant matched the complete switched control suite.");
                    LogSwitchedTestTime(selection, started);
                    return launched;
                }
            }

            // A direct run can have written files. Retry through the project in
            // a new copy, and use the project path for subsequent mutants.
            projectTestSuite = null;
            using var clean = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
            return await TestSwitchedAsync(template, clean, cancellation, selection);
        }

        var launcher = filter is not null && privateAssembly is not null
            ? assemblyLauncher : null;
        RunResult result;
        if (xunitLauncher is { } xunit && selection is { } active && filter == xunit.Filter &&
            privateAssembly is not null && executedTests is not null && failedTests is not null &&
            sharedCoverageTests is { } cohort)
        {
            var failures = await xunit.TryRunAsync(privateAssembly, active, timeout, cancellation);
            if (failures is null)
            {
                Interlocked.CompareExchange(ref xunitLauncher, null, xunit);
                log?.Invoke("xUnit result unavailable. Retrying filtered tests through VSTest.");
                using var clean = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
                return await TestSwitchedAsync(template, clean, cancellation, selection, useDirectPlan,
                    executedTests, filter, failedTests);
            }
            executedTests.AddRange(cohort);
            failedTests.AddRange(failures);
            log?.Invoke($"Test cases executed: {cohort.Count} (attributed).");
            log?.Invoke($"xUnit filtered mutant matched {cohort.Count} tests for {active.Value}.");
            result = failures.Length == 0 ? new RunResult(Outcome.Passed) :
                new RunResult(Outcome.TestFailed, string.Join(Environment.NewLine, failures.Select(t => t.DisplayName)));
        }
        else
            result = await TestAsync(privateProject, cancellation, selection, privateAssembly, direct, executedTests,
                filter, failedTests, launcher);
        if (launcher is not null && result.Outcome is Outcome.RunnerError or Outcome.TimedOut)
            Interlocked.CompareExchange(ref assemblyLauncher, null, launcher);
        var finished = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(started, finished).TotalSeconds;
        if (coveragePath is not null)
        {
            var phase = (filter is not null, selection?.Value) switch
            {
                (true, null or "off") => "filtered control",
                (true, _) => "filtered mutant",
                (false, null) => "coverage control",
                (false, "off") => "fallback control",
                _ => "full mutant",
            };
            log?.Invoke(FormattableString.Invariant($"Coverage test phase: {phase}, {elapsed:F6} s."));
            if (phase == "full mutant" && selection is { } full)
                log?.Invoke(FormattableString.Invariant($"Full test window: {full.Value.TrimStart('~')}, {started}, {finished}, {Stopwatch.Frequency}."));
            if (phase == "filtered mutant" && selection is { } mutant)
                log?.Invoke(FormattableString.Invariant($"Filtered test window: {mutant.Value}, {started}, {finished}, {Stopwatch.Frequency}."));
        }
        LogSwitchedTestTime(selection, started, finished);
        return result;
    }

    private void LogSwitchedTestTime(KeyValuePair<string, string>? selection, long started, long? finished = null)
    {
        var stage = selection is null ? "control" : "mutant";
        var elapsed = Stopwatch.GetElapsedTime(started, finished ?? Stopwatch.GetTimestamp()).TotalSeconds;
        log?.Invoke(FormattableString.Invariant($"Switched {stage} test: {elapsed:F6} s"));
    }

    private async Task<RunResult> TestAsync(string testProject, CancellationToken cancellation,
        KeyValuePair<string, string>? selection = null, string? assembly = null, BaselineTestPlan? baseline = null,
        List<ExecutedTest>? executedTests = null, string? filter = null, List<ExecutedTest>? failedTests = null,
        AssemblyTestLauncher? launcher = null, string? launchFramework = null)
    {
        var directory = Path.GetDirectoryName(testProject)!;
        var results = Path.Combine(directory, "TestResults", Guid.NewGuid().ToString("N"));
        string[] arguments = assembly is null
            ? ["test", testProject, "--no-build", "--no-restore",
                "--logger", "trx;LogFilePrefix=rm", "--results-directory", results]
            : ["test", assembly, "--logger", "trx;LogFilePrefix=rm", "--results-directory", results];
        if (assembly is null && testFramework is not null)
            arguments = [.. arguments, "--framework", testFramework];
        if (baseline is { } plan)
            arguments = ["exec", plan.Console, plan.Assembly, "--logger:trx;LogFilePrefix=rm", $"--resultsdirectory:{results}",
                $"--framework:{plan.Framework}", "--logger:Console;Verbosity=minimal", "--nologo",
                "--artifactsProcessingMode-collect", $"--testSessionCorrelationId:{Environment.ProcessId}_{Guid.NewGuid()}"];
        if (selection is { } selector)
            arguments = baseline is null
                ? [.. arguments, "--environment", $"{selector.Key}={selector.Value}"]
                : [.. arguments, $"--environment:{selector.Key}={selector.Value}"];
        if (filter is not null)
            arguments = [.. arguments, "--filter", filter];
        // Inspect the settings actually sent to testhost, including values
        // supplied by imports and targets that only execute during dotnet test.
        string? controlTrace = null;
        if (nunitFrameworkLaunch && executedTests is not null && selection is null && assembly is null)
        {
            controlTrace = Path.Combine(directory, $"rmut-control-{Guid.NewGuid():N}.log");
            arguments = [.. arguments, "--diag", controlTrace];
        }
        var started = Stopwatch.GetTimestamp();
        var test = launcher is null
            ? await DotnetProcess.RunAsync(directory, timeout, cancellation, baseline?.EnvironmentVariables, arguments)
            : await launcher.RunAsync(directory, assembly!, results, filter, selection, timeout, cancellation, launchFramework);
        if (launcher is not null)
            log?.Invoke("Direct assembly test launched.");
        LogProfilePhase("VSTest command", started);
        if (test.TimedOut)
            return new RunResult(Outcome.TimedOut, "Tests timed out.");

        try
        {
            if (!Directory.Exists(results))
                return new RunResult(Outcome.RunnerError, test.Diagnostics);

            var total = 0;
            var failed = 0;
            var observedTests = executedTests is null ? null : new List<ExecutedTest>();
            var complete = true;
            foreach (var path in Directory.EnumerateFiles(results, "*.trx"))
            {
                var run = XDocument.Load(path).Root;
                var summary = run?.Elements()
                    .SingleOrDefault(element => element.Name.LocalName == "ResultSummary");
                var counters = summary?.Elements().SingleOrDefault(element => element.Name.LocalName == "Counters");
                if (counters is null || (string?)summary?.Attribute("outcome") is not ("Completed" or "Failed" or "Passed") ||
                    summary.Descendants().Any(IsInfrastructureError) ||
                    counters.Attributes().Any(attribute =>
                        attribute.Name.LocalName is ("error" or "timeout" or "aborted" or "notRunnable" or
                            "passedButRunAborted" or "disconnected") &&
                        (int)attribute != 0))
                    return new RunResult(Outcome.RunnerError, test.Diagnostics);

                var executed = (int)counters.Attribute("executed")!;
                total += executed;
                if (observedTests is not null && AttributedCoverage.ReadTests(run!, executed, observedTests, failedTests) is { } rejection)
                {
                    complete = false;
                    log?.Invoke($"Test attribution rejected: {rejection}");
                }
                failed += (int)counters.Attribute("failed")!;
            }

            if (controlTrace is not null && !NUnitLauncher.HasDefaultSettings(controlTrace))
            {
                complete = false;
                log?.Invoke("NUnit settings unsupported or unavailable. Keeping project execution.");
            }
            if (observedTests is not null && complete && observedTests.Count == total)
                executedTests!.AddRange(observedTests);
            if (coveragePath is not null)
                log?.Invoke($"Test cases executed: {total} ({(filter is null ? "full" : "attributed")}).");

            if (profilePhases)
                log?.Invoke($"VSTest executed {total} tests, {failed} failed.");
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

    private void LogProfilePhase(string phase, long started)
    {
        if (profilePhases)
            log?.Invoke(FormattableString.Invariant($"Profile {phase}: {Stopwatch.GetElapsedTime(started).TotalSeconds:F6} s"));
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
