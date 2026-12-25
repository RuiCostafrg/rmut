using System.IO.Compression;
using System.Text.RegularExpressions;

namespace Rmut.Cli;

/// <summary>
/// Decides whether replacing the compiler's output gives the same files as a complete build. Every build step has to be
/// known, because an unknown one could change the assembly afterwards or use it for something else.
/// </summary>
internal static partial class InMemoryBuildGuard
{
    // The steps of an ordinary library and test project. None of them reads the content of the production assembly,
    // except the ones that copy it, and those copies are found by their content.
    private static readonly HashSet<string> KnownTasks = new(StringComparer.Ordinal)
    {
        "AllowEmptyTelemetry", "ApplyImplicitVersions", "AssignCulture", "AssignProjectConfiguration",
        "AssignTargetPath", "CallTarget", "CheckForDuplicateFrameworkReferences", "CheckForDuplicateItems",
        "CheckForDuplicateNuGetItemsTask", "CheckForImplicitPackageReferenceOverrides",
        "CheckForUnsupportedWinMDReferences", "CheckIfPackageReferenceShouldBeFrameworkReference",
        "CombineTargetFrameworkInfoProperties", "CombineXmlElements", "ConvertToAbsolutePath", "Copy",
        "CopyRefAssembly", "CreateAppHost", "CreateCSharpManifestResourceName", "Csc", "Delete", "FindAppConfigFile",
        "FindUnderPath", "GenerateDepsFile", "GenerateGlobalUsings", "GenerateMSBuildEditorConfig",
        "GenerateRuntimeConfigurationFiles", "GetAssemblyVersion", "GetCentralPackageVersionsTask",
        "GetFrameworkPath", "GetPackageDirectory", "GetPackagesToPrune", "GetPackOutputItemsTask",
        "GetProjectReferencesFromAssetsFileTask", "GetProjectTargetFrameworksTask",
        "GetReferenceNearestTargetFrameworkTask", "GetRestoreDotnetCliToolsTask", "GetRestoreFrameworkReferencesTask",
        "GetRestoreNuGetAuditSuppressionsTask", "GetRestorePackageDownloadsTask", "GetRestorePackageReferencesTask",
        "GetRestoreProjectReferencesTask", "GetRestoreProjectStyleTask", "GetRestorePrunePackageReferencesTask",
        "GetRestoreSettingsTask", "Hash", "JoinItems", "MakeDir", "Message",
        "Microsoft.CodeAnalysis.BuildTasks.MapSourceRoots", "MSBuild", "NETSdkInformation", "NuGetMessageTask",
        "PackTask", "ProcessFrameworkReferences", "ReadLinesFromFile", "RemoveDuplicates", "ResolveAppHosts",
        "ResolveAssemblyReference", "ResolveFrameworkReferences", "ResolveKeySource", "ResolvePackageAssets",
        "ResolvePackageFileConflicts", "ResolveTargetingPackAssets", "RestoreTask", "SetRidAgnosticValueForProjects",
        "ShowPreviewMessage", "Touch", "ValidateExecutableReferences", "WarnForInvalidProjectsTask",
        "WriteCodeFragment", "WriteLinesToFile"
    };

    // These parts of the SDK look for the Git repository and the address of its server.
    private static readonly string[] SourceControlTasks = ["Microsoft.Build.Tasks.Git.", "Microsoft.SourceLink."];

    // Two packages of ordinary test projects bring steps of their own. They list files and never open an assembly.
    private static readonly string[] KnownPackageFiles = ["coverlet.collector.targets", "Microsoft.CodeCoverage.targets"];
    private static readonly string[] PackageTasks = ["MSBuild", "WriteLinesToFile"];

    // A property can read any file while MSBuild loads the project, and no step shows that.
    [GeneratedRegex(@"\[\s*(System\.IO\.(File|StreamReader)|MSBuild\s*\]\s*::\s*GetFileHash)", RegexOptions.IgnoreCase)]
    private static partial Regex FileFunction();

