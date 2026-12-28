using System.Collections;
using System.ComponentModel;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rmut.Cli;

/// <summary>What a partial run tested.</summary>
internal sealed record PartialRun(IReadOnlyList<string> ChangedFiles, int UntestedMutants);

/// <summary>The original build of the last run.</summary>
/// <param name="Root">The directory with the sources and everything that the build wrote.</param>
/// <param name="Sources">The source files that only the mutated project compiles, relative to the root.</param>
internal sealed record LastBuild(string Root, string[] Sources, BuildRecord Record);

/// <summary>The mutants that the compiler rejected in a run.</summary>
/// <param name="Declarations">The hash of what the project declared then.</param>
/// <param name="Details">The errors, for the ID of each mutant.</param>
internal sealed record LastFailures(string Declarations, Dictionary<string, string> Details);

/// <summary>
/// The inputs of the last complete run, so that the next one can test only the source files that changed since then.
/// It can also keep the build of that run.
/// </summary>
internal sealed class RunRecord : IDisposable
{
    /// <param name="Report">The JSON report that the run wrote after it read its inputs, relative to the workspace.</param>
    private sealed record Entry(string Environment, Dictionary<string, string> Files, string? Report, KeptBuild? Build = null,
        LastFailures? Failures = null, int? TestThreads = null, KnownVariables? Variables = null);

    /// <summary>The environment variables of a run, to say later what changed. The record must not reveal their values.</summary>
    /// <param name="Values">One hash of all values together. A hash of each value would make a short secret easy to guess.</param>
    private sealed record KnownVariables(string[] Names, string Values);

    /// <param name="Content">The hash of every file of the build.</param>
    private sealed record KeptBuild(string Content, string[] Sources, BuildRecord Record);
    private static readonly JsonSerializerOptions Protocol = JsonSerializerOptions.Web;

    private readonly string directory;
    private readonly string manifest;
    private readonly string configuration;
    private readonly string? report;
    private readonly Action<string>? log;
    private readonly string path;
    private FileStream? lease;
    private Entry? current;
    private int? testThreads;

    /// <summary>The build failures of the run that the inputs were compared with.</summary>
    public LastFailures? Failures { get; private set; }

    private string BuildPath => Path.Combine(directory, "rmut-last-build");
    private string StagingPath => BuildPath + "-new";

    /// <summary>
    /// Rmut deletes the two directories above only if this file exists. It is written before them and stays, so that they
    /// belong to Rmut even if a run stops at any point.
    /// </summary>
    private string OwnerPath => BuildPath + ".owner";

    /// <summary>
    /// Where the original projects are built, or null when builds are not kept. The path is always the same, because a
    /// build contains it.
    /// </summary>
    public string? BuildRoot { get; private set; }

    private RunRecord(string directory, string manifest, string configuration, string? report, Action<string>? log)
    {
        this.directory = directory;
        this.manifest = manifest;
        this.configuration = configuration;
        this.report = report;
        this.log = log;
        path = Path.Combine(directory, "run.json");
    }

    public static RunRecord Open(string directory, string manifest, string root, string configuration, string? report, Action<string>? log,
        bool keepBuild = false)
    {
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (Workspace.Contains(root, directory) || Workspace.Contains(directory, root))
            throw new IOException("The run record must be separate from the input workspace.");
        Directory.CreateDirectory(directory);
        var version = typeof(RunRecord).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var record = new RunRecord(directory, Path.GetFullPath(manifest), $"{version}:{configuration}",
            report is null ? null : RelativePath(root, Path.GetFullPath(report)), log);
        if (keepBuild)
            record.ReserveBuildRoot();
        return record;
    }

