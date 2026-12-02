using System.Diagnostics.CodeAnalysis;

namespace Rmut.Cli;

internal sealed record RunOptions(string Project, string TestProject, string? Json, bool Switched = false,
    string? SwitchedTestAssembly = null, bool StrykerDiscovery = false, bool ProbeBlocks = false, bool IgnoreBlocks = false, bool StrykerCompatibility = false)
{
    public static bool TryParse(string[] args, [NotNullWhen(true)] out RunOptions? options)
    {
        options = null;
        if (args.Length == 0 || args[0] != "run" || args.Length % 2 == 0)
            return false;

        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i += 2)
        {
            if (args[i] is not ("--project" or "--test-project" or "--json" or "--execution" or "--switched-test-assembly" or "--discovery" or "--block-probes" or "--compatibility") ||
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

        var blockProbes = paths.GetValueOrDefault("--block-probes", "off");
        if (blockProbes is not ("off" or "compile" or "ignore") || (blockProbes != "off" && discovery != "stryker"))
            return false;

        var compatibility = paths.GetValueOrDefault("--compatibility", "off");
        if (compatibility is not ("off" or "stryker") || (compatibility == "stryker" && discovery != "stryker"))
            return false;

        options = new RunOptions(project, testProject, paths.GetValueOrDefault("--json"), execution == "switched", assembly,
            discovery == "stryker", blockProbes != "off", blockProbes == "ignore", compatibility == "stryker");
        return true;
    }
}
