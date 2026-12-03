using System.Diagnostics.CodeAnalysis;
using System.Xml;
using System.Xml.Linq;

namespace Rmut.Cli;

internal sealed class CompilerReplay : IDisposable
{
    private readonly DirectoryInfo capture = Directory.CreateTempSubdirectory("rmut-compiler-plan-");
    private readonly string project;
    private readonly string targetPath;
    private readonly string framework;
    private readonly string testAssembly;
    private readonly string testProject;
    private readonly string? testProjectContents;
    private readonly string projectContents;
    private readonly bool directBaseline;

    private CompilerReplay(string project, string framework, string testProject, string testAssembly, bool captureAttribution, bool directBaseline, string? stableTarget)
    {
        this.project = project;
        this.framework = framework;
        this.testAssembly = testAssembly;
        this.testProject = testProject;
        this.directBaseline = directBaseline;
        var target = new XElement("Project",
            new XElement("Target", new XAttribute("Name", "RmutCaptureCompilerPlan"),
                new XAttribute("AfterTargets", "CoreCompile"),
                new XAttribute("Condition", "'$(MSBuildProjectFullPath)' == '$(RmutCaptureProject)'"),
                new XElement("WriteLinesToFile", new XAttribute("File", "$(RmutCapturePath)"),
                    new XAttribute("Lines", "@(CscCommandLineArgs)"), new XAttribute("Overwrite", "true")),
                new XElement("WriteLinesToFile", new XAttribute("File", "$(RmutCaptureImports)"),
                    new XAttribute("Lines", "$(MSBuildToolsVersion);$(MSBuildExtensionsPath);$(MSBuildUserExtensionsPath)"),
                    new XAttribute("Overwrite", "true")),
                new XElement("WriteLinesToFile", new XAttribute("File", "$(RmutCaptureDiscovery)"),
                    new XAttribute("Lines", "$(TargetPath);$(MSBuildBinPath);@(Compile->'%(FullPath)')"),
                    new XAttribute("Overwrite", "true"))));
        try
        {
            projectContents = File.ReadAllText(project);
            if (captureAttribution)
            {
                testProjectContents = File.ReadAllText(testProject);
                target.Add(new XElement("Target", new XAttribute("Name", "RmutCaptureTestAttribution"),
                    new XAttribute("AfterTargets", "CoreCompile"),
                    new XAttribute("Condition", "'$(MSBuildProjectFullPath)' == '$(RmutCaptureTestProject)'"),
                    new XElement("WriteLinesToFile", new XAttribute("File", "$(RmutCaptureAttribution)"),
                        new XAttribute("Lines", "$(MSBuildSDKsPath);$(ProjectAssetsFile);$(TargetPath)"),
                        new XAttribute("Overwrite", "true"))));
            }
            if (directBaseline)
                target.Add(new XElement("Target", new XAttribute("Name", "RmutCaptureBaselineTest"),
                    new XAttribute("AfterTargets", "Build"),
                    new XAttribute("Condition", "'$(MSBuildProjectFullPath)' == '$(RmutCaptureTestProject)' And " + BaselineTestPlan.CaptureCondition),
                    new XElement("WriteLinesToFile", new XAttribute("File", "$(RmutCaptureBaselineTest)"),
                        new XAttribute("Lines", BaselineTestPlan.CaptureLines), new XAttribute("Overwrite", "true"))));
            if (stableTarget is not null)
                target.Add(new XElement("Target", new XAttribute("Name", "RmutCaptureTestCompilation"),
                    new XAttribute("AfterTargets", "CoreCompile"),
                    new XAttribute("Condition", "'$(MSBuildProjectFullPath)' == '$(RmutCaptureTestProject)'"),
                    new XElement("WriteLinesToFile", new XAttribute("File", "$(RmutCaptureTestCompilation)"),
                        new XAttribute("Lines", "@(CscCommandLineArgs)"), new XAttribute("Overwrite", "true"))));
            targetPath = stableTarget ?? Path.Combine(capture.FullName, "capture.targets");
            if (!File.Exists(targetPath) || File.ReadAllText(targetPath) != target.ToString())
                File.WriteAllText(targetPath, target.ToString());
        }
        catch
        {
            capture.Delete(recursive: true);
            throw;
        }
    }

    private string PlanPath => Path.Combine(capture.FullName, "arguments.txt");

    private string ImportsPath => Path.Combine(capture.FullName, "imports.txt");

    private string DiscoveryPath => Path.Combine(capture.FullName, "discovery.txt");

    public string BaselineTestPath => Path.Combine(capture.FullName, "baseline-test.txt");

    private string TestCompilationPath => Path.Combine(capture.FullName, "test-arguments.txt");

