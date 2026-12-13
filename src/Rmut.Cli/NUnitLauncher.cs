using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Rmut.Cli;

internal sealed class NUnitLauncher(string assembly, IReadOnlyList<ExecutedTest> control)
{
    // Compare the test host inputs across builds. The production dependency is
    // intentionally different and checked separately by the switched build.
    internal static async Task<string?> TestFingerprintAsync(string target, CancellationToken cancellation)
    {
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var path in new[] { target, Path.ChangeExtension(target, ".deps.json"),
                Path.ChangeExtension(target, ".runtimeconfig.json"),
                Path.Combine(Path.GetDirectoryName(target)!, "nunit.framework.dll") })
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

    internal static bool HasDefaultSettings(string trace)
    {
        const string marker = "TestRequestSender.StartTestRun: Sending test run with message: ";
        try
        {
            var messages = File.ReadLines(trace).Where(line => line.Contains(marker, StringComparison.Ordinal))
                .Take(2).ToArray();
            if (messages is not [var line])
                return false;
            using var request = JsonDocument.Parse(line[(line.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..]);
            var root = request.RootElement;
            if (root.GetProperty("MessageType").GetString() != "TestExecution.StartWithSources")
                return false;
            var payload = root.GetProperty("Payload");
            if (payload.GetProperty("TestExecutionContext").GetProperty("TestCaseFilter").ValueKind != JsonValueKind.Null ||
                payload.GetProperty("RunSettings").GetString() is not { } settings)
                return false;
            return SupportsSettings(XElement.Parse(settings));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or KeyNotFoundException or XmlException)
        {
            return false;
        }
    }

    internal static bool SupportsSettings(XElement settings)
    {
        // NUnit, TestRunParameters, collectors and environment overrides can
        // change behavior even when every control test has the same name.
        if (settings.Name != "RunSettings" || settings.HasAttributes ||
            settings.Elements().Any(item => item.Name != "RunConfiguration" && item.Name != "LoggerRunSettings") ||
            settings.Elements("RunConfiguration").ToArray() is not [var config] || config.HasAttributes)
            return false;
        return config.Elements().All(item => !item.HasElements && !item.HasAttributes &&
            item.Name.Namespace == XNamespace.None && item.Name.LocalName switch
            {
                "ResultsDirectory" => true,
                "TargetPlatform" => item.Value.Equals(RuntimeInformation.ProcessArchitecture.ToString(), StringComparison.OrdinalIgnoreCase),
                "IsTargetPlatformInferred" => item.Value.Equals("True", StringComparison.OrdinalIgnoreCase),
                "TargetFrameworkVersion" => item.Value == ".NETCoreApp,Version=v10.0",
                "DesignMode" or "CollectSourceInformation" => item.Value.Equals("False", StringComparison.OrdinalIgnoreCase),
                _ => false
            });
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
