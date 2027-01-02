using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Rmut.Compiler;

namespace Rmut.Cli;

/// <param name="Skipped">Why no mutant of this file is tested, or null when they are tested.</param>
/// <param name="Failures">The errors of the mutants that do not compile, by ID, when the last run already found them.</param>
internal sealed record SourceFile(string Path, string Content, string? ActiveContent, string? Skipped = null, Dictionary<string, string>? Failures = null);
internal sealed record SourceList(RunResult Result, IReadOnlyList<SourceFile> Paths, string? Selector, bool SwitchedCache, int SwitchedWorkers = 1, bool StrykerDiscovery = false, bool AnnounceMutants = false, bool CacheSelector = false);
internal sealed record InstrumentedFile(int Index, string Content);

internal sealed class EvaluationSession : IAsyncDisposable
{
    private readonly string project;
    private readonly string testProject;
    private readonly string root;
    private readonly string? switchedTestAssembly;
    private readonly Workspace baselineWorkspace;
    private readonly Workspace? inputSnapshot;
    private readonly OutcomeCache? cache;
    private readonly TimeSpan timeout;
    // Outside the workspace, so the cache fingerprint never sees it.
    private readonly string compilerInputs = Path.Combine(Path.GetTempPath(), $"rmut-inputs-{Guid.NewGuid():N}");
    private readonly List<string> originals = [];
    private readonly string? selector;
    private readonly string? mutateFile;
    private readonly string? testFramework;
    private readonly bool strykerDiscovery;
    private readonly bool reuseProjectBuild;
    private readonly bool useProjectCompilerServer;
    private string? recordedTestTarget;
    private string? onlyMutatedFile;
    private readonly bool skipOriginalAnalyzers;
    private readonly ProjectBuildArtifacts? projectArtifacts;
    private Workspace? projectBuildSnapshot;
    private readonly RunRecord? runRecord;
    private string[]? changedSources;
    private string[] compiledSources = [];
    private readonly bool reuseFailures;
    private readonly bool buildMutantsInMemory;
    private readonly string? copySelector;
    private BuildRecord? buildRecord;
    private InMemoryBuild? inMemoryBuild;
    private bool inMemoryBuildDecided;
    private InMemoryWorkspace? inMemoryWorkspace;
    private bool warmInMemoryDecided;
    private string? productionOutput;
    private Workspace? switchedWorkspace;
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
    private long replayPreparationFinished;
    private readonly bool directBaseline;
    private readonly bool directSwitchedTests;
    private BaselineTestPlan? directTestPlan;
    private bool baselinePending;
    private RunResult? deferredBaseline;
    private readonly Action<string>? log;
    private Workspace? replaySnapshot;
    private readonly bool useWarmHost;
    private readonly bool coverage;
    private readonly int killsPerControl;
    private int executedTests;
    private WarmExecution? warm;
    private readonly bool splitBuild;
    private bool finishPending;
    public bool SplitBuildMismatch { get; private set; }
    private readonly bool extraTestThread;
    // The minimum of the thread pool in every test process, or null for the default. The baseline decides it.
    private int? testThreads;
    private string? testThreadsRefusal;
    public bool BaselineNeedsDefaultThreads { get; private set; }
    private CompilerServer? compilerServer;
    private CompilerServer? replayCompilerSdk;
    private CompilerReplay? compilerReplay;
    public bool UsedCapturedDiscovery { get; private set; }
    public bool UsedCompilerReplay { get; private set; }
    public string? CompilerReplayRejection { get; private set; }

    public EvaluationSession(RunOptions options, TimeSpan timeout, CancellationToken cancellation, Action<string>? log = null)
    {
        this.log = log;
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
        replayCompiler = options.ReplayCompiler;
        captureCacheAttribution = options.OutcomeCache?.CaptureAttribution == true;
        overlapCacheValidation = options.OutcomeCache?.OverlapValidation == true;
        separateRestore = options.SeparateRestore;
        standaloneReplay = options.StandaloneReplay;
        SwitchedWorkers = options.SwitchedWorkers;
        replayBeforeBaselineTest = options.ReplayBeforeBaselineTest;
        directBaseline = options.DirectBaseline;
        directSwitchedTests = options.DirectSwitchedTests;
        var execution = options.Switched ? $"switched:{options.SwitchedTestAssembly}:{replayCompiler}:{separateRestore}:{standaloneReplay}:{replayBeforeBaselineTest}:{SwitchedWorkers}" : "fresh";
        if (directSwitchedTests)
            execution += ":direct-all";
        else if (directBaseline)
            execution += ":direct-baseline";
        splitBuild = options.SplitBuild;
        if (splitBuild)
            execution += ":split";
        extraTestThread = options.ExtraTestThread;
        if (extraTestThread)
            execution += ":extra-test-thread";
        useWarmHost = options.WarmTestHost;
        killsPerControl = options.KillsPerControl;
        if (useWarmHost)
            execution += ":warm";
        mutateFile = options.MutateFile is { } file ? Path.GetFullPath(file) : null;
        testFramework = options.TestFramework;
        if (mutateFile is not null)
            execution += $":mutate-file:{Path.GetRelativePath(root, mutateFile)}";
        reuseProjectBuild = options.ReuseProjectBuild;
        if (reuseProjectBuild)
            execution += ":reuse-project-build";
        useProjectCompilerServer = options.UseProjectCompilerServer;
        if (useProjectCompilerServer)
            execution += ":private-project-compiler";
        skipOriginalAnalyzers = options.SkipOriginalAnalyzers;
        if (skipOriginalAnalyzers)
            execution += ":original-without-analyzers";
        if (options.ProjectArtifacts is not null)
            execution += ":seeded-project-artifacts";
        buildMutantsInMemory = options.BuildMutantsInMemory;
        coverage = options.Coverage;
        copySelector = options.MethodCopies ? $"RMUT_MUTANT_{Guid.NewGuid():N}" : null;
        cache = OutcomeCache.Open(options.OutcomeCache, root, project, testProject, execution);
        if (options.RunRecord is { } record)
        {
            reuseFailures = record.ReuseFailures;
            runRecord = RunRecord.Open(record.Directory, record.InputsPath, root,
                $"{project}:{testProject}:{record.Configuration}", options.Json, log, record.ReuseBuild);
        }
        if (cache is not null || options.ProjectArtifacts is not null || runRecord is not null)
            inputSnapshot = new Workspace(root, cancellation);
        try
        {
            if (options.ProjectArtifacts is { } artifacts)
            {
                projectArtifacts = ProjectBuildArtifacts.TryOpen(artifacts.Directory, root, mutateFile!, artifacts.InputsPath,
                    $"{execution}:{testFramework}:{project}:{testProject}", log);
                if (projectArtifacts is null)
                    log?.Invoke("Project build artifacts unavailable. The directory cannot be used, or another run is using it.");
            }
            baselineWorkspace = new Workspace(inputSnapshot?.Root ?? root, cancellation, destination: projectArtifacts?.BuildRoot ?? runRecord?.BuildRoot);
        }
        catch
        {
            projectArtifacts?.Dispose();
            runRecord?.Dispose();
            inputSnapshot?.Dispose();
            throw;
        }
        this.timeout = timeout;
        strykerDiscovery = options.StrykerDiscovery;
        selector = options.Switched ? $"RMUT_MUTANT_{Guid.NewGuid():N}" : null;
    }

