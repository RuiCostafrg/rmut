using System.ComponentModel;
using System.Text.Json;

namespace Rmut.Cli;

internal sealed class XunitLauncher(IReadOnlyList<ExecutedTest> tests)
{
    internal string Filter { get; } = AttributedCoverage.Filter(tests);

    internal static bool SupportsSettings(string json)
    {
        using var settings = JsonDocument.Parse(json);
        var root = settings.RootElement;
        return root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 5 &&
            root.TryGetProperty("maxParallelThreads", out var threads) &&
            threads.ValueKind == JsonValueKind.Number && threads.TryGetInt32(out var count) && count == 1 &&
            new[] { "parallelizeAssembly", "parallelizeTestCollections", "preEnumerateTheories", "shadowCopy" }
                .All(name => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.False);
    }

    internal static ExecutedTest[]? Failures(string report, IReadOnlyList<ExecutedTest> expected)
    {
        using var data = JsonDocument.Parse(report);
        var root = data.RootElement;
        if (expected.Count == 0 || root.ValueKind != JsonValueKind.Object ||
            root.EnumerateObject().Count() != expected.Count ||
            expected.Select(t => t.DisplayName).Distinct(StringComparer.Ordinal).Count() != expected.Count)
            return null;
        var failures = new List<ExecutedTest>();
        foreach (var test in expected)
        {
            if (test.FilterName != test.DisplayName || !root.TryGetProperty(test.DisplayName, out var passed) ||
                passed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return null;
            if (!passed.GetBoolean())
                failures.Add(test);
        }
        return failures.ToArray();
    }

    internal static bool MatchesFullSuite(string report, IReadOnlyList<ExecutedTest> expected)
    {
        using var data = JsonDocument.Parse(report);
        var root = data.RootElement;
        return expected.Count > 0 && root.ValueKind == JsonValueKind.Object &&
            root.EnumerateObject().Count() == expected.Count &&
            expected.Select(t => t.DisplayName).Distinct(StringComparer.Ordinal).Count() == expected.Count &&
            expected.All(t => t.FilterName is not null && root.TryGetProperty(t.DisplayName, out var method) &&
                method.ValueKind == JsonValueKind.String && method.GetString() == t.FilterName);
    }

    internal async Task<ExecutedTest[]?> TryRunAsync(string assembly, KeyValuePair<string, string> selection,
        TimeSpan timeout, CancellationToken cancellation, bool full = false)
    {
        try
        {
            var directory = Path.GetDirectoryName(assembly)!;
            var config = Path.ChangeExtension(assembly, ".runtimeconfig.json");
            var deps = Path.ChangeExtension(assembly, ".deps.json");
            var settings = Path.Combine(directory, "xunit.runner.json");
            if ((!full && tests.Any(t => t.DisplayName != t.FilterName)) ||
                File.Exists(Path.ChangeExtension(assembly, ".xunit.runner.json")) ||
                !SupportsSettings(await File.ReadAllTextAsync(settings, cancellation)))
                return null;
            using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(deps, cancellation));
            if (!manifest.RootElement.TryGetProperty("libraries", out var libraries) ||
                !libraries.TryGetProperty("xunit.extensibility.execution/2.2.0", out _) ||
                !libraries.TryGetProperty("xunit.core/2.2.0", out _) ||
                // xunit.runner.visualstudio 2.2.0 copies the adapter outside the deps manifest.
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(
                    Path.Combine(directory, "xunit.runner.visualstudio.dotnetcore.testadapter.dll"), cancellation))) !=
                    "8C9C0EA59546E402AFE1483F62E88528227CDBC0DC74A0B8664C5127AF1169A1")
                return null;

            var host = Path.Combine(AppContext.BaseDirectory, "Rmut.XunitHost.dll");
            var report = Path.Combine(directory, $"rmut-{Guid.NewGuid():N}.json");
            var process = await DotnetProcess.RunAsync(directory, timeout, cancellation,
                new Dictionary<string, string> { [selection.Key] = selection.Value },
                ["exec", "--depsfile", deps, "--runtimeconfig", config, host, assembly, report,
                    .. (full ? new[] { "--verify-all" } : tests.Select(t => t.DisplayName))]);
            if (process.TimedOut || process.ExitCode != 0)
                return null;
            var json = await File.ReadAllTextAsync(report, cancellation);
            if (full)
                return MatchesFullSuite(json, tests) ? [] : null;
            return Failures(json, tests);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception
            or JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
