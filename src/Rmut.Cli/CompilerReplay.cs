using System.Diagnostics.CodeAnalysis;
using System.Xml;
using System.Xml.Linq;

namespace Rmut.Cli;

internal sealed class CompilerReplay : IDisposable
{
    private readonly DirectoryInfo capture = Directory.CreateTempSubdirectory("rmut-compiler-plan-");
    private readonly string project;
    private readonly string framework;
    private readonly string testAssembly;

    private CompilerReplay(string project, string framework, string testAssembly)
    {
        this.project = project;
        this.framework = framework;
        this.testAssembly = testAssembly;
        var target = new XElement("Project",
            new XElement("Target", new XAttribute("Name", "RmutCaptureCompilerPlan"),
                new XAttribute("AfterTargets", "CoreCompile"),
                new XAttribute("Condition", "'$(MSBuildProjectFullPath)' == '$(RmutCaptureProject)'"),
                new XElement("WriteLinesToFile", new XAttribute("File", "$(RmutCapturePath)"),
                    new XAttribute("Lines", "@(CscCommandLineArgs)"), new XAttribute("Overwrite", "true")),
                new XElement("WriteLinesToFile", new XAttribute("File", "$(RmutCaptureImports)"),
                    new XAttribute("Lines", "$(MSBuildToolsVersion);$(MSBuildExtensionsPath);$(MSBuildUserExtensionsPath)"),
                    new XAttribute("Overwrite", "true"))));
        try
        {
            target.Save(Path.Combine(capture.FullName, "capture.targets"));
        }
        catch
        {
            capture.Delete(recursive: true);
            throw;
        }
    }

    private string PlanPath => Path.Combine(capture.FullName, "arguments.txt");

    private string ImportsPath => Path.Combine(capture.FullName, "imports.txt");

    public string[] CaptureArguments => ["-p:ProvideCommandLineArgs=true",
        $"-p:CustomAfterMicrosoftCommonTargets={Path.Combine(capture.FullName, "capture.targets")}",
        $"-p:RmutCaptureProject={project}", $"-p:RmutCapturePath={PlanPath}", $"-p:RmutCaptureImports={ImportsPath}"];

    public static CompilerReplay? TryCreate(string project, string testProject, string testAssembly, CompilerServer server, out string? rejection)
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
            return new CompilerReplay(project, framework, testAssembly);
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

    private static bool HasBuildOverrides(string project)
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

    public async Task<bool?> TryBuildAsync(CompilerServer server, TimeSpan timeout, CancellationToken cancellation)
    {
        Rejection = "The SDK did not write a compiler plan.";
        if (!File.Exists(PlanPath) || !File.Exists(ImportsPath))
            return null;
        Rejection = "The SDK import paths are unsupported or contain custom imports.";
        var imports = await File.ReadAllLinesAsync(ImportsPath, cancellation);
        if (imports.Length != 3 || Path.GetFileName(imports[0]) != imports[0] ||
            imports.Skip(1).Select(path => path.Replace('\\', Path.DirectorySeparatorChar))
                .Any(path => !Path.IsPathFullyQualified(path) || HasWildcardImports(path, imports[0], server.IsSdkDirectory(path))))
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
        var compilation = await server.ReplayAsync(directory, timeout, cancellation, arguments);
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
