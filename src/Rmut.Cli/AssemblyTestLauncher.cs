using System.Runtime.InteropServices;

namespace Rmut.Cli;

// Mirrors the SDK's DLL forwarding path on the audited SDK. The console
// launches a new testhost for each call and still processes test artifacts.
internal sealed class AssemblyTestLauncher(string console, IReadOnlyDictionary<string, string> environment)
{
    internal static async Task<AssemblyTestLauncher?> TryCreateAsync(string directory, TimeSpan timeout,
        CancellationToken cancellation)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(name =>
                name.StartsWith("VSTEST", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("DOTNET_CLI_VSTEST", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("DOTNET_TEST", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("TESTINGPLATFORM", StringComparison.OrdinalIgnoreCase)))
            return null;

        var sdk = await CompilerServer.FindSdkDirectoryAsync(directory, timeout, cancellation);
        if (sdk is null || Path.GetFileName(sdk) != "10.0.404")
            return null;
        var root = Directory.GetParent(sdk)?.Parent?.FullName;
        var console = Path.Combine(sdk, "vstest.console.dll");
        if (root is null || !File.Exists(Path.Combine(root, "dotnet")) || !File.Exists(console))
            return null;

        return new AssemblyTestLauncher(console, new Dictionary<string, string>
        {
            ["VSTEST_DOTNET_ROOT_PATH"] = root,
            ["VSTEST_DOTNET_ROOT_ARCHITECTURE"] = RuntimeInformation.ProcessArchitecture.ToString(),
        });
    }

    internal PersistentTestController? TryCreateController(string? evaluatedConsole, string directory) =>
        evaluatedConsole == console ? new(console, environment, directory) : null;

    internal async Task<ProcessResult> RunAsync(string directory, string assembly, string results, string? filter,
        KeyValuePair<string, string>? selection, TimeSpan timeout, CancellationToken cancellation,
        string? framework = null)
    {
        var correlation = $"{Environment.ProcessId}_{Guid.NewGuid()}";
        string[] arguments = ["exec", console, assembly, "--logger:trx;LogFilePrefix=rm",
            $"--resultsdirectory:{results}",
            "--artifactsProcessingMode-collect", $"--testSessionCorrelationId:{correlation}"];
        if (filter is not null)
            arguments = [.. arguments, $"--testcasefilter:{filter}"];
        if (framework is not null)
            arguments = [.. arguments, $"--framework:{framework}", "--logger:Console;Verbosity=minimal", "--nologo"];
        if (selection is { } selector)
            arguments = [.. arguments, $"--environment:{selector.Key}={selector.Value}"];
        var result = await DotnetProcess.RunAsync(directory, timeout, cancellation, environment, arguments);
        var artifacts = Path.Combine(Path.GetTempPath(), correlation);
        if (!Directory.Exists(artifacts))
            return result;
        try
        {
            if (result.TimedOut)
                return result;
            var postprocess = await DotnetProcess.RunAsync(directory, timeout, cancellation, environment,
                ["exec", console, "--artifactsProcessingMode-postprocess", $"--testSessionCorrelationId:{correlation}"]);
            return new ProcessResult(result.ExitCode | postprocess.ExitCode,
                result.Output + postprocess.Output, result.Error + postprocess.Error, postprocess.TimedOut);
        }
        finally
        {
            Directory.Delete(artifacts, recursive: true);
        }
    }
}
