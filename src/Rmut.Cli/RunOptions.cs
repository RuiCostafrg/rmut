using System.Diagnostics.CodeAnalysis;

namespace Rmut.Cli;

internal sealed record OutcomeCacheOptions(string CachePath, string InputsPath);

internal enum BaselineBuildMode { Default, SeparateRestore }

internal sealed record RunOptions(string Project, string TestProject, string? Json, bool Switched = false,
    string? SwitchedTestAssembly = null, bool ReuseBaselineBuild = false, int SwitchedWorkers = 1, bool UseCompilerServer = false,
    BaselineBuildMode BaselineBuild = BaselineBuildMode.Default, bool ReplayCompiler = false,
    bool StrykerDiscovery = false, bool ProbeBlocks = false, bool ReuseFreshBuild = false, bool UseFreshCompilerServer = false, bool UseBlockProbeCompilerServer = false,
    bool IgnoreBlocks = false, bool StrykerCompatibility = false, OutcomeCacheOptions? OutcomeCache = null, string? ChangedSourceList = null, bool Xunit29 = false)
{
    public static bool TryParse(string[] args, [NotNullWhen(true)] out RunOptions? options)
    {
        options = null;
        if (args.Length == 0 || args[0] != "run" || args.Length % 2 == 0)
            return false;

        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i += 2)
        {
            if (args[i] is not ("--project" or "--test-project" or "--json" or "--execution" or "--switched-test-assembly" or "--switched-workers" or "--switched-compiler" or "--switched-baseline-build" or "--discovery" or "--block-probes" or "--fresh-build" or "--compatibility" or "--outcome-cache" or "--cache-inputs" or "--changed-source-list" or "--switched-xunit") ||
                string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--") ||
                !paths.TryAdd(args[i], args[i + 1]))
                return false;
        }

        if (!paths.TryGetValue("--project", out var project) ||
            !paths.TryGetValue("--test-project", out var testProject))
            return false;

        var execution = paths.GetValueOrDefault("--execution", "fresh");
        if (execution is not ("fresh" or "switched" or "switched-incremental"))
            return false;

        var assembly = paths.GetValueOrDefault("--switched-test-assembly");
        if (assembly is not null && (execution == "fresh" || Path.IsPathRooted(assembly) ||
            !Path.GetExtension(assembly).Equals(".dll", StringComparison.OrdinalIgnoreCase)))
            return false;

        var discovery = paths.GetValueOrDefault("--discovery", "binary");
        if (discovery is not ("binary" or "stryker"))
            return false;

        var blockProbes = paths.GetValueOrDefault("--block-probes", "off");
        if (blockProbes is not ("off" or "compile" or "compile-private-server" or "ignore" or "ignore-private-server") || (blockProbes != "off" && discovery != "stryker"))
            return false;

        if (execution == "switched-incremental" && assembly is null)
            return false;

        var workers = paths.GetValueOrDefault("--switched-workers", "1");
        if (workers is not ("1" or "2") || (workers == "2" && execution != "switched-incremental"))
            return false;

        var compiler = paths.GetValueOrDefault("--switched-compiler", "standalone");
        if (compiler is not ("standalone" or "private-server" or "private-server-replay") ||
            (compiler != "standalone" && execution != "switched-incremental"))
            return false;

        var baselineBuild = paths.GetValueOrDefault("--switched-baseline-build", "default") switch
        {
            "default" => BaselineBuildMode.Default,
            "separate-restore" => BaselineBuildMode.SeparateRestore,
            _ => (BaselineBuildMode?)null
        };
        if (baselineBuild is null ||
            (baselineBuild != BaselineBuildMode.Default && compiler == "standalone"))
            return false;

        var freshBuild = paths.GetValueOrDefault("--fresh-build", "clean");
        if (freshBuild is not ("clean" or "incremental" or "incremental-private-server"))
            return false;

        var compatibility = paths.GetValueOrDefault("--compatibility", "off");
        if (compatibility is not ("off" or "stryker") || (compatibility == "stryker" && discovery != "stryker"))
            return false;

        var cache = paths.GetValueOrDefault("--outcome-cache");
        var inputs = paths.GetValueOrDefault("--cache-inputs");
        if ((cache is null) != (inputs is null))
            return false;

        var changedSources = paths.GetValueOrDefault("--changed-source-list");
        if (changedSources is not null && (compatibility != "stryker" || blockProbes is not ("ignore" or "ignore-private-server")))
            return false;

        var xunit = paths.GetValueOrDefault("--switched-xunit", "off");
        if (xunit is not ("off" or "default-settings") ||
            (xunit != "off" && (execution != "switched-incremental" || changedSources is null)))
            return false;

        options = new RunOptions(project, testProject, paths.GetValueOrDefault("--json"), execution != "fresh", assembly,
            execution == "switched-incremental", workers == "2" ? 2 : 1, compiler != "standalone", baselineBuild.Value, compiler == "private-server-replay",
            discovery == "stryker", blockProbes != "off", freshBuild != "clean", freshBuild == "incremental-private-server",
            blockProbes is "compile-private-server" or "ignore-private-server", blockProbes is "ignore" or "ignore-private-server",
            compatibility == "stryker", cache is null ? null : new OutcomeCacheOptions(cache, inputs!), changedSources, xunit != "off");
        return true;
    }
}
