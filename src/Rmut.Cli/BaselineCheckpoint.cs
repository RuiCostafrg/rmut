using System.Collections;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rmut.Cli;

// Scoped to the audited, two-project fixture layout. The working directory is
// disposable even when its absolute name persists between invocations.
internal sealed class BaselineCheckpoint(string directory, FileStream lease) : IDisposable
{
    private sealed record Manifest(string Inputs, string Build, CacheAttribution Attribution);
    private string? restoredInputs;
    private static readonly string[] Files =
    [
        "Subject/Subject.cs", "Subject/Subject.csproj", "Subject.Tests/Subject.Tests.csproj",
        "Subject.Tests/SubjectTests.cs", "cache-inputs.json"
    ];

    public string WorkingPath => Path.Combine(directory, "work");
    public string CaptureTarget => Path.Combine(directory, "capture.targets");
    private string ManifestPath => Path.Combine(directory, "manifest.json");
    private string SavedPath => Path.Combine(directory, "checkpoint");

    public static BaselineCheckpoint? TryOpen(string root, Workspace snapshot, string project, string testProject,
        OutcomeCacheOptions options)
    {
        if (!OperatingSystem.IsLinux() || snapshot.SkippedLinks ||
            Path.GetRelativePath(root, project) != Files[1] || Path.GetRelativePath(root, testProject) != Files[2])
            return null;

        try
        {
            var names = Directory.EnumerateFiles(snapshot.Root, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(snapshot.Root, file));
            if (!names.Order(StringComparer.Ordinal).SequenceEqual(Files.Order(StringComparer.Ordinal)))
                return null;
            if (!Matches(Path.Combine(snapshot.Root, Files[1]), "E2C08643E21EBA9123E4B319840FEC508EFC44B473A7CAB491D6188E5F6905CA") ||
                !Matches(Path.Combine(snapshot.Root, Files[2]), "0927D78CC55539BDB125E56CA9F7774087D023F95BE4D684F101E31566265E8F"))
                return null;
            var manifest = File.ReadAllBytes(Path.GetFullPath(options.InputsPath));
            if (!manifest.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(snapshot.Root, Files[4]))))
                return null;
            using var json = JsonDocument.Parse(manifest);
            if (!json.RootElement.GetProperty("complete").GetBoolean() ||
                json.RootElement.GetProperty("externalInputs").GetArrayLength() != 0)
                return null;

            var directory = Path.GetFullPath(options.CachePath) + ".build";
            if (directory.IndexOfAny([';', '\'', '$', '%']) >= 0 ||
                Workspace.Contains(root, directory) || Workspace.Contains(directory, root))
                return null;
            for (var ancestor = new DirectoryInfo(directory); ancestor is not null; ancestor = ancestor.Parent)
                if (ancestor.LinkTarget is not null)
                    return null;
            Directory.CreateDirectory(directory);
            foreach (var name in new[] { "lock", "owner", "manifest.json", "manifest.json.tmp", "capture.targets", "work", "checkpoint" })
            {
                var path = Path.Combine(directory, name);
                if (new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null)
                    return null;
            }
            var lease = new FileStream(Path.Combine(directory, "lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            try
            {
                var owner = Path.Combine(directory, "owner");
                if (!File.Exists(owner))
                {
                    if (Directory.EnumerateFileSystemEntries(directory).Any(path => Path.GetFileName(path) != "lock"))
                        return null;
                    File.WriteAllText(owner, root);
                }
                if (File.ReadAllText(owner) != root)
                    return null;
                var checkpoint = new BaselineCheckpoint(directory, lease);
                lease = null!;
                return checkpoint;
            }
            finally
            {
                lease?.Dispose();
            }
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return null;
        }
    }

    public Workspace CreateWorkspace(Workspace snapshot, CancellationToken cancellation)
    {
        if (Directory.Exists(WorkingPath))
            Directory.Delete(WorkingPath, recursive: true);
        return new Workspace(snapshot.Root, cancellation, destination: WorkingPath);
    }

