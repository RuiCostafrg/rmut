using System.ComponentModel;
using System.Reflection;
using System.Text.Json;

namespace Rmut.Cli;

/// <summary>What a partial run tested.</summary>
internal sealed record PartialRun(IReadOnlyList<string> ChangedFiles, int UntestedMutants);

/// <summary>
/// The inputs of the last complete run, so that the next one can test only the source files that changed since then.
/// </summary>
internal sealed class RunRecord(string directory, string manifest, string configuration, string? report, Action<string>? log)
{
    /// <param name="Report">The JSON report that the run wrote after it read its inputs, relative to the workspace.</param>
    private sealed record Entry(string Environment, Dictionary<string, string> Files, string? Report);
    private static readonly JsonSerializerOptions Protocol = JsonSerializerOptions.Web;

    private readonly string path = Path.Combine(directory, "run.json");
    private Entry? current;

    public static RunRecord Open(string directory, string manifest, string root, string configuration, string? report, Action<string>? log)
    {
        directory = Path.GetFullPath(directory);
        if (Workspace.Contains(root, directory) || Workspace.Contains(directory, root))
            throw new IOException("The run record must be separate from the input workspace.");
        Directory.CreateDirectory(directory);
        var version = typeof(RunRecord).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return new RunRecord(directory, Path.GetFullPath(manifest), $"{version}:{configuration}",
            report is null ? null : RelativePath(root, Path.GetFullPath(report)), log);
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
            current = new Entry(environment, FingerprintFiles(inputs.Root, cancellation), report);

            if (Read() is not { } previous)
                return TestAll("there is no usable record of an earlier run");
            if (previous.Environment != environment)
                return TestAll("the options, the environment, the SDK, a package or an external input changed");

            var changed = previous.Files.Keys.Union(current.Files.Keys)
                .Where(file => file != previous.Report && previous.Files.GetValueOrDefault(file) != current.Files.GetValueOrDefault(file))
                .Order(StringComparer.Ordinal).ToArray();
            // Always case-sensitive, because the caller looks up these names. A project can name a file with other casing.
            var compiled = sources.ToHashSet(StringComparer.Ordinal);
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
    public void Save()
    {
        if (current is null)
            return;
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
            .ToDictionary(entry => RelativePath(root, entry),
                entry => Directory.Exists(entry) ? "directory" : ProjectBuildArtifacts.FingerprintTree(entry, cancellation),
                StringComparer.Ordinal);

    private static string RelativePath(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');

    private static bool Unavailable(Exception exception) => exception is IOException or UnauthorizedAccessException or
        JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or Win32Exception;
}
