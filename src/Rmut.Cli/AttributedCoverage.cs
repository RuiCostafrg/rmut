using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace Rmut.Cli;

internal sealed record ExecutedTest(Guid Id, string DisplayName, string? FilterName, string? NUnitName = null);

internal static class AttributedCoverage
{
    internal sealed record TestBuild(string Assembly, string Intermediate, string Reference, byte[] OriginalReference)
    {
        internal static async Task<TestBuild?> CaptureAsync(string project, string assembly, CancellationToken cancellation)
        {
            var directory = Path.GetDirectoryName(project)!;
            var bin = Path.Combine(directory, "bin");
            if (!Workspace.Contains(bin, assembly) || !File.Exists(assembly))
                return null;
            var intermediate = Path.Combine(directory, "obj", Path.GetRelativePath(bin, assembly));
            var reference = Path.Combine(Path.GetDirectoryName(intermediate)!, "ref", Path.GetFileName(assembly));
            if (!File.Exists(intermediate) || !File.Exists(reference))
                return null;
            return new TestBuild(assembly, intermediate, reference, await File.ReadAllBytesAsync(reference, cancellation));
        }

        internal async Task<bool> VerifyAsync(string production, string selector, CancellationToken cancellation)
        {
            var dependency = Path.Combine(Path.GetDirectoryName(Assembly)!, Path.GetFileName(production));
            if (!File.Exists(production) || !File.Exists(Assembly) || !File.Exists(dependency) ||
                !File.Exists(Intermediate) || !File.Exists(Reference))
                return false;
            var switched = await File.ReadAllBytesAsync(production, cancellation);
            var copied = await File.ReadAllBytesAsync(dependency, cancellation);
            var tests = await File.ReadAllBytesAsync(Assembly, cancellation);
            var compiled = await File.ReadAllBytesAsync(Intermediate, cancellation);
            var reference = await File.ReadAllBytesAsync(Reference, cancellation);
            return switched.AsSpan().IndexOf(Encoding.Unicode.GetBytes(selector)) >= 0 &&
                switched.AsSpan().SequenceEqual(copied) && tests.AsSpan().SequenceEqual(compiled) &&
                OriginalReference.AsSpan().SequenceEqual(reference);
        }
    }

    internal static string ProbeSource(string selector, string markerPath, string testAssembly) => $$"""

        internal static class {{selector}}_Probe
        {
            private static readonly global::System.Collections.Concurrent.ConcurrentDictionary<string, byte> Recorded = new();

            public static bool Select(string id)
            {
                var selected = global::System.Environment.GetEnvironmentVariable("{{selector}}");
                // Ordinary mutant execution never inspects the stack or writes coverage.
                if (selected is not null && (selected.Length != 65 || selected[0] != '~'))
                    return selected == id;

                var root = {{JsonSerializer.Serialize(markerPath)}};
                if (selected is not null)
                {
                    selected = selected.Substring(1);
                    foreach (var c in selected)
                        if (!(c >= '0' && c <= '9' || c >= 'A' && c <= 'F'))
                            return false;
                    root += "-verify-" + selected;
                }
                try
                {
                    var name = FindTest();
                    var key = name.Length == 0 ? "unattributed" : name == "static-initialization" ? name :
                        global::System.Convert.ToHexString(
                        global::System.Security.Cryptography.SHA256.HashData(global::System.Text.Encoding.UTF8.GetBytes(name)));
                    var path = global::System.IO.Path.Combine(root, id, key);
                    if (Recorded.TryAdd(path, 0))
                        global::System.IO.Directory.CreateDirectory(path);
                }
                catch
                {
                    try { global::System.IO.Directory.CreateDirectory(global::System.IO.Path.Combine(root, "probe-error")); }
                    catch { global::System.Environment.FailFast("Rmut coverage probe failed."); }
                }
                return selected == id;
            }

            private static string FindTest()
            {
                var name = string.Empty;
                foreach (var frame in new global::System.Diagnostics.StackTrace().GetFrames())
                {
                    var method = frame.GetMethod();
                    if (method?.Name == ".cctor")
                        return "static-initialization";
                    var declaring = method?.DeclaringType;
                    if (method is null || declaring is null || declaring.Assembly.GetName().Name != {{JsonSerializer.Serialize(testAssembly)}})
                        continue;

                    foreach (var attribute in method.GetCustomAttributesData())
                    {
                        for (var type = attribute.AttributeType; type is not null; type = type.BaseType!)
                        {
                            if (type.FullName != "Xunit.FactAttribute" || type.Assembly.GetName().Name != "xunit.core")
                                continue;
                            if (name.Length != 0)
                                return string.Empty;
                            name = declaring.FullName + "." + method.Name;
                            break;
                        }
                    }
                }
                return name;
            }
        }
        """;