    private void ReserveBuildRoot()
    {
        var root = ProjectBuildArtifacts.BuildRootOf(directory);
        try
        {
            lease = File.Open(Path.Combine(directory, ProjectBuildArtifacts.LockName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            // Only a run that was stopped by force leaves this directory, because the lock is ours now.
            if (new DirectoryInfo(root) is { Exists: true, LinkTarget: null })
                Directory.Delete(root, recursive: true);
            if (Path.Exists(root))
                throw new IOException($"{root} is in the way.");
            BuildRoot = root;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            Dispose();
            log?.Invoke($"The last build is not used and this one is not kept: {ex.Message}");
        }
    }

    /// <summary>
    /// Says whether the last run gave its test processes another thread pool. Call it when the baseline has shown which one
    /// this run really uses.
    /// </summary>
    /// <param name="minimum">The minimum of the pool, or null for the default.</param>
    public bool UsesOtherTestThreads(int? minimum)
    {
        testThreads = minimum;
        return Read() is { } previous && previous.TestThreads != minimum;
    }

    /// <summary>
    /// Returns the source files that changed since the last complete run, or null when every file has to be tested.
    /// </summary>
    /// <param name="onlyProduction">Whether the production project is the only one that compiles this source file.</param>
    public async Task<IReadOnlyList<string>?> FindChangedSourcesAsync(Workspace inputs, string artifactsRoot, string testProject,
        IEnumerable<string> sources, Func<string, bool> onlyProduction, TimeSpan timeout, CancellationToken cancellation)
    {
        var previous = Read();
        var (changed, refusal) = await CompareAsync(previous, inputs, artifactsRoot, testProject, sources, onlyProduction, timeout, cancellation);
        if (changed is not null && previous?.TestThreads != testThreads)
            (changed, refusal) = (null, "the tests of the last run had another thread pool");
        if (changed is null)
            log?.Invoke($"Testing every file: {refusal}.");
        return changed;
    }

    /// <summary>
    /// Returns the build of the last run and the source files that changed since then, or null when the projects have
    /// to be built from the start.
    /// </summary>
    /// <param name="testProject">The project in the inputs, because nothing is in the build directory yet.</param>
    public async Task<(LastBuild Build, IReadOnlyList<string> Changed)?> FindLastBuildAsync(Workspace inputs, string testProject,
        TimeSpan timeout, CancellationToken cancellation)
    {
        if (BuildRoot is null)
            return null;
        var previous = Read();
        if (previous?.Build is not { Content: not null, Sources: { } sources, Record: { } record } kept)
            return Refuse("there is no usable build of an earlier run");
        try
        {
            if (!Directory.Exists(BuildPath) || ProjectBuildArtifacts.FingerprintTree(BuildPath, cancellation) != kept.Content)
                return Refuse("the kept build is missing or changed");
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return Refuse(ex.Message.TrimEnd('.'));
        }
        var (changed, refusal) = await CompareAsync(previous, inputs, BuildPath, testProject, sources, _ => true, timeout, cancellation);
        return changed is null ? Refuse(refusal!) : (new LastBuild(BuildPath, sources, record), changed);

        (LastBuild, IReadOnlyList<string>)? Refuse(string reason)
        {
            log?.Invoke($"Not reusing the last build: {reason}.");
            return null;
        }
    }

    private async Task<(IReadOnlyList<string>? Changed, string? Refusal)> CompareAsync(Entry? previous, Workspace inputs, string artifactsRoot,
        string testProject, IEnumerable<string> sources, Func<string, bool> onlyProduction, TimeSpan timeout, CancellationToken cancellation)
    {
        try
        {
            if (inputs.SkippedLinks)
                return (null, "the workspace contains links");
            string? refusal = null;
            var environment = await ProjectBuildArtifacts.FingerprintInputsAsync("rmut-run-record-v1", configuration, manifest, "",
                artifactsRoot, testProject, timeout, cancellation, reason => refusal = reason);
            if (environment is null)
                return (null, refusal);
            var files = FingerprintFiles(inputs.Root, cancellation);
            current = new Entry(environment, files, report, Variables: ReadVariables());

            Failures = previous?.Failures;

            if (previous is null)
                return (null, "there is no usable record of an earlier run");
            if (previous.Environment != environment)
                return (null, DescribeChange(previous.Variables, current.Variables!));

            var changed = previous.Files.Keys.Union(files.Keys)
                .Where(file => file != previous.Report && previous.Files.GetValueOrDefault(file) != files.GetValueOrDefault(file))
                .Order(StringComparer.Ordinal).ToArray();
            // Always case-sensitive, because the caller looks up these names. A project can name a file with other casing.
            var compiled = sources.ToHashSet(StringComparer.Ordinal);
            // A deleted source file can change the meaning of the others.
            return changed.FirstOrDefault(file => !files.ContainsKey(file) || !compiled.Contains(file) || !onlyProduction(file)) is { } other
                ? (null, $"{other} changed, and it is not a source file of only the mutated project")
                : (changed, null);
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return (null, ex.Message.TrimEnd('.'));
        }
    }

    private static KnownVariables ReadVariables()
    {
        var variables = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .OrderBy(item => (string)item.Key, StringComparer.Ordinal).ToArray();
        // Each value is hashed first, so that it is clear where it ends.
        var values = variables.SelectMany(item => SHA256.HashData(Encoding.UTF8.GetBytes((string)item.Value!))).ToArray();
        return new([.. variables.Select(item => (string)item.Key)], Convert.ToHexString(SHA256.HashData(values)));
    }

    private static string DescribeChange(KnownVariables? previous, KnownVariables current)
    {
        if (previous is not { Names: not null, Values: not null })
            return "the options, the environment, the SDK, a package or an external input changed";
        string[] changes = [.. Describe("new", current.Names.Except(previous.Names)), .. Describe("missing", previous.Names.Except(current.Names))];
        if (changes.Length > 0)
            return $"the environment variables changed ({string.Join("; ", changes)})";
        return previous.Values == current.Values
            ? "the options, the SDK, a package or an external input changed"
            : "the value of at least one environment variable changed";

        static string[] Describe(string what, IEnumerable<string> names) =>
            names.ToArray() is { Length: > 0 } some ? [$"{what}: {string.Join(", ", some)}"] : [];
    }

    /// <summary>Keeps the inputs of this run. Does nothing when they could not be determined.</summary>
    public void Save(LastBuild? build = null, LastFailures? failures = null)
    {
        if (current is null)
            return;
        // The user chose this directory, so the file can be theirs.
        if (Path.Exists(path) && Read() is null)
        {
            log?.Invoke($"The run record was not saved: {path} is in the way, and it is not a run record.");
            return;
        }
        var temporary = Path.Combine(directory, $"run-{Guid.NewGuid():N}.tmp");
        try
        {
            // If the run stops between these steps, the hash in the record does not match the build.
            var entry = current with { Build = BuildRoot is null || build is null ? null : Keep(build), Failures = failures, TestThreads = testThreads };
            File.WriteAllText(temporary, JsonSerializer.Serialize(entry, Protocol));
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

    private KeptBuild? Keep(LastBuild build)
    {
        if (!File.Exists(OwnerPath))
        {
            if (new[] { BuildPath, StagingPath }.FirstOrDefault(Path.Exists) is { } foreign)
            {
                log?.Invoke($"The original build is not kept. {foreign} is in the way, and Rmut did not write it.");
                return null;
            }
            File.WriteAllText(OwnerPath, "Rmut replaces and deletes the directories rmut-last-build and rmut-last-build-new beside this file.\n");
        }
        if (Directory.Exists(StagingPath))
            Directory.Delete(StagingPath, recursive: true);
        _ = new Workspace(build.Root, CancellationToken.None, includeBuildOutputs: true, destination: StagingPath);
        var content = ProjectBuildArtifacts.FingerprintTree(StagingPath, CancellationToken.None);
        if (Directory.Exists(BuildPath))
            Directory.Delete(BuildPath, recursive: true);
        Directory.Move(StagingPath, BuildPath);
        return new KeptBuild(content, build.Sources, build.Record);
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

    public void Dispose()
    {
        lease?.Dispose();
        lease = null;
    }
}