    public bool TestCompilationSkipped => File.Exists(TestCompilationPath) &&
        new FileInfo(TestCompilationPath).Length == 0;

    private string AttributionPath => Path.Combine(capture.FullName, "attribution.txt");

    public string[] CaptureArguments => ["-p:ProvideCommandLineArgs=true",
        $"-p:CustomAfterMicrosoftCommonTargets={targetPath}",
        $"-p:RmutCaptureProject={project}", $"-p:RmutCapturePath={PlanPath}", $"-p:RmutCaptureImports={ImportsPath}",
        $"-p:RmutCaptureDiscovery={DiscoveryPath}",
        .. (testProjectContents is not null || directBaseline ? new[] { $"-p:RmutCaptureTestProject={testProject}" } : []),
        .. (testProjectContents is not null ? new[] { $"-p:RmutCaptureAttribution={AttributionPath}" } : []),
        .. (directBaseline ? new[] { $"-p:RmutCaptureBaselineTest={BaselineTestPath}" } : []),
        $"-p:RmutCaptureTestCompilation={TestCompilationPath}"];

    public static CompilerReplay? TryCreate(string project, string testProject, string testAssembly, CompilerServer server, bool captureAttribution, bool directBaseline, out string? rejection, string? stableTarget = null)
    {
        rejection = "Project settings are outside the supported compiler replay scope.";
        string[] overrides = ["CustomAfterMicrosoftCommonTargets", "CustomBeforeMicrosoftCommonTargets",
            "CustomBeforeMicrosoftCommonProps", "CustomAfterMicrosoftCommonProps",
            "CustomBeforeDirectoryBuildProps", "CustomAfterDirectoryBuildProps",
            "CustomBeforeDirectoryBuildTargets", "CustomAfterDirectoryBuildTargets",
            "DirectoryBuildPropsPath", "DirectoryBuildTargetsPath",
            "MSBuildUserExtensionsPath", "MSBuildProjectExtensionsPath", "CscToolPath", "CscToolExe"];
        var ambientOverride = overrides.FirstOrDefault(name => Environment.GetEnvironmentVariable(name) is not null)
            ?? server.FindSdkEnvironmentOverride();
        if (ambientOverride is not null)
        {
            rejection = $"MSBuild environment override {ambientOverride}.";
            return null;
        }
        if (new[] { project, testProject, testAssembly }.Any(path => path.IndexOfAny([';', '\'', '$', '%']) >= 0))
            return null;

        try
        {
            if (server.HasSdkCommonTargetsHook() || HasBuildOverrides(project) || HasBuildOverrides(testProject))
            {
                rejection = "The workspace or SDK defines custom build imports.";
                return null;
            }

            var production = XDocument.Load(project).Root;
            var tests = XDocument.Load(testProject).Root;
            if (!IsSimpleSdkProject(production) || !IsSimpleSdkProject(tests) ||
                production.Elements().Any(element => element.Name != "PropertyGroup"))
                return null;

            var framework = Framework(production);
            if (framework is null || framework != Framework(tests) ||
                !System.Text.RegularExpressions.Regex.IsMatch(framework, @"\Anet[0-9]+\.[0-9]+\z"))
                return null;

            var items = tests.Elements("ItemGroup").SelectMany(group => group.Elements()).ToArray();
            var references = items.Where(item => item.Name == "ProjectReference").ToArray();
            if (references.Length != 1 || references[0].HasElements || references[0].Attributes().Count() != 1 ||
                (string?)references[0].Attribute("Include") is not { } include ||
                !Path.GetFullPath(include.Replace('\\', Path.DirectorySeparatorChar),
                    Path.GetDirectoryName(testProject)!).Equals(project, StringComparison.Ordinal))
                return null;

            foreach (var item in items.Where(item => item != references[0]))
            {
                if (item.Name != "PackageReference" || item.HasElements ||
                    (string?)item.Attribute("Include") is not ("Microsoft.NET.Test.Sdk" or "xunit" or "xunit.runner.visualstudio") ||
                    (string?)item.Attribute("Version") is not { } version || !Version.TryParse(version, out _) ||
                    item.Attributes().Any(attribute => attribute.Name.LocalName is not ("Include" or "Version" or "PrivateAssets")))
                    return null;
            }

            if (Path.GetFileNameWithoutExtension(project).Equals(
                Path.GetFileNameWithoutExtension(testProject), StringComparison.OrdinalIgnoreCase))
                return null;

            var expectedTest = Path.Combine(Path.GetDirectoryName(testProject)!, "bin", "Debug", framework,
                Path.GetFileNameWithoutExtension(testProject) + ".dll");
            if (expectedTest != testAssembly)
                return null;
            rejection = null;
            return new CompilerReplay(project, framework, testProject, testAssembly, captureAttribution, directBaseline, stableTarget);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
        {
            return null;
        }
    }

    private static bool IsSimpleSdkProject([NotNullWhen(true)] XElement? project) =>
        project?.Name == "Project" && (string?)project.Attribute("Sdk") == "Microsoft.NET.Sdk" &&
        project.Attributes().Count() == 1 &&
        project.Elements().All(group => !group.HasAttributes && (group.Name == "ItemGroup" ||
            (group.Name == "PropertyGroup" && group.Elements().All(property =>
                !property.HasAttributes && !property.HasElements &&
                property.Name.LocalName is "TargetFramework" or "IsTestProject" or "IsPackable"))));

    private static string? Framework(XElement project)
    {
        var frameworks = project.Elements("PropertyGroup").Elements("TargetFramework").ToArray();
        return frameworks.Length == 1 ? frameworks[0].Value : null;
    }

    internal static bool HasBuildOverrides(string project)
    {
        string[] overrides = ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props",
            "Directory.Build.rsp", "MSBuild.rsp", "global.json"];
        for (var directory = Path.GetDirectoryName(project); directory is not null; directory = Path.GetDirectoryName(directory))
        {
            if (overrides.Any(file => File.Exists(Path.Combine(directory, file))))
                return true;
        }

        return false;
    }