    public async Task<RunResult> BaselineAsync(CancellationToken cancellation)
    {
        var privateProject = baselineWorkspace.Map(InputPath(testProject));
        if (!replayCompiler || switchedTestAssembly is null)
            return await EvaluateOriginalAsync(privateProject, cancellation);

        var server = await CompilerServer.TryCreateAsync(Path.GetDirectoryName(privateProject)!, timeout, cancellation);
        if (server is null)
        {
            CompilerReplayRejection = "Could not resolve the private compiler.";
            LogUnavailableOptions(CompilerReplayRejection);
            return await EvaluateOriginalAsync(privateProject, cancellation);
        }

        compilerReplay = CompilerReplay.TryCreate(baselineWorkspace.Map(InputPath(project)), privateProject,
            baselineWorkspace.Map(InputPath(switchedTestAssembly)), server, captureCacheAttribution, directBaseline, splitBuild, out var rejection);
        if (compilerReplay is null)
        {
            CompilerReplayRejection = rejection;
            LogUnavailableOptions(rejection);
            return await EvaluateOriginalAsync(privateProject, cancellation);
        }

        compilerServer = server;
        replayCompilerSdk = server;
        if (compilerReplay.Split is { } split)
        {
            var reason = await StartSplitBuildAsync(split, compilerReplay, server, privateProject, cancellation);
            if (reason is null)
            {
                replaySnapshot = new Workspace(baselineWorkspace.Root, cancellation, includeBuildOutputs: true);
                baselinePending = finishPending = true;
                return new RunResult(Outcome.Passed);
            }

            log?.Invoke($"Split build unavailable. {reason}");
            using var clean = new Workspace(inputSnapshot?.Root ?? root, cancellation);
            baselineWorkspace.RestoreSnapshot(clean);
        }

        var build = await BuildAsync(privateProject, cancellation, capture: compilerReplay, server: server);
        if (build.Outcome != Outcome.Passed)
        {
            CompilerReplayRejection = "The baseline capture build failed.";
            // A split build has already reported why it was not used.
            LogUnavailableOptions(CompilerReplayRejection, splitReported: true);
            await TryStopCompilerAsync();
            using var clean = new Workspace(inputSnapshot?.Root ?? root, cancellation);
            baselineWorkspace.RestoreSnapshot(clean);
            return await EvaluateOriginalAsync(privateProject, cancellation);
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

    /// <summary>Says which requested options the normal build and test commands cannot use.</summary>
    private void LogUnavailableOptions(string? reason, bool splitReported = false)
    {
        if (splitBuild && !splitReported)
            log?.Invoke($"Split build unavailable. {reason}");
        if (extraTestThread)
            log?.Invoke("Baseline thread pool minimum unchanged.");
    }

    private static Dictionary<string, string> PrivateBuildEnvironment => new()
    {
        ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
        ["MSBUILDUSESERVER"] = "0",
        ["MSBUILDDISABLENODEREUSE"] = "1"
    };

    private Task<ProcessResult> RunSplitStepAsync(string privateProject, CancellationToken cancellation, params string[] arguments)
    {
        var environment = PrivateBuildEnvironment;
        environment.Add(SplitBuild.ShortLived.Key, SplitBuild.ShortLived.Value);
        return DotnetProcess.RunAsync(Path.GetDirectoryName(privateProject)!, timeout, cancellation, environment,
            ["build", privateProject, "--nologo", "-nodeReuse:false", .. arguments]);
    }

    /// <summary>Compiles the original projects without MSBuild in memory, or explains why that is not possible.</summary>
    private async Task<string?> StartSplitBuildAsync(SplitBuild split, CompilerReplay replay, CompilerServer server,
        string privateProject, CancellationToken cancellation)
    {
        try
        {
            var started = Stopwatch.GetTimestamp();
            // This also restores the packages.
            var plan = await RunSplitStepAsync(privateProject, cancellation, [.. replay.CaptureArguments, .. split.CaptureArguments]);
            if (plan.TimedOut || plan.ExitCode != 0)
                return "MSBuild could not write the compiler arguments.";
            log?.Invoke(FormattableString.Invariant(
                $"Split build capture: {Stopwatch.GetElapsedTime(started).TotalSeconds:F6} s"));
            if (!await replay.HasSupportedImportsAsync(server, cancellation))
                return "The SDK imports are unsupported.";
            started = Stopwatch.GetTimestamp();
            var reason = await split.CompileAsync(server, replay.PlanPath, timeout, cancellation);
            log?.Invoke(FormattableString.Invariant(
                $"Split build compilation: {Stopwatch.GetElapsedTime(started).TotalSeconds:F6} s"));
            return reason;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return ex.Message;
        }
    }

    /// <summary>Lets MSBuild finish the split build. A mismatch makes the caller start over with the normal build.</summary>
    private async Task<bool> FinishSplitBuildAsync(CancellationToken cancellation)
    {
        if (!finishPending || compilerReplay is not { Split: { } split } replay)
            return !SplitBuildMismatch;

        finishPending = false;
        var started = Stopwatch.GetTimestamp();
        string? reason;
        try
        {
            var finish = await RunSplitStepAsync(baselineWorkspace.Map(InputPath(testProject)), cancellation,
                ["--no-restore", .. replay.CaptureArguments, .. split.FinishArguments]);
            reason = finish.TimedOut || finish.ExitCode != 0 ? "MSBuild could not finish the build." : split.FindMismatch();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            reason = ex.Message;
        }

        log?.Invoke(reason is null
            ? FormattableString.Invariant($"Split build finish: {Stopwatch.GetElapsedTime(started).TotalSeconds:F6} s")
            : $"Split build rejected. {reason}");
        SplitBuildMismatch = reason is not null;
        return reason is null;
    }

    private async Task<RunResult> EvaluateOriginalAsync(string privateProject, CancellationToken cancellation)
    {
        var build = await BuildOriginalAsync(privateProject, cancellation);
        if (build.Outcome != Outcome.Passed)
            return build;

        if (reuseProjectBuild || buildMutantsInMemory)
        {
            try
            {
                projectBuildSnapshot = new Workspace(baselineWorkspace.Root, cancellation, includeBuildOutputs: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"Baseline build snapshot unavailable: {ex.Message}");
            }
        }
        using var seed = projectArtifacts is not null && inputSnapshot is { } inputs && projectBuildSnapshot is { } artifacts
            ? await projectArtifacts.StageAsync(inputs, artifacts, privateProject, timeout, cancellation)
            : null;
        if (extraTestThread && buildMutantsInMemory)
        {
            (testThreads, testThreadsRefusal) = await QueryTestTargetAsync(privateProject, cancellation) is { } assembly
                ? BaselineTestPlan.ExtraThreadMinimum(assembly, baselineWorkspace.Root) : (null, "The test assembly is unknown.");
            log?.Invoke(testThreads is null
                ? $"Test thread pool minimum unchanged. {testThreadsRefusal}"
                : $"Test thread pool minimum: {testThreads}");
        }
        var result = await TestAsync(privateProject, cancellation, minimumThreads: testThreads);
        BaselineNeedsDefaultThreads = testThreads is not null && result.Outcome != Outcome.Passed;
        if (result.Outcome == Outcome.Passed)
            seed?.Commit();
        return result;
    }

    private async Task<RunResult> BuildOriginalAsync(string privateProject, CancellationToken cancellation)
    {
        if (projectArtifacts is not null && await TryBuildFromSeedAsync(projectArtifacts, privateProject, cancellation) is { } seeded)
            return seeded;
        if (runRecord is not null && await TryBuildFromLastRunAsync(runRecord, privateProject, cancellation) is { } reused)
            return reused;
        if (skipOriginalAnalyzers && await TryBuildWithoutAnalyzersAsync(privateProject, cancellation) is { } reduced)
            return reduced;
        return useProjectCompilerServer
            ? await BuildWithPrivateCompilerAsync(privateProject, cancellation)
            : await BuildRecordingInputsAsync(privateProject, cancellation);
    }

    private void RestoreCleanBaseline(CancellationToken cancellation)
    {
        using var clean = new Workspace(inputSnapshot?.Root ?? root, cancellation);
        baselineWorkspace.RestoreSnapshot(clean);
    }

    /// <summary>
    /// Lets MSBuild compile only the project with the edited files on top of the build of the last run. Returns null,
    /// with a clean workspace, when the projects have to be built from the start.
    /// </summary>
    private async Task<RunResult?> TryBuildFromLastRunAsync(RunRecord runs, string privateProject, CancellationToken cancellation)
    {
        var started = Stopwatch.GetTimestamp();
        if (await runs.FindLastBuildAsync(inputSnapshot!, InputPath(testProject), timeout, cancellation) is not var (last, changed))
            return null;
        log?.Invoke(FormattableString.Invariant($"Run record compared: {Stopwatch.GetElapsedTime(started).TotalSeconds:F6} s"));
        var skipAnalyzers = skipOriginalAnalyzers && OriginalBuildGuard.CheckInputs(inputSnapshot!.Root) is null &&
            OriginalBuildGuard.CheckPackages(last.Root, privateProject) is null;
        string? refusal;
        try
        {
            baselineWorkspace.RestoreSnapshot(new Workspace(last.Root, cancellation, includeBuildOutputs: true));
            // A new file, unlike a copy, has the time of now. MSBuild compiles only what is newer than its assembly.
            foreach (var file in changed)
                await File.WriteAllBytesAsync(Path.Combine(baselineWorkspace.Root, file),
                    await File.ReadAllBytesAsync(Path.Combine(inputSnapshot!.Root, file), cancellation), cancellation);
            refusal = await BuildChangesAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            refusal = ex.Message;
        }
        if (refusal is null)
        {
            changedSources = changed;
            log?.Invoke($"The build of the last run was reused. {changed.Length} source files changed.");
            return new RunResult(Outcome.Passed);
        }
        RestoreCleanBaseline(cancellation);
        log?.Invoke($"Not reusing the last build: {refusal}");
        return null;

        async Task<string?> BuildChangesAsync()
        {
            var record = last.Record;
            if (changed.Length != 0)
            {
                if (skipAnalyzers)
                    log?.Invoke(AnalyzersOffMessage);
                var build = await BuildRecordingInputsAsync(privateProject, cancellation, skipAnalyzers: skipAnalyzers, restored: true);
                if (skipAnalyzers)
                    OriginalBuildGuard.DeleteMarkers(baselineWorkspace.Root);
                if (build.Outcome != Outcome.Passed)
                    return $"The build failed. {build.Details}";
                // The build must have compiled the edited project once and given its assembly to the tests.
                var output = (await ReadCompilerInputsAsync(baselineWorkspace.Map(InputPath(project)), cancellation))?.Output;
                if (output is null || await QueryTestTargetAsync(privateProject, cancellation) is not { } testTarget)
                    return "The build did not record one compile of the production project.";
                var dependency = Path.Combine(Path.GetDirectoryName(testTarget)!, Path.GetFileName(output));
                if (!File.Exists(output) || !File.Exists(dependency) || !await SameContentAsync(output, dependency, cancellation))
                    return "The tests do not use the assembly that the build compiled.";
                // MSBuild skipped the steps whose inputs did not change, but they still belong to this build.
                record = record with { Production = buildRecord!.Production, Steps = [.. record.Steps.Union(buildRecord.Steps)] };
            }
            await File.WriteAllTextAsync(compilerInputs + ".result", JsonSerializer.Serialize(record), cancellation);
            return null;
        }
    }

    private const string AnalyzersOffMessage = "Original build: code analyzers off, one MSBuild node.";

    /// <summary>
    /// Lets MSBuild compile only the edited file's project on top of a seeded build. Returns null, with a clean
    /// workspace, when no seed fits or its result cannot be confirmed.
    /// </summary>
    private async Task<RunResult?> TryBuildFromSeedAsync(ProjectBuildArtifacts artifacts, string privateProject, CancellationToken cancellation)
    {
        if (!await artifacts.TryRestoreAsync(baselineWorkspace, privateProject, timeout, cancellation))
            return null;

        // The restored tree contains files that restore generated, so the inputs are checked in the clean copy.
        var skipAnalyzers = skipOriginalAnalyzers && inputSnapshot is { } inputs &&
            OriginalBuildGuard.CheckInputs(inputs.Root) is null &&
            OriginalBuildGuard.CheckPackages(baselineWorkspace.Root, privateProject) is null;
        if (skipAnalyzers)
            log?.Invoke(AnalyzersOffMessage);
        var build = await BuildRecordingInputsAsync(privateProject, cancellation, skipAnalyzers: skipAnalyzers);
        if (skipAnalyzers)
            OriginalBuildGuard.DeleteMarkers(baselineWorkspace.Root);
        if (build.Outcome == Outcome.Passed)
        {
            // The build must have compiled the edited project once, changed its assembly and given it to the tests.
            var output = (await ReadCompilerInputsAsync(baselineWorkspace.Map(InputPath(project)), cancellation))?.Output;
            var testTarget = await QueryTestTargetAsync(privateProject, cancellation);
            if (output is not null && testTarget is not null && File.Exists(output))
            {
                var previous = artifacts.SeedFile(Path.GetRelativePath(baselineWorkspace.Root, output));
                var dependency = Path.Combine(Path.GetDirectoryName(testTarget)!, Path.GetFileName(output));
                if (File.Exists(previous) && File.Exists(dependency))
                {
                    if (!await SameContentAsync(output, previous, cancellation) && await SameContentAsync(output, dependency, cancellation))
                    {
                        log?.Invoke("MSBuild reused seed compilation artifacts for the edited baseline.");
                        return build;
                    }
                }
            }
        }

        RestoreCleanBaseline(cancellation);
        log?.Invoke("Seed compilation artifacts rejected. Building a pristine baseline.");
        return null;
    }

    /// <summary>
    /// Builds the original projects without analyzers and on one MSBuild node. Returns null, with a clean workspace,
    /// when the normal build has to run instead.
    /// </summary>
    private async Task<RunResult?> TryBuildWithoutAnalyzersAsync(string privateProject, CancellationToken cancellation)
    {
        var reason = OriginalBuildGuard.CheckInputs(baselineWorkspace.Root);
        if (reason is not null)
        {
            log?.Invoke($"Original build: using the normal build. {reason}");
            return null;
        }

        log?.Invoke(AnalyzersOffMessage);
        var build = useProjectCompilerServer
            ? await BuildWithPrivateCompilerAsync(privateProject, cancellation, skipAnalyzers: true)
            : await BuildRecordingInputsAsync(privateProject, cancellation, skipAnalyzers: true);
        if (build.Outcome == Outcome.RunnerError)
            return build;
        if (build.Outcome != Outcome.Passed)
            reason = "The build without analyzers failed.";
        else if ((reason = OriginalBuildGuard.CheckPackages(baselineWorkspace.Root, privateProject)) is null)
        {
            OriginalBuildGuard.DeleteMarkers(baselineWorkspace.Root);
            return build;
        }

        RestoreCleanBaseline(cancellation);
        recordedTestTarget = null;
        log?.Invoke($"Original build: starting over with the normal build. {reason}");
        return null;
    }

    private async Task<RunResult> BuildWithPrivateCompilerAsync(string privateProject, CancellationToken cancellation, bool skipAnalyzers = false)
    {
        compilerServer = await CompilerServer.TryCreateAsync(Path.GetDirectoryName(privateProject)!, timeout, cancellation);
        if (compilerServer is null)
        {
            log?.Invoke("Private project compiler unavailable. Could not resolve the compiler.");
            return await BuildRecordingInputsAsync(privateProject, cancellation, skipAnalyzers: skipAnalyzers);
        }

        // Our build targets would replace any that the workspace adds through the same hook.
        var taken = compilerServer.HasSdkCommonTargetsHook() ? "The SDK adds its own build targets."
            : skipAnalyzers ? null : OriginalBuildGuard.CheckInputs(baselineWorkspace.Root);
        if (taken is not null)
        {
            compilerServer = null;
            log?.Invoke($"Private project compiler unavailable. {taken}");
            return await BuildRecordingInputsAsync(privateProject, cancellation, skipAnalyzers: skipAnalyzers);
        }

        RunResult build;
        bool stopped;
        // The build without analyzers runs on one node.
        using var targets = new ProjectCompilerTargets(compilerServer, stopAfterLargeProjects: skipAnalyzers, privateProject);
        try
        {
            build = await BuildRecordingInputsAsync(privateProject, cancellation, compilerServer, skipAnalyzers, targets);
            foreach (var large in targets.Projects)
                log?.Invoke($"Private compiler restarted after {large}.");
        }
        finally
        {
            stopped = await TryStopCompilerAsync();
        }
        if (!stopped)
            return new RunResult(Outcome.RunnerError, "The private compiler did not stop before baseline tests.");
        if (build.Outcome == Outcome.Passed)
            log?.Invoke("MSBuild private baseline compiler stopped before tests.");
        recordedTestTarget = build.Outcome == Outcome.Passed ? targets.TestTarget : null;
        // The caller checks the packages of the build without analyzers.
        if (skipAnalyzers)
            return build;
        var problem = build.Outcome == Outcome.Passed
            ? OriginalBuildGuard.CheckPackages(baselineWorkspace.Root, privateProject) : "The build failed.";
        if (problem is null)
            return build;

        // A failed build may leave partially produced assets and intermediates.
        log?.Invoke($"Private project compiler not used. {problem} Building again with the normal compiler.");
        RestoreCleanBaseline(cancellation);
        recordedTestTarget = null;
        return await BuildRecordingInputsAsync(privateProject, cancellation);
    }

    private static async Task<bool> SameContentAsync(string first, string second, CancellationToken cancellation)
    {
        var expected = await File.ReadAllBytesAsync(first, cancellation);
        var actual = await File.ReadAllBytesAsync(second, cancellation);
        return expected.AsSpan().SequenceEqual(actual);
    }

    private async Task<string?> QueryTestTargetAsync(string privateProject, CancellationToken cancellation)
    {
        // The original build may have named the test assembly, which saves starting MSBuild only to ask.
        if ((recordedTestTarget ?? buildRecord?.OutputOf(privateProject)) is { } recorded && Path.IsPathFullyQualified(recorded) &&
            Workspace.Contains(baselineWorkspace.Root, recorded))
        {
            log?.Invoke("Test assembly known from the original build.");
            return recorded;
        }

        string[] query = ["msbuild", privateProject, "-nologo", "-getProperty:TargetPath"];
        if (testFramework is not null)
            query = [.. query, $"-property:TargetFramework={testFramework}"];
        var evaluated = await DotnetProcess.RunAsync(Path.GetDirectoryName(privateProject)!, timeout, cancellation, query);
        var target = evaluated.Output.Trim();
        return evaluated.ExitCode == 0 && !evaluated.TimedOut && Path.IsPathFullyQualified(target) &&
            Workspace.Contains(baselineWorkspace.Root, target) ? target : null;
    }

    /// <summary>Builds the original projects and records how the production project was compiled.</summary>
    private async Task<RunResult> BuildRecordingInputsAsync(string privateProject, CancellationToken cancellation,
        CompilerServer? server = null, bool skipAnalyzers = false, ProjectCompilerTargets? targets = null, bool restored = false)
    {
        string[] options = [.. restored ? ["--no-restore"] : Array.Empty<string>(),
            .. skipAnalyzers ? ["-p:RunAnalyzers=false", "-maxcpucount:1"] : Array.Empty<string>(),
            .. targets is null ? Array.Empty<string>() : [targets.BuildArgument]];
        // An earlier build in this run may have left its own record.
        File.Delete(compilerInputs + ".result");
        await File.WriteAllTextAsync(compilerInputs, baselineWorkspace.Map(InputPath(project)), cancellation);
        var build = await BuildAsync(privateProject, cancellation, server: server, additionalArguments:
        [
            .. options,
            "-property:ProvideCommandLineArgs=true",
            // Enable task-parameter events without printing a diagnostic console log.
            "-verbosity:diagnostic",
            "-consoleloggerparameters:Verbosity=minimal",
            // Name the logger as text. Its type needs an MSBuild assembly that only the SDK has.
            $"-logger:Rmut.Cli.{nameof(CompileInputsLogger)},{typeof(EvaluationSession).Assembly.Location};{compilerInputs}"
        ]);
        // An SDK older than .NET 10 cannot load the logger. MSBuild then stops before it builds anything.
        if (build.Outcome == Outcome.BuildFailed && build.Details?.Contains(nameof(CompileInputsLogger), StringComparison.Ordinal) == true)
            return await BuildAsync(privateProject, cancellation, server: server, additionalArguments: options);
        return build;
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
        if (extraTestThread)
            (testThreads, testThreadsRefusal) = plan is not null
                ? BaselineTestPlan.ExtraThreadMinimum(plan.Assembly) : (null, "The baseline test did not start directly.");
        if (extraTestThread)
            log?.Invoke(testThreads is null
                ? "Baseline thread pool minimum unchanged."
                : $"Baseline thread pool minimum: {testThreads}");
        var started = Stopwatch.GetTimestamp();
        var result = await TestAsync(privateProject, cancellation, baseline: plan, minimumThreads: testThreads);
        BaselineNeedsDefaultThreads = testThreads is not null && result.Outcome != Outcome.Passed;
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
        else if (!await FinishSplitBuildAsync(cancellation))
            deferredBaseline = new RunResult(Outcome.RunnerError, "The split build did not match a normal build.");
        else
        {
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
        result = selector is null ? cache?.Find(key) : null;
        return result is not null;
    }

    public Dictionary<string, RunResult>? ReuseSwitched(string[] ids) =>
        selector is not null && pendingCacheValidation is null ? cache?.FindComplete(ids) : null;

    public void Remember(string key, RunResult result, bool switched = false)
    {
        if (switched == (selector is not null) && (!replayCompiler || UsedCompilerReplay))
            cache?.Remember(key, result);
    }

    public void Save(RunReport report, CancellationToken cancellation)
    {
        if (cache is null)
            return;

        var started = Stopwatch.GetTimestamp();
        cache.Save(report, cancellation);
        log?.Invoke(FormattableString.Invariant(
            $"Outcome cache save: {Stopwatch.GetElapsedTime(started).TotalSeconds:F6} s"));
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
            log?.Invoke(FormattableString.Invariant(
                $"Outcome cache replay preparation overlap: {Stopwatch.GetElapsedTime(start, end).TotalSeconds:F6} s"));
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
        if (captured is null && baselinePending &&
            (await ValidateDeferredBaselineAsync(cancellation))?.Outcome != Outcome.Passed)
            return new SourceList(new RunResult(Outcome.RunnerError, "Original baseline tests did not pass."), [], null, false);

        var compiler = captured is null ? await ReadCompilerInputsAsync(production, cancellation) : null;
        // The compiler inputs lack the target path, which only the cache needs.
        var (result, paths, targetPath) = captured is not null
            ? (new RunResult(Outcome.Passed), captured.Sources, captured.TargetPath)
            : compiler is not null && cache is null
                ? (new RunResult(Outcome.Passed), compiler.Sources, null)
                : await DiscoverSourcesAsync(production, baselineWorkspace.Root, cancellation);
        if (compiler is not null && result.Outcome == Outcome.Passed)
        {
            paths = compiler.Sources;
            if (paths.FirstOrDefault(path => !Workspace.Contains(baselineWorkspace.Root, path)) is { } external)
                return new SourceList(new RunResult(Outcome.RunnerError, $"Production source is outside the workspace: {external}"),
                    [], null, false);
        }
        productionOutput = compiler?.Output;
        if (result.Outcome == Outcome.Passed && cache is not null && inputSnapshot is { SkippedLinks: false } snapshot)
        {
            var started = Stopwatch.GetTimestamp();
            cachedAttribution = captured is not null && compilerReplay is { } plan &&
                replayCompilerSdk is { } sdk
                ? await plan.TryReadCacheAttributionAsync(sdk, cancellation)
                : null;
            var precheckStarted = Stopwatch.GetTimestamp();
            var overlap = overlapCacheValidation && baselinePending && cachedAttribution is not null &&
                cache!.CanDeferMiss(snapshot.Root, cancellation);
            if (overlapCacheValidation)
                log?.Invoke(FormattableString.Invariant(
                    $"Outcome cache precheck: {Stopwatch.GetElapsedTime(precheckStarted).TotalSeconds:F6} s"));
            var baselineProject = baselineWorkspace.Map(InputPath(testProject));
            var selectedAssembly = switchedTestAssembly is { } assembly ? baselineWorkspace.Map(InputPath(assembly)) : null;
            if (overlap)
            {
                cacheValidationStarted = Stopwatch.GetTimestamp();
                pendingCacheValidation = LoadDeferredAsync();
            }
            else
            {
                await cache!.LoadAsync(snapshot.Root, baselineWorkspace.Root, baselineProject, production,
                    targetPath, selectedAssembly, timeout, cancellation, cachedAttribution, log);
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
                    (begin, end) => (hashStarted, hashFinished) = (begin, end));
                return (Stopwatch.GetTimestamp(), hashStarted, hashFinished, messages);
            }
        }
        // The build does not depend on the threads of the tests, so the last one stays in use.
        if (result.Outcome == Outcome.Passed && runRecord?.UsesOtherTestThreads(testThreads) == true)
            changedSources = null;
        // A reused build already needed this comparison.
        if (result.Outcome == Outcome.Passed && runRecord is not null && changedSources is null)
        {
            var started = Stopwatch.GetTimestamp();
            changedSources = await runRecord.FindChangedSourcesAsync(inputSnapshot!, baselineWorkspace.Root,
                baselineWorkspace.Map(InputPath(testProject)), paths.Select(DisplayPath),
                file => buildRecord is { } record && !InMemoryBuildGuard.IsSharedSource(record, Path.GetFullPath(file, baselineWorkspace.Root)),
                timeout, cancellation);
            log?.Invoke(FormattableString.Invariant($"Run record compared: {Stopwatch.GetElapsedTime(started).TotalSeconds:F6} s"));
        }
        compiledSources = paths;
        var failures = reuseFailures && result.Outcome == Outcome.Passed ? await FindLastFailuresAsync(cancellation) : null;
        var files = new List<SourceFile>();
        originals.Clear();
        foreach (var source in paths)
        {
            cancellation.ThrowIfCancellationRequested();
            var relativePath = Path.GetRelativePath(baselineWorkspace.Root, source);
            var originalPath = Path.Combine(root, relativePath);
            if ((mutateFile is not null && !string.Equals(mutateFile, originalPath,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) ||
                !File.Exists(InputPath(originalPath)))
                continue;

            var displayPath = DisplayPath(source);
            var content = await File.ReadAllTextAsync(InputPath(originalPath), cancellation);
            if (SourceProjection.IsGenerated(source, content))
                continue;

            var unchanged = IsUnchanged(changedSources, displayPath);
            originals.Add(originalPath);
            files.Add(new SourceFile(displayPath, content,
                compiler is null ? null : SourceProjection.ActiveText(content, compiler.ParseOptions, cancellation),
                unchanged ? UnchangedFile : null,
                unchanged ? failures : null));
        }

        if (result.Outcome == Outcome.Passed && mutateFile is not null && files.Count == 0)
            result = new RunResult(Outcome.RunnerError, $"The production build does not compile {mutateFile} as authored source.");
        if (changedSources is not null)
            log?.Invoke($"Partial run: {changedSources.Length} of {files.Count} source files changed since the last run. The mutants of the others are not tested.");
        // Replay and project reuse depend on an unchanged reference assembly. A new helper type can change it.
        return new SourceList(result, files, selector, selector is not null && cache is not null, SwitchedWorkers,
            strykerDiscovery, buildMutantsInMemory, CacheSelector: selector is not null && !replayCompiler && !reuseProjectBuild);
    }

    /// <summary>
    /// Returns the mutants that the compiler rejected in the last run, when it would reject them again. Their own files did
    /// not change, so only the declarations of the changed files could make a difference.
    /// </summary>
    private async Task<Dictionary<string, string>?> FindLastFailuresAsync(CancellationToken cancellation)
    {
        try
        {
            // The compiler process also hashes the declarations for the record of this run.
            await PrepareInMemoryAsync(cancellation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            await StopInMemoryAsync(ex);
        }
        if (changedSources is null)
            return null;
        var refusal = inMemoryBuild?.Declarations is not { } declarations ? "The declarations of the project cannot be compared."
            : runRecord!.Failures is not { } last ? "The last run did not record them."
            : last.Declarations != declarations ? "The edit changed what the project declares."
            : null;
        if (refusal is null)
            return runRecord!.Failures!.Details;
        log?.Invoke($"Not reusing build failures: {refusal}");
        return null;
    }

    internal static bool IsUnchanged(string[]? changedSources, string displayPath) =>
        changedSources is not null && Array.BinarySearch(changedSources, displayPath, StringComparer.Ordinal) < 0;

    private const string UnchangedFile = "This file did not change since the last run.";

    private string DisplayPath(string source) =>
        Path.GetRelativePath(baselineWorkspace.Root, source).Replace(Path.DirectorySeparatorChar, '/');

    /// <summary>Records the inputs of a run that ended with a report, and says in the report whether it was a partial run.</summary>
    public RunReport Complete(RunReport report)
    {
        if (extraTestThread)
            report = report with
            {
                TestThreads = testThreads is { } minimum ? new TestThreads("extra", minimum)
                    : new TestThreads("default", Reason: testThreadsRefusal ?? "This build cannot set it.")
            };
        if (runRecord is null || report.Baseline.Outcome != Outcome.Passed || report.Error is not null)
            return report;
        // Only an error of the C# compiler depends on nothing but the sources, the references and the options.
        runRecord.Save(FindBuildToKeep(), inMemoryBuild?.Declarations is not { } declarations ? null
            : new LastFailures(declarations, report.Mutants
                .Where(mutant => mutant.Outcome == Outcome.BuildFailed && mutant.Details?.Contains("error CS", StringComparison.Ordinal) == true)
                .ToDictionary(mutant => mutant.Id, mutant => mutant.Details!)));
        if (changedSources is null)
            return report;
        report = report with
        {
            Mutants = [.. report.Mutants.Select(mutant => mutant.Outcome == Outcome.BuildFailed && IsUnchanged(changedSources, mutant.Path)
                ? mutant with { Reused = true } : mutant)]
        };
        var untested = report.Mutants.Count(mutant => mutant is { Outcome: Outcome.Ignored, Details: UnchangedFile });
        log?.Invoke($"Partial run: {untested} mutants in unchanged files were not tested.");
        if (report.Mutants.Count(mutant => mutant.Reused) is > 0 and var reused)
            log?.Invoke($"Partial run: {reused} build failures in unchanged files were reused from the last run.");
        return report with { Partial = new PartialRun(changedSources, untested) };
    }

    /// <summary>Returns the original build of this run when the next one can safely start from it.</summary>
    private LastBuild? FindBuildToKeep()
    {
        if (runRecord?.BuildRoot is null)
            return null;
        string? refusal = null;
        if (buildRecord is not { } record || projectBuildSnapshot is not { SkippedLinks: false } snapshot)
            refusal = "It could not be copied or recorded completely.";
        // A step that Rmut does not know could give another result when it runs on top of an earlier build.
        else if (record.Production.Length != 1)
            refusal = "The project is built for several target frameworks.";
        else if ((refusal = InMemoryBuildGuard.CheckSteps(record, snapshot.Root)) is null)
            return new LastBuild(snapshot.Root, [.. compiledSources.Where(file => !InMemoryBuildGuard.IsSharedSource(record, file)).Select(DisplayPath)], record);
        log?.Invoke($"The original build is not kept. {refusal}");
        return null;
    }

    public async Task<RunResult> EvaluateMutantAsync(string id, int index, string mutatedSource, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (buildMutantsInMemory && await EvaluateInMemoryAsync(id, originals[index], mutatedSource, cancellation) is { } result)
            return result;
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

    public async Task AnnounceMutantAsync(string id, int index, string mutatedSource, CancellationToken cancellation)
    {
        if (!buildMutantsInMemory)
            return;
        try
        {
            if (await PrepareInMemoryAsync(cancellation) is { } mutants)
                await mutants.AddAsync(id, baselineWorkspace.Map(InputPath(originals[index])), mutatedSource, cancellation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            await StopInMemoryAsync(ex);
        }
    }

    private async Task<InMemoryWorkspace?> PrepareInMemoryAsync(CancellationToken cancellation)
    {
        if (projectBuildSnapshot is not { } snapshot || inMemoryBuildDecided)
            return inMemoryWorkspace;
        inMemoryBuildDecided = true;
        baselineWorkspace.RestoreSnapshot(new Workspace(snapshot.Root, cancellation, includeBuildOutputs: true));
        var started = Stopwatch.GetTimestamp();
        var refusal = "The original build did not record how it compiled the production project.";
        if (buildRecord is { } record && productionOutput is not null)
            (inMemoryBuild, refusal) = await InMemoryBuild.TryStartAsync(record, snapshot, baselineWorkspace, timeout, cancellation, reuseFailures);
        log?.Invoke(inMemoryBuild is null ? $"In-memory build unavailable. {refusal}" : FormattableString.Invariant(
            $"In-memory build ready: {Stopwatch.GetElapsedTime(started).TotalSeconds:F6} s"));
        return inMemoryWorkspace = inMemoryBuild is null ? null : new InMemoryWorkspace(inMemoryBuild, snapshot, baselineWorkspace, log, copySelector, coverage);
    }

    private async Task StopInMemoryAsync(Exception reason)
    {
        log?.Invoke($"In-memory build stopped. {reason.Message}");
        inMemoryBuildDecided = true;
        inMemoryWorkspace?.Dispose();
        inMemoryWorkspace = null;
        if (inMemoryBuild is { } failed)
        {
            inMemoryBuild = null;
            await failed.DisposeAsync();
        }
    }

    /// <summary>
    /// Takes the mutant that was compiled in memory and runs the tests in a copy of the original build. Returns null when
    /// a normal build has to decide.
    /// </summary>
    private async Task<RunResult?> EvaluateInMemoryAsync(string id, string source, string mutatedSource, CancellationToken cancellation)
    {
        var copyFailed = false;
        try
        {
            if (await PrepareInMemoryAsync(cancellation) is not { } mutants)
                return null;

            await mutants.AddAsync(id, baselineWorkspace.Map(InputPath(source)), mutatedSource, cancellation);
            if (await mutants.HasCopyAsync(id, cancellation))
            {
                if (!warmInMemoryDecided)
                    await StartWarmWithCopiesAsync(projectBuildSnapshot!, mutants, source, cancellation);
                if (await mutants.HasCopyAsync(id, cancellation) && warm is not null)
                {
                    mutants.ReadCoverage();
                    if (mutants.IsUncovered(id))
                    {
                        log?.Invoke($"No test reaches {id}.");
                        return new RunResult(Outcome.NoCoverage);
                    }
                    if (mutants.CallsItself(id))
                        log?.Invoke($"Method copy not used for {id}. The change makes a method call itself, so a fresh process runs the mutant.");
                    else if (await warm.EvaluateAsync(id, cancellation) is { } copied)
                    {
                        log?.Invoke($"Method copy {id}");
                        return copied;
                    }
                    else
                    {
                        // Calls go through one more method, so a copy can also run out of stack earlier.
                        log?.Invoke($"Method copy not used for {id}. The mutant runs again with a compile of its own.");
                    }
                    copyFailed = true;
                    mutants.DropCopy(id);
                    if (warm.Unsupported)
                        mutants.DropCopies();
                }
            }
            var reply = await mutants.BuildAsync(id, cancellation);
            if (reply.Status == CompileStatus.Unsupported)
            {
                log?.Invoke($"In-memory build not used for {id}. {reply.Detail}");
                return null;
            }

            RunResult result;
            if (reply.Status == CompileStatus.Emitted && !warmInMemoryDecided)
            {
                warmInMemoryDecided = true;
                await TryStartWarmInMemoryAsync(projectBuildSnapshot!, mutants, source, cancellation);
            }
            if (reply.Status == CompileStatus.Rejected)
                result = new RunResult(Outcome.BuildFailed, reply.Detail);
            else if (!copyFailed && !mutants.CallsItself(id) && warm is not null && await warm.EvaluateAsync(id, cancellation) is { } warmResult)
                result = warmResult;
            else
            {
                mutants.TestsRan();
                result = await TestAsync(baselineWorkspace.Map(InputPath(testProject)), cancellation, minimumThreads: testThreads);
            }
            if (result.Outcome is Outcome.BuildFailed or Outcome.Passed or Outcome.TestFailed or Outcome.TimedOut || Crashed(result))
            {
                log?.Invoke($"In-memory build {id}");
                return result;
            }
            log?.Invoke($"In-memory build repeated for {id}. The tests ended as {result.Outcome}.");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            await StopInMemoryAsync(ex);
            return null;
        }
    }

    /// <summary>
    /// True when the test process itself crashed after the test run had begun. A normal build of the same code would end
    /// the same way. Without this message, in English, a normal build decides.
    /// </summary>
    private static bool Crashed(RunResult result) => result.Outcome == Outcome.RunnerError &&
        result.Details?.Contains("The active test run was aborted. Reason: Test host process crashed", StringComparison.Ordinal) == true;

    /// <summary>
    /// The assembly with the method copies counts only when it passes the whole suite with no mutant selected. The warm
    /// process checks that when it starts.
    /// </summary>
    private async Task StartWarmWithCopiesAsync(Workspace snapshot, InMemoryWorkspace mutants, string source,
        CancellationToken cancellation)
    {
        warmInMemoryDecided = true;
        await TryStartWarmInMemoryAsync(snapshot, mutants, source, cancellation);
        if (warm is not null)
            return;
        log?.Invoke("Method copies not used. Their assembly did not pass the tests in the warm process.");
        mutants.DropCopies();
        await TryStartWarmInMemoryAsync(snapshot, mutants, source, cancellation);
    }

    private async Task TryStartWarmInMemoryAsync(Workspace snapshot, InMemoryWorkspace mutants, string source,
        CancellationToken cancellation)
    {
        if (!useWarmHost)
            return;
        if (snapshot.SkippedLinks || await QueryTestTargetAsync(baselineWorkspace.Map(InputPath(testProject)), cancellation) is not { } target)
        {
            log?.Invoke("Warm execution unavailable. The test assembly is unknown.");
            return;
        }
        warm = await WarmExecution.TryStartAsync(snapshot, snapshot.Map(target), mutants.SelectAsync, executedTests, timeout,
            log, cancellation, source, killsPerControl, testThreads, mutants.Count);
    }

    public async Task<bool> PrepareSwitchedAsync(IReadOnlyList<InstrumentedFile> files, CancellationToken cancellation)
    {
        if (selector is null)
            return false;
        onlyMutatedFile = files is [var single] ? originals[single.Index] : null;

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
                    if (finishPending && replay.Split is { } split)
                    {
                        // The instrumented assembly goes into a copy of the finished build, taken before tests run in it.
                        var (assembly, symbols) = split.ReadProduction();
                        baselineWorkspace.RestoreSnapshot(original);
                        original = null;
                        if (await FinishSplitBuildAsync(cancellation))
                        {
                            staged = new Workspace(baselineWorkspace.Root, cancellation, includeBuildOutputs: true);
                            split.Install(staged, assembly, symbols);
                        }
                    }
                    else
                    {
                        staged = new Workspace(baselineWorkspace.Root, cancellation, includeBuildOutputs: true);
                        baselineWorkspace.RestoreSnapshot(original);
                        original = null;
                    }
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

        if ((await ValidateDeferredBaselineAsync(cancellation)) is { Outcome: not Outcome.Passed })
            return false;

        if (reuseProjectBuild)
        {
            if (await TryReuseProjectBuildAsync(files, cancellation) is not { } rejection)
                return true;
            log?.Invoke($"Baseline build not reused. {rejection}");
            if (useWarmHost)
                log?.Invoke("Warm execution unavailable. It needs the reused baseline build.");
        }

        Workspace? template = null;
        try
        {
            template = new Workspace(inputSnapshot?.Root ?? root, cancellation);
            if (switchedTestAssembly is { } assembly)
            {
                // Custom output directories may already contain artifacts in the input.
                var templateAssembly = template.Map(InputPath(assembly));
                if (File.Exists(templateAssembly))
                    File.Delete(templateAssembly);
            }

            foreach (var file in files)
                await File.WriteAllTextAsync(template.Map(InputPath(originals[file.Index])), file.Content, cancellation);

            var build = await BuildAsync(template.Map(InputPath(testProject)), cancellation, rejectFrameworkTypeConflicts: true);
            if (build.Outcome != Outcome.Passed)
                return false;

            if (await TryStartWarmAsync(template, cancellation))
            {
                switchedWorkspace = template;
                template = null;
                return true;
            }

            // Run a control with every switch off in the same kind of private copy
            // used for mutants. Keep the compiled template pristine.
            using var control = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
            var result = await TestSwitchedAsync(template, control, cancellation);
            if (result.Outcome != Outcome.Passed)
                return false;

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

    /// <summary>
    /// Lets MSBuild build the instrumented source on top of the original build. Returns the reason when the caller has to
    /// build in a clean copy instead.
    /// </summary>
    private async Task<string?> TryReuseProjectBuildAsync(IReadOnlyList<InstrumentedFile> files, CancellationToken cancellation)
    {
        if (projectBuildSnapshot is not { SkippedLinks: false } snapshot)
            return "The original build could not be copied completely.";
        if (productionOutput is not { } output || !Workspace.Contains(baselineWorkspace.Root, output))
            return "The original build did not record one compile of the production project.";

        try
        {
            var privateProject = baselineWorkspace.Map(InputPath(testProject));
            if (await QueryTestTargetAsync(privateProject, cancellation) is not { } testTarget)
                return "The test assembly is unknown.";

            baselineWorkspace.RestoreSnapshot(snapshot);
            foreach (var file in files)
                await File.WriteAllTextAsync(baselineWorkspace.Map(InputPath(originals[file.Index])), file.Content, cancellation);

            var build = await BuildAsync(privateProject, cancellation, rejectFrameworkTypeConflicts: true, additionalArguments: ["--no-restore"]);
            if (build.Outcome != Outcome.Passed)
                return $"The instrumented build failed. {build.Details}";
            var dependency = Path.Combine(Path.GetDirectoryName(testTarget)!, Path.GetFileName(output));
            if (!File.Exists(testTarget) || !File.Exists(dependency) || !File.Exists(output))
                return "The instrumented build lacks an expected output.";
            if ((await File.ReadAllBytesAsync(output, cancellation)).AsSpan().IndexOf(Encoding.Unicode.GetBytes(selector!)) < 0 ||
                !await SameContentAsync(output, dependency, cancellation))
                return "The tests do not use the instrumented assembly.";

            if (!await TryStartWarmAsync(baselineWorkspace, cancellation, testTarget))
            {
                using var control = new Workspace(baselineWorkspace.Root, cancellation, includeBuildOutputs: true);
                if ((await TestSwitchedAsync(baselineWorkspace, control, cancellation)).Outcome != Outcome.Passed)
                    return "The control run did not pass.";
                log?.Invoke("MSBuild switched project control passed.");
            }

            log?.Invoke("MSBuild reused baseline build for switched project.");
            switchedWorkspace = baselineWorkspace;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return ex.Message;
        }
    }

    public async Task<RunResult?> EvaluateSwitchedAsync(string id, CancellationToken cancellation)
    {
        if (switchedWorkspace is not { } template || selector is null)
            return null;

        try
        {
            if (warm is not null && await warm.EvaluateAsync(id, cancellation) is { } warmResult)
                return warmResult;

            using var workspace = new Workspace(template.Root, cancellation, includeBuildOutputs: true);
            var result = await TestSwitchedAsync(template, workspace, cancellation, new(selector, id),
                useDirectPlan: UsedCompilerReplay);
            return result.Outcome is Outcome.Passed or Outcome.TestFailed ? result : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return null;
        }
    }

    /// <summary>False when the warm process no longer passes the unchanged tests, so that its results cannot be trusted.</summary>
    public async Task<bool> ConfirmWarmAsync(CancellationToken cancellation) =>
        warm is null || await warm.ConfirmAsync(cancellation);

    // The warm process keeps running for the mutants that follow.
    private async Task<bool> TryStartWarmAsync(Workspace template, CancellationToken cancellation, string? assembly = null)
    {
        if (!useWarmHost || (assembly is null && switchedTestAssembly is null))
            return false;
        assembly ??= Path.Combine(template.Root, Path.GetRelativePath(root, switchedTestAssembly!));
        warm = await WarmExecution.TryStartAsync(template, assembly, WarmExecution.BySwitch(selector!), executedTests, timeout, log, cancellation, onlyMutatedFile, killsPerControl,
            testThreads);
        return warm is not null;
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

        if (await TryStartWarmAsync(template, cancellation))
            return true;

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
        // The lease protects the fixed build path, so it is released after the workspace there is deleted.
        using var artifactLease = projectArtifacts;
        using var recordLease = runRecord;
        using var snapshot = inputSnapshot;
        using var projectSnapshot = projectBuildSnapshot;
        using var baseline = baselineWorkspace;
        using var replayInputs = replaySnapshot;
        using var replay = compilerReplay;
        using var switched = switchedWorkspace;
        if (warm is not null)
            await warm.DisposeAsync();
        inMemoryWorkspace?.Dispose();
        if (inMemoryBuild is not null)
            await inMemoryBuild.DisposeAsync();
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
            File.Delete(compilerInputs);
            File.Delete(compilerInputs + ".result");
            await TryStopCompilerAsync();
        }
    }

    private sealed record ProductionCompile(string[] Sources, CSharpParseOptions ParseOptions, string? Output);

    // Returns null when the baseline build did not record exactly one production compile.
    private async Task<ProductionCompile?> ReadCompilerInputsAsync(string project, CancellationToken cancellation)
    {
        buildRecord = null;
        try
        {
            using var stream = File.OpenRead(compilerInputs + ".result");
            buildRecord = await JsonSerializer.DeserializeAsync<BuildRecord>(stream, cancellationToken: cancellation);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        var directory = Path.GetDirectoryName(project)!;
        if (buildRecord is { Production.Length: > 1 } several)
            buildRecord = several with { Production = await FindTestedFirstAsync(several, directory, cancellation) };
        if (buildRecord?.Production is not [{ Arguments.Length: > 0 } inputs, ..])
            return null;

        var compiler = CSharpCommandLineParser.Default.Parse(inputs.Arguments, directory, null);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var generated = inputs.GeneratedSources.Select(path => Path.GetFullPath(path, directory)).ToHashSet(comparer);
        var sources = compiler.SourceFiles
            .Select(file => file.Path)
            .Where(path => !generated.Contains(path) && Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase))
            .Distinct(comparer)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var output = compiler.OutputFileName is { } file ? Path.Combine(compiler.OutputDirectory, file) : null;
        return new ProductionCompile(sources, compiler.ParseOptions, output);
    }

    /// <summary>
    /// Puts the compile whose assembly the tests load before the other target frameworks of the project. Returns nothing when
    /// that is not exactly one.
    /// </summary>
    private async Task<CompilerInputs[]> FindTestedFirstAsync(BuildRecord record, string directory, CancellationToken cancellation)
    {
        if (await QueryTestTargetAsync(baselineWorkspace.Map(InputPath(testProject)), cancellation) is not { } testTarget)
            return [];
        var tested = new List<CompilerInputs>();
        foreach (var compile in record.Production)
        {
            var arguments = CSharpCommandLineParser.Default.Parse(compile.Arguments, directory, null);
            if (arguments.OutputFileName is not { } name || Path.Combine(arguments.OutputDirectory, name) is var output && !File.Exists(output))
                return [];
            var loaded = Path.Combine(Path.GetDirectoryName(testTarget)!, name);
            if (File.Exists(loaded) && await SameContentAsync(output, loaded, cancellation))
                tested.Add(compile);
        }
        return tested is [var first] ? [first, .. record.Production.Where(compile => compile != first)] : [];
    }

    private async Task<(RunResult Result, string[] Paths, string? TargetPath)> DiscoverSourcesAsync(
        string project, string workspace, CancellationToken cancellation)
    {
        var propertiesToQuery = cache is null ? "TargetFrameworks" : "TargetFrameworks,TargetPath";
        var process = await DotnetProcess.RunAsync(Path.GetDirectoryName(project)!, timeout, cancellation,
            "msbuild", project, "-nologo", $"-getProperty:{propertiesToQuery}", "-getItem:Compile");
        if (process.TimedOut)
            return (new RunResult(Outcome.TimedOut, "Production source discovery timed out."), [], null);
        if (process.ExitCode != 0)
            return (new RunResult(Outcome.RunnerError, process.Diagnostics), [], null);

        try
        {
            using var document = JsonDocument.Parse(process.Output);
            var properties = document.RootElement.GetProperty("Properties");
            var frameworks = properties.GetProperty("TargetFrameworks").GetString();
            if (!string.IsNullOrWhiteSpace(frameworks))
                return (new RunResult(Outcome.RunnerError, "The production project must use TargetFramework."), [], null);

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

    private async Task<RunResult> EvaluateAsync(string testProject, CancellationToken cancellation)
    {
        var build = await BuildAsync(testProject, cancellation);
        return build.Outcome == Outcome.Passed ? await TestAsync(testProject, cancellation, minimumThreads: testThreads) : build;
    }

    private async Task<RunResult> BuildAsync(string testProject, CancellationToken cancellation,
        bool rejectFrameworkTypeConflicts = false, CompilerReplay? capture = null, CompilerServer? server = null,
        string[]? additionalArguments = null)
    {
        string[] arguments = server is null
            ? ["build", testProject, "--disable-build-servers", "--nologo"]
            : ["build", testProject, "--nologo", .. server.BuildArguments];
        if (testFramework is not null)
            arguments = [.. arguments, "--framework", testFramework];
        if (capture is not null)
            arguments = [.. arguments, .. capture.CaptureArguments];
        if (additionalArguments is not null)
            arguments = [.. arguments, .. additionalArguments];
        var environment = server is null ? [] : PrivateBuildEnvironment;
        environment.Add(SplitBuild.ShortLived.Key, SplitBuild.ShortLived.Value);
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

        var buildStarted = Stopwatch.GetTimestamp();
        var build = await DotnetProcess.RunAsync(directory, remaining, cancellation, environment, arguments);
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
        CancellationToken cancellation, KeyValuePair<string, string>? selection = null, bool useDirectPlan = false)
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
        var result = await TestAsync(privateProject, cancellation, selection, privateAssembly, direct, testThreads);
        var stage = selection is null ? "control" : "mutant";
        log?.Invoke(FormattableString.Invariant(
            $"Switched {stage} test: {Stopwatch.GetElapsedTime(started).TotalSeconds:F6} s"));
        return result;
    }

    private async Task<RunResult> TestAsync(string testProject, CancellationToken cancellation,
        KeyValuePair<string, string>? selection = null, string? assembly = null, BaselineTestPlan? baseline = null,
        int? minimumThreads = null)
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
        if (minimumThreads is { } minimum)
        {
            var setting = $"{BaselineTestPlan.MinimumThreadsVariable}={minimum:X}";
            arguments = baseline is null ? [.. arguments, "--environment", setting] : [.. arguments, $"--environment:{setting}"];
        }
        if (selection is { } selector)
            arguments = baseline is null
                ? [.. arguments, "--environment", $"{selector.Key}={selector.Value}"]
                : [.. arguments, $"--environment:{selector.Key}={selector.Value}"];
        var test = await DotnetProcess.RunAsync(directory, timeout, cancellation, baseline?.EnvironmentVariables, arguments);
        if (test.TimedOut)
            return new RunResult(Outcome.TimedOut, "Tests timed out.");

        if (!Directory.Exists(results))
            return new RunResult(Outcome.RunnerError, test.Diagnostics);

        return ReadTestResults(Directory.EnumerateFiles(results, "*.trx"), test, ref executedTests);
    }

    internal static RunResult ReadTestResults(IEnumerable<string> paths, ProcessResult test, ref int executedTests)
    {
        try
        {
            var total = 0;
            var failed = 0;
            foreach (var path in paths)
            {
                var summary = ReadSummary(path);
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
            }

            executedTests = total;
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

    private static XElement? ReadSummary(string path)
    {
        // Match XDocument.Load's whitespace and bounded internal entity handling.
        using var reader = XmlReader.Create(path, new XmlReaderSettings
        {
            IgnoreWhitespace = true,
            DtdProcessing = DtdProcessing.Parse,
            XmlResolver = null,
            MaxCharactersFromEntities = 10_000_000
        });
        var summaries = new List<XElement>(2);
        // Read through EOF before SingleOrDefault so malformed XML takes precedence over duplicates.
        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.Depth == 1 && reader.LocalName == "ResultSummary")
            {
                if (summaries.Count == 0)
                {
                    summaries.Add((XElement)XNode.ReadFrom(reader));
                    continue; // ReadFrom already advanced to the next node.
                }
                // Only the name of a second match is needed for LINQ's localized diagnostic.
                if (summaries.Count == 1)
                    summaries.Add(new XElement(reader.LocalName));
            }
            reader.Read();
        }
        return summaries.SingleOrDefault(element => element.Name.LocalName == "ResultSummary");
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
