using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Rmut.Cli;

/// <summary>
/// Decides whether the original build may turn analyzers off from the command line. A command-line property
/// overrides every project, so a project, imported file or user that sets the property itself keeps the normal build.
/// Anything the guard cannot follow is also a reason for the normal build.
/// </summary>
internal static partial class OriginalBuildGuard
{
    // RunAnalyzersDuringBuild contains the same text.
    private const string Property = "RunAnalyzers";

    // Each of these can make MSBuild import a file that no project names.
    private static readonly string[] ImportOverrides = ["CustomAfterMicrosoftCommonTargets",
        "CustomBeforeMicrosoftCommonTargets", "CustomBeforeMicrosoftCommonProps", "CustomAfterMicrosoftCommonProps",
        "CustomAfterMicrosoftCommonCrossTargetingTargets", "CustomBeforeMicrosoftCommonCrossTargetingTargets",
        "CustomBeforeDirectoryBuildProps", "CustomAfterDirectoryBuildProps", "CustomBeforeDirectoryBuildTargets",
        "CustomAfterDirectoryBuildTargets", "CustomBeforeNoCommonTargets", "CustomAfterNoCommonTargets",
        "DirectoryBuildPropsPath", "DirectoryBuildTargetsPath", "DirectoryPackagesPropsPath",
        "MSBuildUserExtensionsPath", "MSBuildExtensionsPath", "MSBuildSDKsPath"];

    private static readonly string[] Extensions = [".props", ".targets", ".tasks", ".user", ".rsp", ".projitems"];

    [GeneratedRegex(@"\$\((?<name>[^)]*)\)")]
    private static partial Regex PropertyReference();

    private const string Markers = "*.BuildWithSkipAnalyzers";

    /// <summary>
    /// The SDK leaves these files so that the next build with analyzers compiles every project again. Without them,
    /// that build compiles, with analyzers, only what changed. CheckInputs refuses a workspace that already has one,
    /// so every marker found here comes from the build without analyzers.
    /// </summary>
    public static void DeleteMarkers(string root)
    {
        foreach (var marker in Directory.GetFiles(root, Markers, SearchOption.AllDirectories))
            File.Delete(marker);
    }