    public string? Rejection { get; private set; }

    internal sealed record Discovery(string TargetPath, string[] Sources);

    public async Task<Discovery?> TryDiscoverAsync(CompilerServer server, CancellationToken cancellation)
    {
        try
        {
            if (!File.Exists(DiscoveryPath) || !await HasSupportedImportsAsync(server, cancellation) ||
                HasBuildOverrides(project) || File.ReadAllText(project) != projectContents)
                return null;

            var entries = await File.ReadAllLinesAsync(DiscoveryPath, cancellation);
            if (entries.Length < 3 || !server.IsSdkDirectory(entries[1]) ||
                !Path.IsPathFullyQualified(entries[0]) || !File.Exists(entries[0]))
                return null;

            // Check the captured authored items against the intact private project
            // after baseline tests. Ambiguous default globs go through MSBuild.
            var directory = Path.GetDirectoryName(project)!;
            bool Authored(string path) => Workspace.Contains(directory, path) &&
                !Workspace.Contains(Path.Combine(directory, "obj"), path) &&
                !Workspace.Contains(Path.Combine(directory, "bin"), path) &&
                Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase);
            if (entries.Skip(2).Any(path => !Path.IsPathFullyQualified(path) || !Workspace.Contains(directory, path)))
                return null;
            var paths = entries.Skip(2).Where(Authored).Distinct().Order(StringComparer.Ordinal).ToArray();
            var actual = Directory.EnumerateFiles(directory, "*.cs", new EnumerationOptions
                { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
                .Where(Authored).Order(StringComparer.Ordinal);
            if (paths.Length == 0 || !paths.SequenceEqual(actual, StringComparer.Ordinal))
                return null;

            return new Discovery(entries[0], paths);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public async Task<CacheAttribution?> TryReadCacheAttributionAsync(CompilerServer server,
        CancellationToken cancellation)
    {
        if (testProjectContents is null)
            return null;

        try
        {
            if (HasBuildOverrides(testProject) || File.ReadAllText(testProject) != testProjectContents ||
                !await HasSupportedImportsAsync(server, cancellation))
                return null;

            var entries = await File.ReadAllLinesAsync(AttributionPath, cancellation);
            if (entries.Length != 3 || entries.Any(entry => !Path.IsPathFullyQualified(entry)) ||
                !Path.GetFileName(entries[0]).Equals("Sdks", StringComparison.Ordinal) ||
                Directory.GetParent(entries[0]) is not { } sdk || !server.IsSdkDirectory(sdk.FullName) ||
                !Path.GetRelativePath(testAssembly, entries[2]).Equals(".", StringComparison.Ordinal))
                return null;

            return new CacheAttribution(entries[0], entries[1], entries[2]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal async Task<bool> HasSupportedImportsAsync(CompilerServer server, CancellationToken cancellation,
        bool checkCommonTargetsHooks = false)
    {
        if (!File.Exists(ImportsPath))
            return false;
        var imports = await File.ReadAllLinesAsync(ImportsPath, cancellation);
        return imports.Length == 3 && Path.GetFileName(imports[0]) == imports[0] &&
            imports.Skip(1).Select(path => path.Replace('\\', Path.DirectorySeparatorChar))
                .All(path => Path.IsPathFullyQualified(path) && !HasWildcardImports(path, imports[0], server.IsSdkDirectory(path)) &&
                    (!checkCommonTargetsHooks ||
                        (!File.Exists(Path.Combine(path, "v" + imports[0], "Custom.Before.Microsoft.Common.targets")) &&
                         !File.Exists(Path.Combine(path, "v" + imports[0], "Custom.After.Microsoft.Common.targets")))));
    }

    public async Task<bool?> TryBuildAsync(CompilerServer server, TimeSpan timeout, CancellationToken cancellation, bool standalone, Func<Task>? beforeCompilation, Action<string>? log)
    {
        Rejection = "The SDK did not write a compiler plan.";
        if (!File.Exists(PlanPath) || !File.Exists(ImportsPath))
            return null;
        Rejection = "The SDK import paths are unsupported or contain custom imports.";
        if (!await HasSupportedImportsAsync(server, cancellation))
            return null;

        var directory = Path.GetDirectoryName(project)!;
        var stem = Path.GetFileNameWithoutExtension(project);
        var intermediate = Path.Combine(directory, "obj", "Debug", framework);
        var assembly = Path.Combine(intermediate, stem + ".dll");
        var reference = Path.Combine(intermediate, "refint", stem + ".dll");
        var symbols = Path.ChangeExtension(assembly, ".pdb");
        var testDirectory = Path.GetDirectoryName(testAssembly)!;
        var destination = Path.Combine(testDirectory, stem + ".dll");
        Rejection = "The captured compiler inputs or outputs are outside the supported layout.";
        var arguments = await File.ReadAllLinesAsync(PlanPath, cancellation);
        if (arguments.Any(arg => arg.StartsWith('@') ||
                new[] { "/generatedfilesout:", "/doc:", "/errorlog:", "/pdb:" }
                    .Any(prefix => arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) ||
            arguments.Where(arg => arg.StartsWith("/analyzer:", StringComparison.OrdinalIgnoreCase))
                .Any(arg => !server.IsSdkAnalyzer(Path.GetFullPath(arg["/analyzer:".Length..].Trim('"'), directory))) ||
            !HasOutput(arguments, "/out:", directory, assembly) || !HasOutput(arguments, "/refout:", directory, reference) ||
            !File.Exists(reference) || !File.Exists(assembly) || !File.Exists(symbols) ||
            !File.Exists(testAssembly) || !File.Exists(destination))
            return null;

        var originalReference = await File.ReadAllBytesAsync(reference, cancellation);
        File.Delete(assembly);
        File.Delete(reference);
        File.Delete(symbols);
        Rejection = "Compiler replay failed to produce the expected outputs.";
        if (beforeCompilation is not null)
            await beforeCompilation();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var compilation = await server.ReplayAsync(directory, timeout, cancellation, arguments, standalone);
        log?.Invoke(FormattableString.Invariant(
            $"Switched compiler invocation: {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds:F6} s"));
        if (compilation.ExitCode != 0 || !File.Exists(assembly) || !File.Exists(reference) || !File.Exists(symbols))
            return false;
        Rejection = "Compiler replay changed the production reference assembly.";
        var newReference = await File.ReadAllBytesAsync(reference, cancellation);
        if (!originalReference.AsSpan().SequenceEqual(newReference))
            return false;

        var buildDirectory = Path.Combine(directory, "bin", "Debug", framework);
        File.Copy(assembly, destination, overwrite: true);
        File.Copy(symbols, Path.ChangeExtension(destination, ".pdb"), overwrite: true);
        File.Copy(assembly, Path.Combine(buildDirectory, stem + ".dll"), overwrite: true);
        File.Copy(symbols, Path.Combine(buildDirectory, stem + ".pdb"), overwrite: true);
        Rejection = null;
        return true;
    }

    private static bool HasWildcardImports(string root, string toolsVersion, bool sdkDirectory)
    {
        var version = Path.Combine(root, toolsVersion);
        string[] locations = [Path.Combine(version, "Microsoft.Common.targets"),
            Path.Combine(version, "Imports", "Microsoft.Common.props")];
        var standardSdkImports = Path.Combine(locations[0], "ImportAfter");
        return locations.SelectMany(location => new[] { Path.Combine(location, "ImportBefore"),
                Path.Combine(location, "ImportAfter") })
            .Where(Directory.Exists)
            .SelectMany(directory => Directory.EnumerateFiles(directory))
            .Any(file => !sdkDirectory || Path.GetDirectoryName(file) != standardSdkImports ||
                Path.GetFileName(file) is not ("Microsoft.TestPlatform.ImportAfter.targets" or "Microsoft.NET.Build.Extensions.targets"));
    }

    private static bool HasOutput(string[] arguments, string prefix, string directory, string expected)
    {
        var matches = arguments.Where(argument => argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 && Path.GetFullPath(matches[0][prefix.Length..].Trim('"'), directory) == expected;
    }

    public void Dispose() => capture.Delete(recursive: true);
}
