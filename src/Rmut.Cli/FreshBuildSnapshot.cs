using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Rmut.Cli;

internal sealed class FreshBuildSnapshot(Workspace workspace, Workspace snapshot, byte[] inputHash,
    string intermediateAssembly, string testProductionAssembly) : IDisposable
{
    private static readonly HashSet<string> SupportedProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "TargetFramework", "AssemblyName", "RootNamespace", "Nullable", "ImplicitUsings", "LangVersion",
        "Features", "DefineConstants", "TreatWarningsAsErrors", "DocumentationFile",
        "IsPackable", "IsTestProject", "GeneratePackageOnBuild", "AutoGenerateBindingRedirects",
        "PackageId", "Title", "Description", "Summary", "PackageTags", "PackageIcon", "PackageReadmeFile",
        "PackageReleaseNotes", "PackageLicenseExpression", "PackageProjectUrl", "PublishRepositoryUrl",
        "Authors", "Company", "RepositoryUrl", "RepositoryType", "Version", "RepoRoot", "SolutionDir",
        "NuGetAudit", "RepoRelativeProjectDir", "IsUnitTestProject", "IsTestAssetProject", "IsSampleProject",
        "IsAnalyzersProject", "IsShipping", "ManagePackageVersionsCentrally", "EFCoreVersion"
    };

    public Workspace Workspace => workspace;
    public string IntermediateAssembly => intermediateAssembly;
    public string TestProductionAssembly => testProductionAssembly;

    public bool Reset(string root, CancellationToken cancellation)
    {
        if (!inputHash.AsSpan().SequenceEqual(Fingerprint(root, cancellation)))
            return false;

        using var copy = new Workspace(snapshot.Root, cancellation, includeBuildOutputs: true);
        workspace.RestoreSnapshot(copy);
        File.Delete(intermediateAssembly);
        return true;
    }

    public static byte[] Fingerprint(string root, CancellationToken cancellation)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in Workspace.InputFiles(root).Order(StringComparer.Ordinal))
        {
            cancellation.ThrowIfCancellationRequested();
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(root, file)));
            hash.AppendData([0]);
            using var contents = File.OpenRead(file);
            hash.AppendData(SHA256.HashData(contents));
        }
        return hash.GetHashAndReset();
    }

    public static string? UnsupportedInputs(string root, string project, string testProject)
    {
        var overrides = new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props",
            "Directory.Build.rsp", "MSBuild.rsp", "global.json" };
        var environmentOverrides = new[] { "CustomAfterMicrosoftCommonTargets", "CustomBeforeMicrosoftCommonTargets",
            "CustomBeforeMicrosoftCommonProps", "CustomAfterMicrosoftCommonProps", "CustomBeforeDirectoryBuildProps",
            "CustomAfterDirectoryBuildProps", "CustomBeforeDirectoryBuildTargets", "CustomAfterDirectoryBuildTargets",
            "DirectoryBuildPropsPath", "DirectoryBuildTargetsPath", "DirectoryPackagesPropsPath",
            "MSBuildUserExtensionsPath", "MSBuildProjectExtensionsPath", "CscToolPath", "CscToolExe" };
        if (environmentOverrides.FirstOrDefault(name => Environment.GetEnvironmentVariable(name) is not null) is { } environmentOverride)
            return $"MSBuild environment override {environmentOverride}.";

        for (var parent = Directory.GetParent(root); parent is not null; parent = parent.Parent)
        {
            if (overrides.FirstOrDefault(name => File.Exists(Path.Combine(parent.FullName, name))) is { } inherited)
                return $"Inherited build input {inherited} outside the workspace.";
        }

        foreach (var file in Workspace.InputFiles(root))
        {
            var name = Path.GetFileName(file);
            if (name is "Directory.Build.props" or "Directory.Packages.props")
            {
                if (!IsDeclarative(XDocument.Load(file).Root, projectFile: false))
                    return $"Unsupported declarations in {Path.GetRelativePath(root, file)}.";
            }
            else if (overrides.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                return $"Unsupported build input {Path.GetRelativePath(root, file)}.";
            }
        }

        var production = XDocument.Load(project).Root;
        var tests = XDocument.Load(testProject).Root;
        if (!IsDeclarative(production, projectFile: true) || production!.Descendants("ProjectReference").Any())
            return $"Unsupported production project declarations in {Path.GetRelativePath(root, project)}.";
        if (!IsDeclarative(tests, projectFile: true))
            return $"Unsupported test project declarations in {Path.GetRelativePath(root, testProject)}.";
        var references = tests!.Descendants("ProjectReference").ToArray();
        return references.Length == 1 && !references[0].HasElements && references[0].Attributes().Count() == 1
            && (string?)references[0].Attribute("Include") is { } include
            && Path.GetFullPath(include.Replace('\\', Path.DirectorySeparatorChar), Path.GetDirectoryName(testProject)!) == project
            ? null : "The test project must have one direct reference to the production project.";
    }

    private static bool IsDeclarative(XElement? document, bool projectFile)
    {
        return document?.Name == "Project"
            && (projectFile ? (string?)document.Attribute("Sdk") == "Microsoft.NET.Sdk" : !document.HasAttributes)
            && document.Attributes().All(attribute => attribute.Name == "Sdk")
            && document.Elements().All(group => group.Attributes().All(attribute => attribute.Name == "Condition")
                && group.Name.LocalName switch
            {
                "PropertyGroup" => group.Elements().All(property => SupportedProperties.Contains(property.Name.LocalName)
                    && !property.HasElements),
                "ItemGroup" => group.Elements().All(item => item.Name.LocalName is "PackageReference"
                    or "ProjectReference" or "PackageVersion" or "GlobalPackageReference" or "None" or "Folder"
                    && (projectFile || item.Name != "ProjectReference")
                    && item.Elements().All(metadata => !metadata.HasElements)
                    && (item.Name.LocalName is not ("PackageReference" or "GlobalPackageReference")
                        || (string?)item.Attribute("Include") is "Microsoft.NET.Test.Sdk" or "xunit"
                            or "xunit.runner.visualstudio" or "FluentAssertions" or "coverlet.collector"
                            or "coverlet.msbuild" or "Microsoft.SourceLink.GitHub" or "SonarAnalyzer.CSharp"
                            or "System.ComponentModel.Annotations")),
                _ => false
            });
    }

    public void Dispose()
    {
        snapshot.Dispose();
        workspace.Dispose();
    }
}
