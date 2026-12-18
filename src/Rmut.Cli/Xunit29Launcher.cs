using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

namespace Rmut.Cli;

internal sealed class Xunit29Launcher
{
    internal sealed record Row(string Display, string Method, [property: System.Text.Json.Serialization.JsonRequired] bool Passed);
    private readonly Dictionary<string, string> expected = new(StringComparer.Ordinal);
    public int Count => expected.Count;

    // Only the identities travel across runs. Every case must execute again.
    internal string InventoryHash => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(expected.OrderBy(pair => pair.Key, StringComparer.Ordinal))));

    internal static Xunit29Launcher? MatchSeed(Row[] rows, string hash)
    {
        var suite = new Xunit29Launcher();
        foreach (var row in rows)
            if (row is null || !row.Passed || string.IsNullOrEmpty(row.Display) || string.IsNullOrEmpty(row.Method) ||
                !suite.expected.TryAdd(row.Display, row.Method))
                return null;
        return suite.Count > 0 && suite.InventoryHash == hash ? suite : null;
    }

    // Compare test inputs across the original and switched builds. Production
    // assemblies intentionally change and are checked by the selector guard.
    internal static async Task<string?> TestFingerprintAsync(string assembly, CancellationToken cancellation)
    {
        try
        {
            var directory = Path.GetDirectoryName(assembly)!;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var path in new[] { assembly, Path.ChangeExtension(assembly, ".deps.json"),
                Path.ChangeExtension(assembly, ".runtimeconfig.json"),
                Path.Combine(directory, "xunit.core.dll"), Path.Combine(directory, "xunit.execution.dotnet.dll"),
                Path.Combine(directory, "xunit.runner.visualstudio.testadapter.dll") })
            {
                cancellation.ThrowIfCancellationRequested();
                await using var stream = File.OpenRead(path);
                hash.AppendData(await SHA256.HashDataAsync(stream, cancellation));
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // VSTest can use one definition for many theory rows.
    public static Xunit29Launcher? Read(XElement root)
    {
        var ns = root.Name.Namespace;
        var definitions = new Dictionary<string, string>();
        foreach (var unit in root.Element(ns + "TestDefinitions")?.Elements(ns + "UnitTest") ?? [])
        {
            var method = unit.Element(ns + "TestMethod");
            if ((string?)method?.Attribute("adapterTypeName") != "executor://xunit/VsTestRunner3/netcore/" ||
                (string?)method.Attribute("className") is not { Length: > 0 } type ||
                (string?)method.Attribute("name") is not { Length: > 0 } name ||
                (string?)unit.Attribute("id") is not { Length: > 0 } id ||
                !definitions.TryAdd(id, type + "." + name))
                return null;
        }
        var suite = new Xunit29Launcher();
        foreach (var row in root.Element(ns + "Results")?.Elements() ?? [])
        {
            if (row.Name != ns + "UnitTestResult" || (string?)row.Attribute("outcome") != "Passed" ||
                (string?)row.Attribute("testId") is not { } id || !definitions.TryGetValue(id, out var method) ||
                (string?)row.Attribute("testName") is not { Length: > 0 } display ||
                !suite.expected.TryAdd(display, method))
                return null;
        }
        return suite.Count == 0 ? null : suite;
    }

    internal bool Matches(Xunit29Launcher other) => Count == other.Count &&
        expected.All(pair => other.expected.GetValueOrDefault(pair.Key) == pair.Value);

    internal RunResult? Validate(Row[] rows)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (rows.Length != Count || rows.Any(row => row is null || string.IsNullOrEmpty(row.Display) ||
            !seen.Add(row.Display) || !expected.TryGetValue(row.Display, out var method) || method != row.Method))
            return null;
        var failures = rows.Where(row => !row.Passed).Select(row => row.Display).ToArray();
        return failures.Length == 0 ? new RunResult(Outcome.Passed) :
            new RunResult(Outcome.TestFailed, string.Join(Environment.NewLine, failures));
    }

    internal async Task<RunResult?> TryRunAsync(string assembly, KeyValuePair<string, string>? selection,
        TimeSpan timeout, CancellationToken cancellation) =>
        await ExecuteAsync(assembly, selection, timeout, cancellation) is { } rows ? Validate(rows) : null;

    internal static async Task<Xunit29Launcher?> TryBaselineAsync(string assembly, string hash,
        TimeSpan timeout, CancellationToken cancellation) =>
        await ExecuteAsync(assembly, null, timeout, cancellation, baseline: true) is { } rows ? MatchSeed(rows, hash) : null;

    private static async Task<Row[]?> ExecuteAsync(string assembly, KeyValuePair<string, string>? selection,
        TimeSpan timeout, CancellationToken cancellation, bool baseline = false)
    {
        try
        {
            var directory = Path.GetDirectoryName(assembly)!;
            var config = Path.ChangeExtension(assembly, ".runtimeconfig.json");
            var deps = Path.ChangeExtension(assembly, ".deps.json");
            if (File.Exists(Path.Combine(directory, "xunit.runner.json")) ||
                File.Exists(Path.ChangeExtension(assembly, ".xunit.runner.json")) ||
                File.Exists(assembly + ".config") || !File.Exists(config))
                return null;
            using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(deps, cancellation));
            if (!manifest.RootElement.TryGetProperty("libraries", out var libraries) ||
                !libraries.TryGetProperty("xunit.extensibility.execution/2.9.3", out _) ||
                !libraries.TryGetProperty("xunit.core/2.9.3", out _) ||
                Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(
                    Path.Combine(directory, "xunit.runner.visualstudio.testadapter.dll"), cancellation))) !=
                    "AB3E8B088BD82E55963EEDF765F87F6A3BFFBE8CCD866D3E15A5F40BE5C473A4")
                return null;

            var report = Path.Combine(directory, $"rmut-{Guid.NewGuid():N}.json");
            var host = Path.Combine(AppContext.BaseDirectory, "Rmut.Xunit29Host.dll");
            var process = await DotnetProcess.RunAsync(directory, timeout, cancellation,
                selection is { } edit ? new Dictionary<string, string> { [edit.Key] = edit.Value } : null,
                // Keep the baseline distinguishable in the three-argument process samples.
                baseline ? ["exec", "--runtimeconfig", config, "--depsfile", deps, host, assembly, report]
                    : ["exec", "--depsfile", deps, "--runtimeconfig", config, host, assembly, report]);
            if (process.TimedOut || process.ExitCode != 0)
                return null;
            return JsonSerializer.Deserialize<Row[]>(await File.ReadAllTextAsync(report, cancellation));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception
            or JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