    internal static string? ReadTests(XElement run, int executed, List<ExecutedTest> tests, List<ExecutedTest>? failedTests)
    {
        var ns = run.Name.Namespace;
        var results = run.Element(ns + "Results")?.Elements().ToArray() ?? [];
        var definitions = run.Element(ns + "TestDefinitions")?.Elements().ToLookup(
            definition => (string?)definition.Attribute("id"));
        var counted = 0;
        foreach (var result in results)
        {
            var outcome = (string?)result.Attribute("outcome");
            if (outcome == "NotExecuted")
                continue;
            var rawId = (string?)result.Attribute("testId");
            var display = (string?)result.Attribute("testName");
            if (result.Name != ns + "UnitTestResult" || outcome is not ("Passed" or "Failed") ||
                string.IsNullOrEmpty(display) || !Guid.TryParse(rawId, out var id) || id == Guid.Empty)
                return $"Unsupported TRX result ({result.Name.LocalName}, {outcome}).";

            var names = definitions?[rawId].Select(definition => FilterName(definition.Element(ns + "TestMethod")))
                .Distinct(StringComparer.Ordinal).ToArray();
            // The old xUnit adapter can report repeated IDs or theory rows.
            // Retain every row and only filter when its definitions agree.
            var methods = definitions?[rawId].Select(item => item.Element(ns + "TestMethod")).ToArray();
            var nunitName = methods is [XElement method] &&
                (string?)method.Attribute("adapterTypeName") == "executor://nunit3testexecutor/" &&
                (string?)method.Attribute("name") == display &&
                (string?)method.Attribute("className") is { Length: > 0 } fixture
                ? $"{fixture}.{display}" : null;
            var test = new ExecutedTest(id, display, names is [var name] ? name : null, nunitName);
            tests.Add(test);
            if (outcome == "Failed")
                failedTests?.Add(test);
            counted++;
        }
        return counted == executed ? null : $"TRX result count {counted} does not match executed count {executed}.";
    }

    private static string? FilterName(XElement? method)
    {
        if (method is null || ((string?)method.Attribute("adapterTypeName"))?.StartsWith("executor://xunit/", StringComparison.OrdinalIgnoreCase) != true)
            return null;
        var name = $"{(string?)method.Attribute("className")}.{(string?)method.Attribute("name")}";
        return name.Split('.').All(part => part.Length > 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            ? name : null;
    }

    internal static bool SameTests(IReadOnlyCollection<ExecutedTest> observed, IReadOnlyCollection<ExecutedTest> expected)
    {
        static IEnumerable<ExecutedTest> Ordered(IEnumerable<ExecutedTest> tests) => tests.OrderBy(test => test.Id)
            .ThenBy(test => test.DisplayName, StringComparer.Ordinal).ThenBy(test => test.FilterName, StringComparer.Ordinal);

        return observed.Count == expected.Count && Ordered(observed).SequenceEqual(Ordered(expected));
    }

    internal static string Filter(IEnumerable<ExecutedTest> tests) =>
        string.Join('|', tests.Select(test => test.FilterName)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(name => $"FullyQualifiedName={name}"));

    internal static IReadOnlyList<ExecutedTest>? SharedControl(
        IReadOnlyDictionary<string, IReadOnlyList<ExecutedTest>> covering, IReadOnlyList<ExecutedTest> baseline)
    {
        if (covering.Count < 2)
            return null;

        var names = covering.Values.SelectMany(tests => tests).Select(test => test.FilterName)
            .ToHashSet(StringComparer.Ordinal);
        // Select from the baseline to retain the multiplicity of xUnit theory rows.
        var cohort = baseline.Where(test => names.Contains(test.FilterName)).ToArray();
        var largest = covering.Values.Max(tests => tests.Count);
        return cohort.Length < baseline.Count && cohort.Length <= 2 * largest ? cohort : null;
    }

    internal static Dictionary<string, HashSet<string>>? ReadHits(string markerPath)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var root = new DirectoryInfo(markerPath);
        if (!root.Exists)
            return result;
        foreach (var mutant in root.GetFileSystemInfos())
        {
            if (!IsMarker(mutant))
                return null;
            var hits = ((DirectoryInfo)mutant).GetFileSystemInfos();
            if (hits.Length == 0 || hits.Any(hit => !IsMarker(hit) &&
                (hit is not DirectoryInfo || (hit.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    hit.Name is not ("unattributed" or "static-initialization"))))
                return null;
            result.Add(mutant.Name, hits.Select(hit => hit.Name).ToHashSet(StringComparer.Ordinal));
        }
        return result;
    }

    internal static bool ConfirmUncovered(string id, IReadOnlySet<string> originalHits,
        string verificationPath, IReadOnlyList<ExecutedTest> baseline, IReadOnlyList<ExecutedTest> observed)
    {
        if (originalHits.Count == 0 || originalHits.Contains(id) || baseline.Count == 0 ||
            !SameTests(observed, baseline))
            return false;
        var repeated = ReadHits(verificationPath);
        return repeated is not null && originalHits.SetEquals(repeated.Keys);
    }

    internal static Dictionary<string, IReadOnlyList<ExecutedTest>> AttributeHits(
        Dictionary<string, HashSet<string>> hitsByMutant, IReadOnlyList<ExecutedTest> baseline)
    {
        var result = new Dictionary<string, IReadOnlyList<ExecutedTest>>(StringComparer.Ordinal);
        var tests = baseline.Where(test => test.FilterName is not null).ToLookup(
            test => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(test.FilterName!))), StringComparer.Ordinal);
        foreach (var (mutant, hits) in hitsByMutant)
        {
            if (hits.Any(hit => !tests.Contains(hit)))
                continue;
            var covered = hits.SelectMany(hit => tests[hit]).ToArray();
            if (covered.Length < baseline.Count)
                result.Add(mutant, covered);
        }
        return result;
    }

    private static bool IsMarker(FileSystemInfo entry) => entry is DirectoryInfo &&
        (entry.Attributes & FileAttributes.ReparsePoint) == 0 &&
        entry.Name.Length == 64 && entry.Name.All(char.IsAsciiHexDigitUpper);
}
