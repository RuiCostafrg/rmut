using System.Diagnostics.CodeAnalysis;

namespace Rmut.Cli;

internal sealed record OutcomeCacheOptions(string CachePath, string InputsPath, bool CaptureAttribution = false, bool OverlapValidation = false);

internal sealed record ProjectArtifactOptions(string Directory, string InputsPath);

/// <param name="Configuration">The options that the user gave. A run can start over with others.</param>
/// <param name="ReuseBuild">Whether to keep the original build too, and to start from the one of the last run.</param>
/// <param name="ReuseFailures">Whether to repeat the build failures of files that did not change since the last run.</param>
internal sealed record RunRecordOptions(string Directory, string InputsPath, string? Configuration = null, bool ReuseBuild = false,
    bool ReuseFailures = false);

internal sealed record RunOptions(string Project, string TestProject, string? Json, bool Switched = false,
    string? SwitchedTestAssembly = null, OutcomeCacheOptions? OutcomeCache = null, bool ReplayCompiler = false,
    bool SeparateRestore = false, bool StandaloneReplay = false, bool ReplayBeforeBaselineTest = false, int SwitchedWorkers = 1, bool DirectBaseline = false, bool DirectSwitchedTests = false, bool StrykerDiscovery = false, bool WarmTestHost = false, bool SplitBuild = false, bool ExtraTestThread = false,
    string? MutateFile = null, string? TestFramework = null,
    bool ReuseProjectBuild = false, bool UseProjectCompilerServer = false, bool SkipOriginalAnalyzers = false, ProjectArtifactOptions? ProjectArtifacts = null,
    bool BuildMutantsInMemory = false, bool MethodCopies = false, int KillsPerControl = WarmExecution.DefaultKillsPerControl,
    RunRecordOptions? RunRecord = null, bool Coverage = false)
{
    /// <summary>
    /// Every option, also those added later, except the name of the report. The threads of the tests are left out, because a
    /// run can go back to the default. The record names the setting that was really used.
    /// </summary>
    public RunOptions WithRecordedConfiguration() => RunRecord is { Configuration: null } record
        ? this with { RunRecord = record with { Configuration = (this with { Json = null, ExtraTestThread = false }).ToString() } }
        : this;

    public static bool TryParse(string[] args, [NotNullWhen(true)] out RunOptions? options)
    {
        options = null;
        if (args.Length == 0 || args[0] != "run" || args.Length % 2 == 0)
            return false;

        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i += 2)
        {
            if (args[i] is not ("--project" or "--test-project" or "--json" or "--execution" or "--switched-test-assembly" or "--discovery" or "--outcome-cache" or "--cache-inputs" or "--switched-compiler" or "--switched-restore" or "--switched-replay-process" or "--switched-workers" or "--switched-tests-isolated" or "--cache-attribution" or "--switched-baseline" or "--cache-validation" or "--switched-test-host" or "--test-host" or "--switched-build" or "--switched-baseline-threads" or "--mutate-file" or "--test-framework" or "--switched-project-build" or "--switched-project-compiler" or "--switched-original-build" or "--project-build-artifacts" or "--mutant-build" or "--since-last-run" or "--last-build" or "--last-build-failures" or "--original-build" or "--test-threads" or "--coverage") ||
                string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--") ||
                !paths.TryAdd(args[i], args[i + 1]))
                return false;
        }

        if (!paths.TryGetValue("--project", out var project) ||
            !paths.TryGetValue("--test-project", out var testProject))
            return false;

        var execution = paths.GetValueOrDefault("--execution", "fresh");
        if (execution is not ("fresh" or "switched"))
            return false;

        var assembly = paths.GetValueOrDefault("--switched-test-assembly");
        if (assembly is not null && (execution != "switched" || Path.IsPathRooted(assembly) ||
            !Path.GetExtension(assembly).Equals(".dll", StringComparison.OrdinalIgnoreCase)))
            return false;

        var discovery = paths.GetValueOrDefault("--discovery", "binary");
        if (discovery is not ("binary" or "stryker"))
            return false;

        var cache = paths.GetValueOrDefault("--outcome-cache");
        var inputs = paths.GetValueOrDefault("--cache-inputs");
        var artifacts = paths.GetValueOrDefault("--project-build-artifacts");
        // A record of the last run already selects the files. The outcome cache expects every outcome of a run.
        var record = paths.GetValueOrDefault("--since-last-run");
        if ((cache is null && artifacts is null && record is null) != (inputs is null) ||
            (record is not null && (cache is not null || paths.ContainsKey("--mutate-file"))))
            return false;

        var projectBuild = paths.GetValueOrDefault("--switched-project-build", "clean");
        var reuse = projectBuild == "reuse-baseline";
        if (projectBuild is not ("clean" or "reuse-baseline") || (reuse && (execution != "switched" || assembly is not null)))
            return false;

        var projectCompiler = paths.GetValueOrDefault("--switched-project-compiler", "standalone");
        if (projectCompiler is not ("standalone" or "private-server") || (projectCompiler == "private-server" && !reuse))
            return false;

        // The artifacts are valid only when nothing except this one file changed.
        if (artifacts is not null && (!reuse || !paths.ContainsKey("--mutate-file")))
            return false;

        // The outcome cache describes builds that MSBuild made.
        var mutantBuild = paths.GetValueOrDefault("--mutant-build", "msbuild");
        var inMemory = mutantBuild is "in-memory" or "method-copies";
        if ((mutantBuild != "msbuild" && !inMemory) || (inMemory && (execution != "fresh" || cache is not null)))
            return false;

        // The second is the older name.
        if (paths.ContainsKey("--original-build") && paths.ContainsKey("--switched-original-build"))
            return false;
        var originalBuild = paths.GetValueOrDefault("--original-build") ?? paths.GetValueOrDefault("--switched-original-build", "normal");
        if (originalBuild is not ("normal" or "without-analyzers") || (originalBuild == "without-analyzers" && !reuse && !inMemory))
            return false;

        // Only these mutant builds keep a copy of the original build.
        var lastBuild = paths.GetValueOrDefault("--last-build", "ignore");
        if (lastBuild is not ("ignore" or "reuse") || (lastBuild == "reuse" && (record is null || !inMemory)))
            return false;

        var lastFailures = paths.GetValueOrDefault("--last-build-failures", "ignore");
        if (lastFailures is not ("ignore" or "reuse") || (lastFailures == "reuse" && (record is null || !inMemory)))
            return false;

        var compiler = paths.GetValueOrDefault("--switched-compiler", "standalone");
        if (compiler is not ("standalone" or "private-server-replay") ||
            (compiler == "private-server-replay" && assembly is null))
            return false;

        // The second is the older name.
        if (paths.ContainsKey("--test-host") && paths.ContainsKey("--switched-test-host"))
            return false;
        var testHost = paths.GetValueOrDefault("--test-host") ?? paths.GetValueOrDefault("--switched-test-host", "fresh");
        if (testHost is not ("fresh" or "warm") || (testHost == "warm" && assembly is null && !reuse && !inMemory) ||
            (mutantBuild == "method-copies" && testHost != "warm"))
            return false;

        // Only the assembly with the method copies can record which code the tests reach.
        var coverage = paths.GetValueOrDefault("--coverage", "off");
        if (coverage is not ("off" or "all") || (coverage == "all" && mutantBuild != "method-copies"))
            return false;

        var restore = paths.GetValueOrDefault("--switched-restore", "integrated");
        if (restore is not ("integrated" or "separate") ||
            (restore == "separate" && compiler != "private-server-replay"))
            return false;

        var replayProcess = paths.GetValueOrDefault("--switched-replay-process", "shared");
        if (replayProcess is not ("shared" or "standalone" or "before-baseline-test") ||
            (replayProcess != "shared" && compiler != "private-server-replay"))
            return false;

        var build = paths.GetValueOrDefault("--switched-build", "together");
        if (build is not ("together" or "split") ||
            (build == "split" && replayProcess != "before-baseline-test"))
            return false;

        var workers = paths.GetValueOrDefault("--switched-workers", "1");
        var isolation = paths.GetValueOrDefault("--switched-tests-isolated");
        if (workers is not ("1" or "2") ||
            (workers == "2" && (execution != "switched" || assembly is null || isolation != "true")) ||
            (workers == "2" && testHost == "warm") ||
            (workers == "1" && isolation is not null))
            return false;

        var attribution = paths.GetValueOrDefault("--cache-attribution", "evaluate");
        if (attribution is not ("evaluate" or "capture") ||
            (attribution == "capture" && (cache is null || compiler != "private-server-replay")))
            return false;

        var validation = paths.GetValueOrDefault("--cache-validation", "serial");
        if (validation is not ("serial" or "overlap") ||
            (validation == "overlap" && (attribution != "capture" || replayProcess != "before-baseline-test")))
            return false;

        var baseline = paths.GetValueOrDefault("--switched-baseline", "project");
        if (baseline is not ("project" or "direct" or "direct-all") ||
            (baseline != "project" && compiler != "private-server-replay"))
            return false;

        // The second is the older name.
        if (paths.ContainsKey("--test-threads") && paths.ContainsKey("--switched-baseline-threads"))
            return false;
        var testThreads = paths.GetValueOrDefault("--test-threads") ?? paths.GetValueOrDefault("--switched-baseline-threads", "default");
        if (testThreads is not ("default" or "extra") || (testThreads == "extra" && baseline == "project" && !inMemory))
            return false;

        // The outcome cache and compiler replay evaluate the test project without a framework.
        var testFramework = paths.GetValueOrDefault("--test-framework");
        if (testFramework is not null && (cache is not null || compiler == "private-server-replay" ||
            !testFramework.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-')))
            return false;

        options = new RunOptions(project, testProject, paths.GetValueOrDefault("--json"), execution == "switched", assembly,
            cache is null ? null : new OutcomeCacheOptions(cache, inputs!, attribution == "capture", validation == "overlap"), compiler == "private-server-replay",
            restore == "separate", replayProcess == "standalone", replayProcess == "before-baseline-test",
            workers == "2" ? 2 : 1, baseline != "project", baseline == "direct-all", discovery == "stryker", testHost == "warm", build == "split", testThreads == "extra",
            paths.GetValueOrDefault("--mutate-file"), testFramework,
            projectBuild == "reuse-baseline", projectCompiler == "private-server", originalBuild == "without-analyzers",
            artifacts is null ? null : new ProjectArtifactOptions(artifacts, inputs!),
            inMemory, mutantBuild == "method-copies",
            RunRecord: record is null ? null : new RunRecordOptions(record, inputs!, ReuseBuild: lastBuild == "reuse", ReuseFailures: lastFailures == "reuse"),
            Coverage: coverage == "all");
        return true;
    }
}