    /// <summary>Checks everything known before restore. Returns the reason for a normal build, or null.</summary>
    public static string? CheckInputs(string root) => Guarded(() =>
    {
        if (Directory.EnumerateFiles(root, Markers, SearchOption.AllDirectories).FirstOrDefault() is { } marker)
            return $"The project already has {Path.GetRelativePath(root, marker)}.";

        foreach (System.Collections.DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            var name = (string)variable.Key;
            if (name.StartsWith(Property, StringComparison.OrdinalIgnoreCase) ||
                ImportOverrides.Contains(name, StringComparer.OrdinalIgnoreCase))
                return $"The environment sets {name}.";
        }

        var userExtensions = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "MSBuild");
        if (Path.IsPathFullyQualified(userExtensions) && Directory.Exists(userExtensions) &&
            CheckTree(userExtensions) is { } user)
            return user;

        // MSBuild looks for these files in every directory above a project.
        for (var parent = Directory.GetParent(root); parent is not null; parent = parent.Parent)
        {
            foreach (var file in parent.EnumerateFiles("Directory.*").Where(file => IsBuildFile(file.FullName)))
            {
                if (CheckFile(file.FullName, root) is { } above)
                    return above;
            }
        }
        return CheckTree(root);
    });

    /// <summary>Checks the packages that restore selected. Returns the reason for a normal build, or null.</summary>
    public static string? CheckPackages(string root, string testProject) => Guarded(() =>
    {
        var restored = new HashSet<string>(StringComparer.Ordinal);
        var expected = new HashSet<string>(StringComparer.Ordinal) { Path.GetFullPath(testProject) };
        var packages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(root, "project.assets.json", SearchOption.AllDirectories))
        {
            using var assets = JsonDocument.Parse(File.ReadAllBytes(path));
            var project = Path.GetFullPath(assets.RootElement.GetProperty("project").GetProperty("restore")
                .GetProperty("projectPath").GetString()!);
            restored.Add(project);
            var folders = assets.RootElement.GetProperty("packageFolders").EnumerateObject()
                .Select(folder => folder.Name).ToArray();
            foreach (var library in assets.RootElement.GetProperty("libraries").EnumerateObject())
            {
                var type = library.Value.GetProperty("type").GetString();
                var relative = library.Value.GetProperty("path").GetString()!;
                if (type == "project")
                {
                    expected.Add(Path.GetFullPath(relative.Replace('\\', '/'), Path.GetDirectoryName(project)!));
                    continue;
                }
                if (type != "package" || !packages.Add(relative))
                    continue;
                var build = library.Value.GetProperty("files").EnumerateArray().Select(file => file.GetString()!)
                    .Where(IsBuildFile).ToArray();
                if (build.Length == 0)
                    continue;
                var folder = folders.Select(folder => Path.Combine(folder, relative)).FirstOrDefault(Directory.Exists);
                if (folder is null)
                    return $"The package {library.Name} was not found.";
                foreach (var file in build)
                {
                    if (Mentions(File.ReadAllText(Path.Combine(folder, file)), Property))
                        return $"The package {library.Name} mentions {Property}.";
                }
            }
        }
        return expected.FirstOrDefault(project => !restored.Contains(project)) is { } missing
            ? $"The packages of {Path.GetFileName(missing)} are unknown." : null;
    });

    private static string? Guarded(Func<string?> check)
    {
        try
        {
            return check();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or JsonException or
            KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            return $"The build files could not be checked: {ex.Message}";
        }
    }

    internal static bool IsBuildFile(string path)
    {
        var extension = Path.GetExtension(path);
        return Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase) ||
            extension.EndsWith("proj", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Mentions(string text, string name) => text.Contains(name, StringComparison.OrdinalIgnoreCase);

    private static string? CheckTree(string root)
    {
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (Path.GetFileName(path).Equals("global.json", StringComparison.OrdinalIgnoreCase) &&
                Mentions(File.ReadAllText(path), "msbuild-sdks"))
                return "global.json selects another project SDK.";
            if (IsBuildFile(path) && CheckFile(path, root) is { } reason)
                return reason;
        }
        return null;
    }

    private static string? CheckFile(string path, string root)
    {
        var name = Path.GetRelativePath(root, path);
        var text = File.ReadAllText(path);
        if (Mentions(text, Property))
            return $"{name} mentions {Property}.";
        if (Path.GetExtension(path).Equals(".rsp", StringComparison.OrdinalIgnoreCase))
            return text.Trim().Length == 0 ? null : $"{name} adds build options.";
        // Reading $(MSBuildExtensionsPath) is common and harmless. Setting it needs an element of that name.
        var document = XDocument.Parse(text);
        foreach (var element in document.Descendants())
        {
            var kind = element.Name.LocalName;
            if (ImportOverrides.Contains(kind, StringComparer.OrdinalIgnoreCase))
                return $"{name} sets {kind}.";
            var sdks = kind == "Sdk" ? (string?)element.Attribute("Name")
                : element == document.Root || kind == "Import" ? (string?)element.Attribute("Sdk") : null;
            if (sdks is not null && sdks.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault(sdk => !IsBuiltInSdk(sdk)) is { } other)
                return $"{name} uses the project SDK {other}.";
            if (kind == "Import" && element.Attribute("Sdk") is null &&
                !CanFollow((string?)element.Attribute("Project") ?? "", path, root))
                return $"{name} imports {(string?)element.Attribute("Project")}.";
        }
        return null;
    }

    private static bool IsBuiltInSdk(string sdk) => !sdk.Contains('/') &&
        (sdk == "Microsoft.NET.Sdk" || sdk.StartsWith("Microsoft.NET.Sdk.", StringComparison.Ordinal));

    /// <summary>True when the imported file is part of the SDK or among the files that the guard reads anyway.</summary>
    private static bool CanFollow(string import, string importer, string root)
    {
        import = import.Trim().Replace('\\', '/');
        if (import.Contains(';') || import.Contains('%') || import.Contains('@'))
            return false;
        // MSBuild finds these in a directory above the project. CheckInputs reads those directories.
        if (Regex.IsMatch(import, @"^\$\(\[MSBuild\]::GetPathOfFileAbove\(\s*'?Directory\.(Build\.props|Build\.targets|Packages\.props)'?\s*(,[^;]*)?\)\)$"))
            return true;
        if (!IsBuildFile(import))
            return false;

        var properties = PropertyReference().Matches(import);
        if (properties.Count != 0 && properties[0].Index == 0 && properties[0].Groups["name"].Value
                is "MSBuildToolsPath" or "MSBuildBinPath" or "MSBuildExtensionsPath")
            return properties.Count == 1 && !import.Contains("..", StringComparison.Ordinal);
        if (properties.Any(match => match.Groups["name"].Value is not ("MSBuildThisFileDirectory" or
                "MSBuildThisFileName" or "MSBuildProjectName")))
            return false;
        var directory = Path.GetDirectoryName(importer)!;
        var path = import.Replace("$(MSBuildThisFileDirectory)", directory + "/", StringComparison.Ordinal)
            .Replace("$(MSBuildThisFileName)", "name", StringComparison.Ordinal)
            .Replace("$(MSBuildProjectName)", "name", StringComparison.Ordinal);
        return Workspace.Contains(root, Path.GetFullPath(path, directory));
    }
}
