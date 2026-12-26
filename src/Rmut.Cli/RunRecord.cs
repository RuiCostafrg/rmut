using System.ComponentModel;
using System.Reflection;
using System.Text.Json;

namespace Rmut.Cli;

/// <summary>What a partial run tested.</summary>
internal sealed record PartialRun(IReadOnlyList<string> ChangedFiles, int UntestedMutants);

/// <summary>
/// The inputs of the last complete run, so that the next one can test only the source files that changed since then.
/// </summary>
internal sealed class RunRecord(string directory, string manifest, string configuration, Action<string>? log)
{
    private sealed record Entry(string Environment, Dictionary<string, string> Files, string? Build = null, string[]? Sources = null,
        Dictionary<string, string>? Failures = null, string? Declarations = null);
    public string BuildRoot { get; } = Path.Combine(Path.GetTempPath(), "rmut-build-" +
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(directory))));
    public string KeptBuild => Path.Combine(directory, "build");
    private string StagedBuild => Path.Combine(directory, "build-new");
    public Dictionary<string, string> Failures { get; private set; } = [];
    private string? stagedFingerprint;
    public string? Declarations { get; private set; }

    /// <summary>The files that differ, before the comparison has confirmed that a partial run is possible.</summary>
    public IReadOnlyList<string>? Guess(Workspace inputs, CancellationToken cancellation)
    {
        if (Read() is not { Build: not null, Sources: { } sources } previous || !Directory.Exists(KeptBuild))
            return null;
        var now = FingerprintFiles(inputs.Root, cancellation);
        string[] changed = [.. previous.Files.Keys.Union(now.Keys).Where(file => previous.Files.GetValueOrDefault(file) != now.GetValueOrDefault(file)).Order(StringComparer.Ordinal)];
        return changed.Length > 0 && changed.All(file => now.ContainsKey(file) && sources.Contains(file)) ? changed : null;
    }

    // TRIAL: the comparison runs before the build, on the build and the source list of the last run.
    public async Task<IReadOnlyList<string>?> FindBeforeBuildAsync(Workspace inputs, string testProject, TimeSpan timeout, CancellationToken cancellation)
    {
        if (Read() is not { Build: { } build, Sources: { } sources } previous || !Directory.Exists(KeptBuild))
            return null;
        var changed = await FindChangedSourcesAsync(inputs, KeptBuild, testProject, sources, _ => true, timeout, cancellation);
        if (changed is not { Count: > 0 } || ProjectBuildArtifacts.FingerprintTree(KeptBuild, cancellation) != build)
            return null;
        Failures = previous.Failures ?? [];
        Declarations = previous.Declarations;
        return changed;
    }

    public void StageBuild(string snapshot, CancellationToken cancellation)
    {
        if (Directory.Exists(StagedBuild))
            Directory.Delete(StagedBuild, true);
        _ = new Workspace(snapshot, cancellation, includeBuildOutputs: true, destination: StagedBuild);
        stagedFingerprint = ProjectBuildArtifacts.FingerprintTree(StagedBuild, cancellation);
    }
    private static readonly JsonSerializerOptions Protocol = JsonSerializerOptions.Web;

    private readonly string path = Path.Combine(directory, "run.json");
    private Entry? current;

    public static RunRecord Open(string directory, string manifest, string root, string configuration, Action<string>? log)
    {
        directory = Path.GetFullPath(directory);
        if (Workspace.Contains(root, directory) || Workspace.Contains(directory, root))
            throw new IOException("The run record must be separate from the input workspace.");
        Directory.CreateDirectory(directory);
        var version = typeof(RunRecord).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return new RunRecord(directory, Path.GetFullPath(manifest), $"{version}:{configuration}", log);
    }

    /// <summary>
    /// Returns the source files that changed since the last complete run, or null when every file has to be tested.
    /// </summary>
    /// <param name="onlyProduction">Whether the production project is the only one that compiles this source file.</param>
    public async Task<IReadOnlyList<string>?> FindChangedSourcesAsync(Workspace inputs, string artifactsRoot, string testProject,
        IEnumerable<string> sources, Func<string, bool> onlyProduction, TimeSpan timeout, CancellationToken cancellation)
    {
        try
        {
            if (inputs.SkippedLinks)
                return TestAll("the workspace contains links");
            string? refusal = null;
            var environment = await ProjectBuildArtifacts.FingerprintInputsAsync("rmut-run-record-v1", configuration, manifest, "",
                artifactsRoot, testProject, timeout, cancellation, reason => refusal = reason);
            if (environment is null)
                return TestAll(refusal!);
            current = new Entry(environment, FingerprintFiles(inputs.Root, cancellation));

            if (Read() is not { } previous)
                return TestAll("there is no usable record of an earlier run");
            if (previous.Environment != environment)
                return TestAll("the options, the environment, the SDK, a package or an external input changed");

            var changed = previous.Files.Keys.Union(current.Files.Keys)
                .Where(file => previous.Files.GetValueOrDefault(file) != current.Files.GetValueOrDefault(file))
                .Order(StringComparer.Ordinal).ToArray();
            var compiled = sources.ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            // A deleted source file can change the meaning of the others.
            return changed.FirstOrDefault(file => !current.Files.ContainsKey(file) || !compiled.Contains(file) || !onlyProduction(file)) is { } other
                ? TestAll($"{other} changed, and it is not a source file of only the mutated project")
                : changed;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return TestAll(ex.Message);
        }

        IReadOnlyList<string>? TestAll(string reason)
        {
            log?.Invoke($"Testing every file: {reason.TrimEnd('.')}.");
            return null;
        }
    }

    /// <summary>Keeps the inputs of this run. Does nothing when they could not be determined.</summary>
    public void Save(string[] sources, Dictionary<string, string> failures, string? declarations)
    {
        if (current is null)
            return;
        current = current with { Build = stagedFingerprint, Sources = sources, Failures = failures, Declarations = declarations };
        if (Directory.Exists(KeptBuild))
            Directory.Delete(KeptBuild, true);
        Directory.Move(StagedBuild, KeptBuild);
        var temporary = Path.Combine(directory, $"run-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(current, Protocol));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            log?.Invoke($"The run record was not saved: {ex.Message}");
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private Entry? Read()
    {
        try
        {
            return JsonSerializer.Deserialize<Entry>(File.ReadAllText(path), Protocol) is { Environment: not null, Files: not null } entry
                ? entry : null;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return null;
        }
    }

    private static Dictionary<string, string> FingerprintFiles(string root, CancellationToken cancellation) =>
        Directory.EnumerateFileSystemEntries(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
            .ToDictionary(entry => Path.GetRelativePath(root, entry).Replace(Path.DirectorySeparatorChar, '/'),
                entry => Directory.Exists(entry) ? "directory" : ProjectBuildArtifacts.FingerprintTree(entry, cancellation),
                StringComparer.Ordinal);

    private static bool Unavailable(Exception exception) => exception is IOException or UnauthorizedAccessException or
        JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or Win32Exception;
}
