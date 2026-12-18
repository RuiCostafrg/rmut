using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace Rmut.Cli;

internal sealed class FreshBuildSnapshot(Workspace workspace, Workspace snapshot, byte[] inputHash,
    string intermediateAssembly, string testProductionAssembly,
    IReadOnlyList<FreshBuildSnapshot.DependencyInput> dependencies,
    IReadOnlyList<FreshBuildSnapshot.PackageFile> packageFiles) : IDisposable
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

    public CompilerReplay.FreshCompilation? Compilation { get; init; }

    public bool ProbeValidated { get; init; }
    public Workspace Workspace => workspace;
    public string IntermediateAssembly => intermediateAssembly;
    public string TestProductionAssembly => testProductionAssembly;

    internal sealed record DependencyInput(string Path, byte[] Hash);

    private static byte[] HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }

    public static DependencyInput[] CaptureDependencies(string project, string testProject)
    {
        return new[] { project, testProject }.SelectMany(path =>
        {
            var directory = Path.Combine(Path.GetDirectoryName(path)!, "obj");
            var name = Path.GetFileName(path);
            return new[] { Path.Combine(directory, "project.assets.json"),
                Path.Combine(directory, name + ".nuget.g.props"), Path.Combine(directory, name + ".nuget.g.targets") };
        }).Select(path => new DependencyInput(path, HashFile(path))).ToArray();
    }

    internal sealed record PackageFile(string Path, long Size, DateTime WriteTime)
    {
        public bool Matches()
        {
            var file = new FileInfo(Path);
            return file.Exists && file.Length == Size && file.LastWriteTimeUtc == WriteTime;
        }
    }

    public static PackageFile[] CapturePackageFiles(IEnumerable<DependencyInput> dependencies)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in dependencies.Where(input => Path.GetFileName(input.Path) == "project.assets.json"))
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(input.Path));
            var roots = document.RootElement.GetProperty("packageFolders").EnumerateObject()
                .Select(folder => folder.Name).ToArray();
            foreach (var library in document.RootElement.GetProperty("libraries").EnumerateObject())
            {
                if (library.Value.GetProperty("type").GetString() != "package")
                    continue;
                var relative = library.Value.GetProperty("path").GetString()!;
                var directory = roots.Select(root => Path.GetFullPath(relative, root))
                    .FirstOrDefault(candidate => Directory.Exists(candidate))
                    ?? throw new IOException("A resolved package directory is missing.");
                foreach (var file in library.Value.GetProperty("files").EnumerateArray())
                {
                    var path = Path.GetFullPath(file.GetString()!, directory);
                    if (!Workspace.Contains(directory, path))
                        throw new IOException("A resolved package input leaves its package directory.");
                    paths.Add(path);
                }
            }
        }

        return paths.Select(path =>
        {
            var file = new FileInfo(path);
            return new PackageFile(path, file.Length, file.LastWriteTimeUtc);
        }).ToArray();
    }

    public bool PackageFilesMatch() => packageFiles.All(file => file.Matches());

    public bool DependenciesMatch() => dependencies.All(input => File.Exists(input.Path)
        && input.Hash.AsSpan().SequenceEqual(HashFile(input.Path)));

    private CompileReset? compileReset;
    private bool previousWasCompiler;
    internal enum MemoryPlan { Classification, Probe }
    private MemoryPlan? previousMemoryPlan;
    private bool resetUnsupported;

    public bool UsedVerifiedReset { get; private set; }

    public bool UsedMemoryPlan { get; private set; }

    public void MarkCompilerComplete(MemoryPlan? memoryPlan = null)
    {
        previousWasCompiler = true;
        previousMemoryPlan = memoryPlan;
    }

    // Only the same immutable Roslyn plan may bypass restoring files. Any
    // request that could write to the workspace still verifies the whole tree.
    public bool Reset(string root, CancellationToken cancellation, bool compileOnly = false, MemoryPlan? memoryPlan = null)
    {
        UsedVerifiedReset = false;
        UsedMemoryPlan = false;
        var retain = compileOnly && memoryPlan.HasValue && memoryPlan == previousMemoryPlan;
        previousMemoryPlan = null;
        if (!inputHash.AsSpan().SequenceEqual(Fingerprint(root, cancellation)))
            return false;

        var eligible = previousWasCompiler && compileOnly && OperatingSystem.IsLinux() && !resetUnsupported;
        previousWasCompiler = false;
        if (eligible && retain)
        {
            UsedMemoryPlan = true;
            return true;
        }
        if (eligible)
        {
            try
            {
                compileReset ??= new CompileReset(snapshot.Root, cancellation);
                if (compileReset.TryRestore(workspace.Root, cancellation))
                {
                    UsedVerifiedReset = true;
                    File.Delete(intermediateAssembly);
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EntryPointNotFoundException or DllNotFoundException)
            {
                resetUnsupported = true;
            }
        }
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
