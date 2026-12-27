using System.Collections;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace Rmut.Cli;

internal sealed record BaselineTestPlan(string Assembly, string Console, string Framework,
    IReadOnlyDictionary<string, string> EnvironmentVariables)
{
    private const string EmptyProperties =
        "'$(VSTestSetting)$(RunSettingsFilePath)$(VSTestTestAdapterPath)$(VSTestTestCaseFilter)$(VSTestLogger)$(VSTestListTests)" +
        "$(VSTestDiag)$(VSTestCLIRunSettings)$(VSTestCollect)$(VSTestBlame)$(VSTestBlameCrash)$(VSTestBlameCrashDumpType)" +
        "$(VSTestBlameCrashCollectAlways)$(VSTestBlameHang)$(VSTestBlameHangDumpType)$(VSTestBlameHangTimeout)" +
        "$(VSTestArtifactsProcessingMode)$(VSTestSessionCorrelationId)" +
        "$(PlatformTarget)$(_Xunit_ImportPropsFile)$(_Xunit_ImportTargetsFile)$(TestingPlatformDotnetTestSupport)" +
        "$(IsTestingPlatformApplication)' == ''";

    public const string CaptureCondition = "'$(IsTestProject)' == 'true' And " + EmptyProperties;
    public const string CaptureLines = "$(TargetPath);$(TargetFrameworkMoniker);$(MSBuildBinPath);$(DOTNET_HOST_PATH);" +
        "$(NETCoreSdkRuntimeIdentifier);$(NuGetPackageRoot);$(VSTestConsolePath);$(VSTestTaskAssemblyFile);$(TraceDataCollectorDirectoryPath)";

    // These package imports were audited for test settings and hooks. An unknown or
    // changed import goes through the project target, including transitive packages.
    private static readonly Dictionary<string, string> PackageImports = new(StringComparer.Ordinal)
    {
        ["xunit.runner.visualstudio/3.1.5/build/net8.0/xunit.runner.visualstudio.props"] = "8325f804d7a43e410a165a5d9c80eec4ffb470ae53738406ee6615beffffd294",
        ["xunit.core/2.9.3/build/xunit.core.props"] = "44101736a334afe42c0ccd588cd92690829629f736a9ee90f78cdc0513e6822c",
        ["xunit.core/2.9.3/build/xunit.core.targets"] = "c7d494c8ec3f36adfd52a3e9f412b7f9f2b68faa7d74eec2850d80c62f52627c",
        ["microsoft.testplatform.testhost/18.12.0/build/net8.0/Microsoft.TestPlatform.TestHost.props"] = "9eded62233df020fbbb75e81337ce455c1de7c55b76a0991f6270b70e21fedb1",
        ["microsoft.testplatform.testhost/18.12.0/build/net8.0/Microsoft.TestPlatform.TestHost.targets"] = "f4deae8fea7fbecd518c9feec8b860861d591eca249f47d13318abe9b75acba8",
        ["microsoft.codecoverage/18.12.0/build/netstandard2.0/Microsoft.CodeCoverage.props"] = "584a16eced25aada4bba74d788c31c6cb0b0fba683fe4bbac532e117aba62e17",
        ["microsoft.codecoverage/18.12.0/build/netstandard2.0/Microsoft.CodeCoverage.targets"] = "b705fe9195883fad3cb209c6788ef071c1d8fc5d4f088ec89acce98d3955edde",
        ["microsoft.net.test.sdk/18.12.0/build/net8.0/Microsoft.NET.Test.Sdk.props"] = "a52a33ff2b93571aaba9311d42b62b6cbb14eb4f71ab580a40eb7e7ffe1f13ba",
        ["microsoft.net.test.sdk/18.12.0/build/net8.0/Microsoft.NET.Test.Sdk.targets"] = "698aafe94e21f817268516d5c31ba7c98b51fa868d26a5e360047d1d2f363e73"
    };

    public static async Task<BaselineTestPlan?> TryReadAsync(CompilerReplay capture, CompilerServer server,
        string testProject, string assembly, Action<string> reject, CancellationToken cancellation)
    {
        try
        {
            if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                return null;
            if (!File.Exists(capture.BaselineTestPath))
            {
                reject("No baseline test settings were captured.");
                return null;
            }
            if (FindAmbientTestOverride() is { } ambient)
            {
                reject($"Ambient test override: {ambient}.");
                return null;
            }
            if (File.Exists(testProject + ".user") || CompilerReplay.HasBuildOverrides(testProject) ||
                !await capture.HasSupportedImportsAsync(server, cancellation, checkCommonTargetsHooks: true))
            {
                reject("Project or common SDK imports are unsupported.");
                return null;
            }

            var entries = await File.ReadAllLinesAsync(capture.BaselineTestPath, cancellation);
            if (entries is not [var target, ".NETCoreApp,Version=v10.0", var sdk, var host, var rid, var packages,
                    var console, "Microsoft.TestPlatform.Build.dll", var collector] ||
                target != assembly || !File.Exists(assembly) ||
                !File.Exists(Path.ChangeExtension(assembly, ".deps.json")) ||
                !File.Exists(Path.ChangeExtension(assembly, ".runtimeconfig.json")) ||
                !server.IsSdkDirectory(sdk) || !IsAuditedSdkBand(Path.GetFileName(sdk)) ||
                console != Path.Combine(sdk, "vstest.console.dll") || !File.Exists(console) ||
                !File.Exists(host) || !Path.IsPathFullyQualified(host) ||
                !rid.EndsWith($"-{RuntimeInformation.ProcessArchitecture}", StringComparison.OrdinalIgnoreCase) ||
                Path.TrimEndingDirectorySeparator(collector) !=
                    Path.Combine(packages, "microsoft.codecoverage", "18.12.0", "build", "netstandard2.0") ||
                !HasAuditedImports(testProject, packages) ||
                !MatchesHash(Path.Combine(sdk, "Microsoft.TestPlatform.targets"),
                    "8e7036c73aa93eef90d38969bb1309920cfe38c78db42b218f6b3fcc8313ff84") ||
                !MatchesHash(Path.Combine(sdk, "Current", "Microsoft.Common.targets", "ImportAfter", "Microsoft.TestPlatform.ImportAfter.targets"),
                    "756dc130cb63c753c0c3e165b6dab8f955cecb5b22e0d34d47c7ff5b726034fe") ||
                !MatchesHash(Path.Combine(sdk, "Current", "Microsoft.Common.targets", "ImportAfter", "Microsoft.NET.Build.Extensions.targets"),
                    "b7818806a224741b051fb1395dcd6c74e436dd46a904e015fdad226dcb34713a"))
            {
                reject("The captured SDK, assembly or audited package inputs do not match.");
                return null;
            }

            return new BaselineTestPlan(assembly, console, entries[1], new Dictionary<string, string>
            {
                ["VSTEST_DOTNET_ROOT_PATH"] = Path.GetDirectoryName(host)!,
                ["VSTEST_DOTNET_ROOT_ARCHITECTURE"] = RuntimeInformation.ProcessArchitecture.ToString()
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
        {
            return null;
        }
    }

    public const string MinimumThreadsVariable = "DOTNET_ThreadPool_ForceMinWorkerThreads";

    /// <summary>
    /// The thread pool minimum that keeps the xUnit adapter from stalling the test process, or why Rmut does not set it.
    /// By default the pool starts one thread for each CPU and adds more only after a delay. The adapter and VSTest can
    /// block that many threads while they wait for work queued on the same pool.
    /// </summary>
    /// <param name="root">Where run settings files can set the environment of the tests, if the project may use one.</param>
    public static (int? Minimum, string? Refusal) ExtraThreadMinimum(string assembly, string? root = null)
    {
        foreach (DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
        {
            var name = (string)entry.Key;
            if (name.StartsWith("DOTNET_ThreadPool_", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("COMPlus_ThreadPool_", StringComparison.OrdinalIgnoreCase))
                return (null, $"The environment sets {name}.");
        }

        try
        {
            var settings = Path.ChangeExtension(assembly, ".runtimeconfig.json");
            if (File.ReadAllText(settings).Contains("System.Threading.ThreadPool.", StringComparison.OrdinalIgnoreCase))
                return (null, $"{Path.GetFileName(settings)} configures the thread pool.");
            if (root is not null && Directory.EnumerateFiles(root, "*.runsettings", new EnumerationOptions { RecurseSubdirectories = true })
                    .FirstOrDefault(file => File.ReadAllText(file).Contains("_ThreadPool_", StringComparison.OrdinalIgnoreCase)) is { } run)
                return (null, $"{Path.GetFileName(run)} configures the thread pool.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, ex.Message);
        }

        // This respects the CPU affinity and quota that the test process will inherit.
        return (System.Environment.ProcessorCount + 1, null);
    }

    // Patch releases of one feature band keep the test console's arguments. The hashes
    // above still reject a patch that changes how `dotnet test` starts it.
    internal static bool IsAuditedSdkBand(string sdk) =>
        sdk.Length == "10.0.4xx".Length && sdk.StartsWith("10.0.4", StringComparison.Ordinal) &&
        char.IsAsciiDigit(sdk[6]) && char.IsAsciiDigit(sdk[7]);

    private static string? FindAmbientTestOverride()
    {
        foreach (DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
        {
            var name = (string)entry.Key;
            if (name.StartsWith("VSTEST", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("RUNSETTINGS", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("TESTINGPLATFORM", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("_XUNIT_IMPORT", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("TraceDataCollectorDirectoryPath", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("DOTNET_TEST_RUNNER", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("NuGetPackageRoot", StringComparison.OrdinalIgnoreCase))
                return name;
        }

        return null;
    }

    private static bool HasAuditedImports(string project, string root)
    {
        if (!Path.IsPathFullyQualified(root))
            return false;

        var obj = Path.Combine(Path.GetDirectoryName(project)!, "obj");
        var prefix = Path.GetFileName(project) + ".nuget.g.";
        var imports = new HashSet<string>(StringComparer.Ordinal);
        foreach (var suffix in new[] { "props", "targets" })
        {
            var document = XDocument.Load(Path.Combine(obj, prefix + suffix));
            foreach (var element in document.Descendants().Where(x => x.Name.LocalName == "Import"))
            {
                var value = (string?)element.Attribute("Project");
                const string packageRoot = "$(NuGetPackageRoot)";
                if (value?.StartsWith(packageRoot, StringComparison.Ordinal) != true)
                    return false;
                var relative = value[packageRoot.Length..].Replace('\\', '/');
                if (!imports.Add(relative) || !PackageImports.TryGetValue(relative, out var hash) ||
                    !MatchesHash(Path.Combine(root, relative), hash))
                    return false;
            }
        }

        return imports.Count == PackageImports.Count;
    }

    private static bool MatchesHash(string path, string expected) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))) == expected;
}