    public bool TryRestore(Workspace snapshot, CompilerServer server, CancellationToken cancellation)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(ManifestPath));
            if (manifest is null || !server.IsSdkDirectory(Path.GetDirectoryName(manifest.Attribution.SdkPath)!) || manifest.Build != Digest([SavedPath], cancellation) ||
                manifest.Inputs != Inputs(snapshot, manifest.Attribution, SavedPath, cancellation))
                return false;

            using var saved = CopyBuild(SavedPath, cancellation);
            if (saved.SkippedLinks)
                return false;
            Directory.Delete(WorkingPath, recursive: true);
            Directory.Move(saved.Root, WorkingPath);
            File.Copy(Path.Combine(snapshot.Root, Files[0]), Path.Combine(WorkingPath, Files[0]), overwrite: true);
            // Capture a new production compiler invocation even on a complete workspace hit.
            File.Delete(Path.Combine(WorkingPath, "Subject/obj/Debug/net10.0/Subject.dll"));
            restoredInputs = manifest.Inputs;
            return true;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return false;
        }
    }

    public bool Revalidate(Workspace snapshot, CacheAttribution? attribution, CancellationToken cancellation)
    {
        try
        {
            return attribution is not null && restoredInputs == Inputs(snapshot, attribution, WorkingPath, cancellation);
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return false;
        }
    }

    public void Save(Workspace snapshot, CacheAttribution attribution, CancellationToken cancellation)
    {
        try
        {
            var inputs = Inputs(snapshot, attribution, WorkingPath, cancellation);
            using var copy = CopyBuild(WorkingPath, cancellation);
            if (copy.SkippedLinks)
                return;
            var manifest = new Manifest(inputs, Digest([copy.Root], cancellation), attribution);
            // Readers hold the same lease. A crash before publishing the replacement
            // manifest leaves either a missing checkpoint or a digest mismatch.
            File.Delete(ManifestPath);
            if (Directory.Exists(SavedPath))
                Directory.Delete(SavedPath, recursive: true);
            Directory.Move(copy.Root, SavedPath);
            var pending = ManifestPath + ".tmp";
            File.WriteAllBytes(pending, JsonSerializer.SerializeToUtf8Bytes(manifest));
            File.Move(pending, ManifestPath, overwrite: true);
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            // Checkpoint publication is optional.
        }
    }

    private Workspace CopyBuild(string path, CancellationToken cancellation) =>
        new(path, cancellation, includeBuildOutputs: true,
            destination: Path.Combine(directory, "stage-" + Guid.NewGuid().ToString("N")));

    private string Inputs(Workspace snapshot, CacheAttribution attribution, string buildRoot, CancellationToken cancellation)
    {
        if (!Workspace.Contains(WorkingPath, attribution.AssetsPath))
            throw new IOException("Restore graph is outside the checkpoint workspace.");
        var sdk = Directory.GetParent(attribution.SdkPath)!;
        var install = sdk.Parent!.Parent!;
        using var assets = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(buildRoot,
            Path.GetRelativePath(WorkingPath, attribution.AssetsPath))));
        var packages = OutcomeCache.Packages(assets.RootElement, WorkingPath, Path.Combine(WorkingPath, Files[1]));
        var paths = new[] { "host", "shared", "packs", "dotnet" }.Select(name => Path.Combine(install.FullName, name))
            .Append(sdk.FullName)
            .Append(typeof(BaselineCheckpoint).Assembly.Location)
            .Append(CaptureTarget)
            .Concat(packages).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        // Package and SDK contents participate, including targets and runtime files.
        var dependencies = Digest(paths, cancellation, includeRootNames: true);
        var source = Digest(Files.Skip(1).Select(name => Path.Combine(snapshot.Root, name)), cancellation);
        var environment = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .OrderBy(item => (string)item.Key, StringComparer.Ordinal);
        return dependencies + source + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(assets.RootElement.GetRawText()))) +
            Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(environment.Select(item => new[] { item.Key, item.Value }))));
    }

    private static string Digest(IEnumerable<string> paths, CancellationToken cancellation, bool includeRootNames = false)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string text) => hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        void Visit(FileSystemInfo item, bool root = false)
        {
            cancellation.ThrowIfCancellationRequested();
            if (item.LinkTarget is not null)
                throw new IOException("Linked checkpoint input.");
            Add(root ? "" : item.Name);
            if (!OperatingSystem.IsWindows())
                Add(((int)File.GetUnixFileMode(item.FullName)).ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (item is DirectoryInfo directory)
            {
                Add("directory");
                foreach (var child in directory.EnumerateFileSystemInfos().OrderBy(x => x.Name, StringComparer.Ordinal))
                    Visit(child);
                Add("end");
            }
            else
            {
                Add("file");
                using var file = File.OpenRead(item.FullName);
                hash.AppendData(SHA256.HashData(file));
            }
        }

        foreach (var path in paths)
        {
            if (includeRootNames)
                Add(path);
            Visit(Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path), root: true);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static bool Matches(string path, string expected) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) == expected;

    private static bool Unavailable(Exception exception) => exception is IOException or UnauthorizedAccessException or
        JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException;

    public void Dispose() => lease.Dispose();
}