    [GeneratedRegex(@"\[\s*System\.IO\.File\s*\]\s*::\s*Exists\b", RegexOptions.IgnoreCase)]
    private static partial Regex ExistenceCheck();

    // A task that is written inside a project file can replace a known one, and the build then shows the known name.
    [GeneratedRegex(@"\bTaskFactory\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex InlineTask();

    // MSBuild reads its options from these files. Another response file can hold more of them.
    private static readonly string[] ResponseFiles = ["Directory.Build.rsp", "MSBuild.rsp"];

    [GeneratedRegex(@"^(?!\s*\#).*([-/](warnaserror|err)\b|@)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex WarningSwitch();

    /// <summary>
    /// MSBuild can turn a warning of the compiler into an error afterwards. Returns a reason when it does so for a
    /// warning that the compiler was not told to treat as an error, because compiling in memory would miss that.
    /// </summary>
    public static string? CheckSettings(BuildRecord record, string root)
    {
        if (record.Settings.Length == 0)
            return "The settings of the project are unknown.";
        HashSet<string> errors = new(StringComparer.OrdinalIgnoreCase), warnings = new(StringComparer.OrdinalIgnoreCase);
        var all = false;
        foreach (var argument in record.Production[0].Arguments)
        {
            if (argument.StartsWith("/warnaserror", StringComparison.OrdinalIgnoreCase))
            {
                var option = argument["/warnaserror".Length..].Split(':', 2);
                if (option.Length == 1)
                    all = option[0] != "-";
                else
                    (option[0] == "-" ? warnings : errors).UnionWith(Codes(option[1]));
            }
        }
        errors.ExceptWith(warnings);

        foreach (var settings in record.Settings)
        {
            string Value(string name) => settings.GetValueOrDefault(name, "").Trim();
            if (Value("CscToolPath").Length != 0 || Value("CscToolExe").Length != 0)
                return "The project selects its own compiler.";
            var everyWarning = new[] { "MSBuildTreatWarningsAsErrors", "TreatWarningsAsErrors" }
                .Any(name => !Value(name).Equals("false", StringComparison.OrdinalIgnoreCase) && Value(name).Length != 0);
            if (everyWarning && (!all || !warnings.IsSubsetOf(Codes(Value("MSBuildWarningsNotAsErrors")))))
                return "MSBuild treats warnings as errors that the compiler does not.";
            if (Codes(Value("MSBuildWarningsAsErrors")).Concat(Codes(Value("WarningsAsErrors")))
                    .FirstOrDefault(code => !errors.Contains(code) && (!all || warnings.Contains(code))) is { } missing)
                return $"MSBuild treats warnings as errors that the compiler does not: {missing}.";
        }

        // This switch is not a setting of the project. MSBuild looks for the files in every directory above it and in its own.
        var directories = new List<DirectoryInfo> { new(record.Sdk) };
        for (var parent = Directory.GetParent(root); parent is not null; parent = parent.Parent)
            directories.Add(parent);
        var nested = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 };
        foreach (var file in directories.SelectMany(directory => directory.EnumerateFiles("*.rsp"))
            .Concat(new DirectoryInfo(root).EnumerateFiles("*.rsp", nested)))
        {
            if (ResponseFiles.Contains(file.Name, StringComparer.OrdinalIgnoreCase) &&
                WarningSwitch().IsMatch(File.ReadAllText(file.FullName)))
                return $"{file.Name} treats warnings as errors, or reads another response file.";
        }
        return null;
    }

    private static string[] Codes(string list) =>
        list.Split([';', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Returns the reason why this build keeps every mutant on the normal build, or null.</summary>
    public static string? CheckSteps(BuildRecord record, string root)
    {
        if (record.Production.Length != 1)
            return $"The build compiled the project {record.Production.Length} times. Several target frameworks are not supported.";
        foreach (var step in record.Steps)
        {
            var file = Path.GetFullPath(step.File);
            var known = Workspace.Contains(record.Sdk, file) ? KnownTasks.Contains(step.Task) ||
                    SourceControlTasks.Any(prefix => step.Task.StartsWith(prefix, StringComparison.Ordinal))
                : !Workspace.Contains(root, file) && KnownPackageFiles.Contains(Path.GetFileName(file)) &&
                  PackageTasks.Contains(step.Task);
            // UsingTask can put another assembly behind a known name. MSBuild gives no path for an assembly of its own.
            known = known && (step.Assembly is null || !Path.IsPathFullyQualified(step.Assembly) ||
                Workspace.Contains(record.Sdk, step.Assembly));
            if (!known && Environment.GetEnvironmentVariable("RMUT_X_ANY_STEP") is null)
                return $"The build runs the step {step.Task} of {Path.GetFileName(file)}.";
        }
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(OriginalBuildGuard.IsBuildFile))
        {
            var text = File.ReadAllText(file);
            if (FileFunction().IsMatch(ExistenceCheck().Replace(text, "")))
                return $"{Path.GetFileName(file)} reads a file while MSBuild loads the project.";
            if (InlineTask().IsMatch(text))
                return $"{Path.GetFileName(file)} contains a build step of its own.";
        }
        return null;
    }

    /// <summary>
    /// Finds every file that holds exactly the given content. A file with the same name but other content means that a
    /// step changed the compiler's output, and gives a reason instead.
    /// </summary>
    public static string? FindCopies(string root, string original, string? reference, out string[] copies)
    {
        var name = Path.GetFileName(original);
        var content = File.ReadAllBytes(original);
        var allowed = reference is null ? null : File.ReadAllBytes(reference);
        var found = new List<string>();
        copies = [];
        foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            var same = file.Length == content.Length && File.ReadAllBytes(file.FullName).AsSpan().SequenceEqual(content);
            if (same)
                found.Add(file.FullName);
            else if (file.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                (allowed is null || !File.ReadAllBytes(file.FullName).AsSpan().SequenceEqual(allowed)))
                return $"{Path.GetRelativePath(root, file.FullName)} is not the file that the compiler wrote.";
        }
        copies = [.. found];
        return null;
    }

    /// <summary>The NuGet packages that the build made from the original files.</summary>
    public static string[] FindPackages(string root, params string[] originals)
    {
        var contents = originals.Select(File.ReadAllBytes).ToArray();
        return [.. Directory.EnumerateFiles(root, "*.*nupkg", SearchOption.AllDirectories).Where(package =>
        {
            using var archive = ZipFile.OpenRead(package);
            return archive.Entries.Any(entry => contents.Any(content => Holds(entry, content)));
        })];
    }

    /// <summary>Puts the mutant's files into a package that holds the original ones.</summary>
    public static void ReplaceInPackage(string package, IReadOnlyCollection<(byte[] Original, byte[] Mutant)> files)
    {
        using var archive = ZipFile.Open(package, ZipArchiveMode.Update);
        foreach (var entry in archive.Entries.ToArray())
        {
            var mutant = files.FirstOrDefault(file => Holds(entry, file.Original)).Mutant;
            if (mutant is null)
                continue;
            using var stream = entry.Open();
            stream.SetLength(0);
            stream.Write(mutant);
        }
    }

    private static bool Holds(ZipArchiveEntry entry, byte[] content)
    {
        if (entry.Length != content.Length)
            return false;
        using var stream = entry.Open();
        var actual = new byte[content.Length];
        stream.ReadExactly(actual);
        return actual.AsSpan().SequenceEqual(content);
    }

    /// <summary>True when a compile other than the project's own also reads this source file.</summary>
    public static bool IsSharedSource(BuildRecord record, string source) => record.Others.Any(compile =>
        compile.Arguments.Any(argument =>
        {
            // Such as /resource:path,name for an embedded copy.
            var option = argument.StartsWith('/') && argument.IndexOf(':') is > 0 and var colon ? argument[(colon + 1)..] : argument;
            return new[] { argument, option, option.Split(',')[0] }.Any(path =>
                Path.GetFullPath(path.Trim('"'), Path.GetDirectoryName(compile.Project)!)
                    .Equals(source, StringComparison.OrdinalIgnoreCase));
        }));
}
