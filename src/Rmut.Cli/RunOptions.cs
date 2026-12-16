using System.Diagnostics.CodeAnalysis;

namespace Rmut.Cli;

internal sealed record OutcomeCacheOptions(string CachePath, string InputsPath, bool CaptureAttribution = false, bool OverlapValidation = false, bool TestChanges = false);

internal sealed record RunOptions(string Project, string TestProject, string? Json, bool Switched = false,
    string? SwitchedTestAssembly = null, OutcomeCacheOptions? OutcomeCache = null, bool ReplayCompiler = false,
    bool SeparateRestore = false, bool StandaloneReplay = false, bool ReplayBeforeBaselineTest = false, int SwitchedWorkers = 1, bool DirectBaseline = false, bool DirectSwitchedTests = false, string? MutateFile = null, bool AllOperators = false, bool AttributeCoverage = false, bool DirectAssemblyLaunch = false,
    string? ProjectFramework = null, string? TestFramework = null, bool IncludeRelationalReversals = false, bool ReuseProjectBuild = false, bool UseProjectCompilerServer = false, string? ProjectArtifacts = null, bool SingleBuildNode = false, bool NUnitFrameworkLaunch = false, bool XunitFrameworkLaunch = false, bool BaselineAfterBuild = false)
{
    public static bool TryParse(string[] args, [NotNullWhen(true)] out RunOptions? options)
    {
        options = null;
        if (args.Length == 0 || args[0] != "run" || args.Length % 2 == 0)
            return false;

        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i += 2)
        {
            if (args[i] is not ("--project" or "--test-project" or "--json" or "--execution" or "--switched-test-assembly" or "--outcome-cache" or "--cache-inputs" or "--switched-compiler" or "--switched-restore" or "--switched-replay-process" or "--switched-workers" or "--switched-tests-isolated" or "--cache-attribution" or "--switched-baseline" or "--cache-validation" or "--mutate-file" or "--project-framework" or "--test-framework" or "--relational-operators" or "--operators" or "--coverage" or "--switched-project-build" or "--switched-project-compiler" or "--project-build-artifacts" or "--switched-assembly-launch" or "--since-filter") ||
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

        var cache = paths.GetValueOrDefault("--outcome-cache");
        var inputs = paths.GetValueOrDefault("--cache-inputs");
        if ((cache is null) != (inputs is null))
            return false;

        var compiler = paths.GetValueOrDefault("--switched-compiler", "standalone");
        if (compiler is not ("standalone" or "private-server-replay") ||
            (compiler == "private-server-replay" && assembly is null))
            return false;

        var restore = paths.GetValueOrDefault("--switched-restore", "integrated");
        if (restore is not ("integrated" or "separate") ||
            (restore == "separate" && compiler != "private-server-replay"))
            return false;

        var replayProcess = paths.GetValueOrDefault("--switched-replay-process", "shared");
        if (replayProcess is not ("shared" or "standalone" or "before-baseline-test") ||
            (replayProcess != "shared" && compiler != "private-server-replay"))
            return false;

        var workers = paths.GetValueOrDefault("--switched-workers", "1");
        var isolation = paths.GetValueOrDefault("--switched-tests-isolated");
        if (workers is not ("1" or "2") ||
            (workers == "2" && (execution != "switched" || assembly is null || isolation != "true")) ||
            (workers == "1" && isolation is not null))
            return false;

        var attribution = paths.GetValueOrDefault("--cache-attribution", "evaluate");
        if (attribution is not ("evaluate" or "capture") ||
            (attribution == "capture" && (cache is null || compiler != "private-server-replay")))
            return false;

        var baseline = paths.GetValueOrDefault("--switched-baseline", "project");
        if (baseline is not ("project" or "direct" or "direct-all" or "after-build") ||
            (baseline is "direct" or "direct-all" && compiler != "private-server-replay"))
            return false;

        var projectFramework = paths.GetValueOrDefault("--project-framework");
        var testFramework = paths.GetValueOrDefault("--test-framework");
        if (!ValidFramework(projectFramework) || !ValidFramework(testFramework))
            return false;

        var relationalOperators = paths.GetValueOrDefault("--relational-operators", "boundary");
        if (relationalOperators is not ("boundary" or "boundary-and-reversal"))
            return false;

        var operators = paths.GetValueOrDefault("--operators", "shared");
        if (operators is not ("shared" or "all") || (operators == "all" && !paths.ContainsKey("--mutate-file")))
            return false;

        var coverage = paths.GetValueOrDefault("--coverage", "off");
        if (coverage is not ("off" or "attributed") ||
            (coverage == "attributed" && (operators != "all" || assembly is null || compiler != "standalone")) ||
            (operators == "all" && workers == "2" && coverage != "attributed"))
            return false;

        var since = paths.GetValueOrDefault("--since-filter");
        if (since is not null && (since != "test-changes" || cache is null || coverage != "attributed"))
            return false;

        var projectBuild = paths.GetValueOrDefault("--switched-project-build", "clean");
        if (projectBuild is not ("clean" or "reuse-baseline") ||
            (projectBuild == "reuse-baseline" && (execution != "switched" || (assembly is not null && coverage != "attributed"))))
            return false;

        var validation = paths.GetValueOrDefault("--cache-validation", "serial");
        var overlapReplay = attribution == "capture" && replayProcess == "before-baseline-test";
        var overlapProject = cache is not null && projectBuild == "reuse-baseline" && (operators == "shared" || baseline == "after-build");
        if (validation is not ("serial" or "overlap") ||
            (validation == "overlap" && !overlapReplay && !overlapProject))
            return false;

        var launcher = paths.GetValueOrDefault("--switched-assembly-launch", "sdk");
        if (launcher is not ("sdk" or "direct" or "nunit" or "xunit") ||
            (launcher == "xunit" && (coverage != "attributed" || workers != "2")) ||
            (launcher == "nunit" && (projectBuild != "reuse-baseline" || testFramework != "net10.0" || operators != "shared")) ||
            (launcher == "direct" && coverage != "attributed" &&
                (projectBuild != "reuse-baseline" || testFramework != "net10.0")))
            return false;

        var projectCompiler = paths.GetValueOrDefault("--switched-project-compiler", "standalone");
        if (projectCompiler is not ("standalone" or "private-server" or "single-node" or "single-node-private") ||
            (projectCompiler != "standalone" && projectBuild != "reuse-baseline"))
            return false;

        if (baseline == "after-build" && (coverage != "attributed" || projectCompiler != "single-node-private"))
            return false;

        var artifacts = paths.GetValueOrDefault("--project-build-artifacts");
        if (artifacts is not null && (projectBuild != "reuse-baseline" || coverage == "attributed" || inputs is null ||
            !paths.ContainsKey("--mutate-file")))
            return false;

        options = new RunOptions(project, testProject, paths.GetValueOrDefault("--json"), execution == "switched", assembly,
            cache is null ? null : new OutcomeCacheOptions(cache, inputs!, attribution == "capture", validation == "overlap", since is not null), compiler == "private-server-replay",
            restore == "separate", replayProcess == "standalone", replayProcess == "before-baseline-test",
            workers == "2" ? 2 : 1, baseline is "direct" or "direct-all", baseline == "direct-all", paths.GetValueOrDefault("--mutate-file"), operators == "all", coverage == "attributed", launcher is "direct" or "xunit",
            projectFramework, testFramework, relationalOperators == "boundary-and-reversal", projectBuild == "reuse-baseline", projectCompiler is "private-server" or "single-node-private", artifacts,
            projectCompiler is "single-node" or "single-node-private", launcher == "nunit", launcher == "xunit", baseline == "after-build");
        return true;
    }

    private static bool ValidFramework(string? framework) =>
        framework is null || framework.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');
}
