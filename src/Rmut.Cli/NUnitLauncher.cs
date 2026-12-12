using System.ComponentModel;
using System.Xml;
using System.Xml.Linq;

namespace Rmut.Cli;

internal sealed class NUnitLauncher(string assembly, IReadOnlyList<ExecutedTest> control)
{
    internal async Task<RunResult?> TryRunAsync(Workspace workspace, KeyValuePair<string, string>? selection,
        TimeSpan timeout, CancellationToken cancellation)
    {
        try
        {
            var target = workspace.Map(assembly);
            var directory = Path.GetDirectoryName(target)!;
            var deps = Path.ChangeExtension(target, ".deps.json");
            var config = Path.ChangeExtension(target, ".runtimeconfig.json");
            if (!File.Exists(target) || !File.Exists(deps) || !File.Exists(config) ||
                !File.Exists(Path.Combine(directory, "nunit.framework.dll")))
                return null;

            // Resolve exactly the assemblies in the private test output. The host
            // exits after one suite, including when a test changes static state.
            var host = Path.Combine(directory, $"rmut-{Guid.NewGuid():N}.dll");
            File.Copy(typeof(NUnitLauncher).Assembly.Location, host);
            var report = Path.ChangeExtension(host, ".xml");
            var environment = selection is { } selector
                ? new Dictionary<string, string> { [selector.Key] = selector.Value } : null;
            var process = await DotnetProcess.RunAsync(directory, timeout, cancellation, environment,
                ["exec", "--depsfile", deps, "--runtimeconfig", config, host, "nunit-host", target, report]);
            if (process.TimedOut || process.ExitCode != 0 || !File.Exists(report))
                return null;
            return Validate(XElement.Load(report), control);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception
            or XmlException or FormatException or OverflowException)
        {
            return null;
        }
    }

    internal static RunResult? Validate(XElement suite, IReadOnlyList<ExecutedTest> expected)
    {
        if (suite.Name != "test-suite" || (string?)suite.Attribute("type") != "Assembly" ||
            expected.Count == 0 || expected.Any(test => string.IsNullOrEmpty(test.NUnitName)) ||
            expected.Select(test => test.NUnitName).Distinct(StringComparer.Ordinal).Count() != expected.Count)
            return null;

        var cases = suite.Descendants("test-case").ToArray();
        if (cases.Length != expected.Count ||
            !cases.Select(test => (string?)test.Attribute("fullname")).Order(StringComparer.Ordinal)
                .SequenceEqual(expected.Select(test => test.NUnitName).Order(StringComparer.Ordinal)) ||
            cases.Any(test => (string?)test.Attribute("result") is not ("Passed" or "Failed") ||
                (string?)test.Attribute("site") is not (null or "Test")) ||
            suite.DescendantsAndSelf("test-suite").Any(group =>
                (string?)group.Attribute("result") != "Passed" &&
                !((string?)group.Attribute("result") == "Failed" && (string?)group.Attribute("site") == "Child")))
            return null;

        var failed = cases.Where(test => (string?)test.Attribute("result") == "Failed").ToArray();
        if ((int?)suite.Attribute("total") != cases.Length || (int?)suite.Attribute("failed") != failed.Length ||
            (int?)suite.Attribute("skipped") is > 0 || (int?)suite.Attribute("inconclusive") is > 0 ||
            (int?)suite.Attribute("passed") != cases.Length - failed.Length ||
            (string?)suite.Attribute("result") != (failed.Length == 0 ? "Passed" : "Failed"))
            return null;
        return failed.Length == 0 ? new RunResult(Outcome.Passed) :
            new RunResult(Outcome.TestFailed, string.Join(Environment.NewLine, failed.Select(test =>
                $"{test.Attribute("fullname")?.Value}: {test.Element("failure")?.Value}")));
    }
}
