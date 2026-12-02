using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace Rmut.Cli;

internal sealed record ExecutedTest(Guid Id, string? FilterName);

internal static class AttributedCoverage
{
    internal static string ProbeSource(string selector, string markerPath, string testAssembly) => $$"""

        internal static class {{selector}}_Probe
        {
            private static readonly global::System.Collections.Concurrent.ConcurrentDictionary<string, byte> Recorded = new();

            public static bool Select(string id)
            {
                var selected = global::System.Environment.GetEnvironmentVariable("{{selector}}");
                if (selected is not null)
                    return selected == id;

                var root = {{JsonSerializer.Serialize(markerPath)}};
                try
                {
                    var name = FindTest();
                    var key = name.Length == 0 ? "unattributed" : global::System.Convert.ToHexString(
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
                return false;
            }

            private static string FindTest()
            {
                var name = string.Empty;
                foreach (var frame in new global::System.Diagnostics.StackTrace().GetFrames())
                {
                    var method = frame.GetMethod();
                    if (method is { IsConstructor: true, IsStatic: true })
                        return string.Empty;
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

    internal static bool ReadTests(XElement run, int executed, HashSet<ExecutedTest> tests)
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
            if (result.Name != ns + "UnitTestResult" || outcome is not ("Passed" or "Failed") ||
                !Guid.TryParse(rawId, out var id) || id == Guid.Empty)
                return false;

            string? filterName = null;
            if (definitions?[rawId].ToArray() is [var definition] &&
                definition.Element(ns + "TestMethod") is { } method &&
                ((string?)method.Attribute("adapterTypeName"))?.StartsWith("executor://xunit/", StringComparison.OrdinalIgnoreCase) == true)
            {
                var name = $"{(string?)method.Attribute("className")}.{(string?)method.Attribute("name")}";
                if (name.Split('.').All(part => part.Length > 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')))
                    filterName = name;
            }
            if (!tests.Add(new ExecutedTest(id, filterName)))
                return false;
            counted++;
        }
        return counted == executed;
    }

    internal static bool SameTests(IReadOnlyCollection<ExecutedTest> observed, IReadOnlyCollection<ExecutedTest> expected) =>
        observed.Count == expected.Count && observed.ToHashSet().SetEquals(expected);

    internal static string Filter(IEnumerable<ExecutedTest> tests) => string.Join('|',
        tests.Select(test => test.FilterName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(name => $"FullyQualifiedName={name}"));

    internal static Dictionary<string, IReadOnlyList<ExecutedTest>> ReadMarkers(
        string markerPath, IReadOnlyList<ExecutedTest> baseline)
    {
        var result = new Dictionary<string, IReadOnlyList<ExecutedTest>>(StringComparer.Ordinal);
        var root = new DirectoryInfo(markerPath);
        if (!root.Exists)
            return result;
        var mutants = root.GetFileSystemInfos();
        if (mutants.Any(entry => !IsMarker(entry)))
            return result;
        var tests = baseline.Where(test => test.FilterName is not null).ToLookup(
            test => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(test.FilterName!))), StringComparer.Ordinal);
        foreach (var mutant in mutants.Cast<DirectoryInfo>())
        {
            var hits = mutant.GetFileSystemInfos();
            if (hits.Length == 0 || hits.Any(hit => !IsMarker(hit) || !tests.Contains(hit.Name)))
                continue;
            var covered = hits.SelectMany(hit => tests[hit.Name]).ToArray();
            if (covered.Length < baseline.Count)
                result.Add(mutant.Name, covered);
        }
        return result;
    }

    private static bool IsMarker(FileSystemInfo entry) => entry is DirectoryInfo &&
        (entry.Attributes & FileAttributes.ReparsePoint) == 0 &&
        entry.Name.Length == 64 && entry.Name.All(char.IsAsciiHexDigitUpper);
}
