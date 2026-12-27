using System.Collections;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rmut.Cli;

internal sealed class ProjectBuildArtifacts(string directory, string manifest, string editedSource, string configuration,
    FileStream lease, Action<string>? log) : IDisposable
{
    private sealed record Manifest(bool Complete, string[] ExternalInputs);
    private sealed record Entry(string Inputs, string Outputs, string Source);
    private static readonly JsonSerializerOptions Protocol = JsonSerializerOptions.Web;

    private string Seed => Path.Combine(directory, "seed");
    private string Metadata => Path.Combine(Seed, "entry.json");
    private string Outputs => Path.Combine(Seed, "workspace");

    /// <summary>The seed's copy of a file that has this path relative to the workspace.</summary>
    public string SeedFile(string relative) => Path.Combine(Outputs, relative);

    public string BuildRoot { get; } = BuildRootOf(directory);

    /// <summary>The run that holds this file open in a storage directory may use the build root of that directory.</summary>
    public const string LockName = "rmut-build.lock";

    /// <summary>The directory in which to build, always the same for one storage directory.</summary>
    public static string BuildRootOf(string directory) => Path.Combine(Path.GetTempPath(),
        $"rmut-build-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory)))}");

    public static ProjectBuildArtifacts? TryOpen(string directory, string root, string source,
        string manifest, string configuration, Action<string>? log)
    {
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (Workspace.Contains(root, directory) || Workspace.Contains(directory, root) ||
            !Workspace.Contains(root, source))
            throw new IOException("Project artifacts must be separate from the input workspace.");

        FileStream? lease = null;
        try
        {
            Directory.CreateDirectory(directory);
            if (new DirectoryInfo(directory).LinkTarget is not null)
                return null;
            lease = File.Open(Path.Combine(directory, LockName), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            var artifacts = new ProjectBuildArtifacts(directory, Path.GetFullPath(manifest),
                Path.GetRelativePath(root, source), configuration, lease, log);
            if (Path.Exists(artifacts.BuildRoot))
                return null;
            lease = null;
            return artifacts;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return null;
        }
        finally
        {
            lease?.Dispose();
        }
    }

    public async Task<bool> TryRestoreAsync(Workspace workspace, string testProject,
        TimeSpan timeout, CancellationToken cancellation)
    {
        try
        {
            if (workspace.SkippedLinks || !File.Exists(Metadata))
                return false;

            var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllText(Metadata), Protocol);
            var source = Path.Combine(workspace.Root, editedSource);
            if (entry is null || entry.Source == Digest(source) ||
                entry.Outputs != FingerprintTree(Outputs, cancellation))
                return false;

            var inputs = await FingerprintInputsAsync(workspace.Root, Outputs, testProject, timeout, cancellation);
            if (inputs is null || inputs != entry.Inputs)
                return false;

            var edited = await File.ReadAllBytesAsync(source, cancellation);
            using var seed = new Workspace(Outputs, cancellation, includeBuildOutputs: true);
            if (seed.SkippedLinks)
                return false;
            await File.WriteAllBytesAsync(Path.Combine(seed.Root, editedSource), edited, cancellation);
            workspace.RestoreSnapshot(seed);
            return true;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            log?.Invoke($"Project build artifacts not used: {ex.Message}");
            return false;
        }
    }

    public sealed class SeedPublication(string staging, string seed) : IDisposable
    {
        public void Commit()
        {
            try { Directory.Move(staging, seed); }
            catch (Exception ex) when (Unavailable(ex)) { }
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(staging))
                    Directory.Delete(staging, recursive: true);
            }
            catch (Exception ex) when (Unavailable(ex)) { }
        }
    }

    public async Task<SeedPublication?> StageAsync(Workspace inputs, Workspace artifacts, string testProject,
        TimeSpan timeout, CancellationToken cancellation)
    {
        if (inputs.SkippedLinks || artifacts.SkippedLinks || File.Exists(Metadata))
            return null;

        var staging = Path.Combine(directory, $"staging-{Guid.NewGuid():N}");
        var publication = new SeedPublication(staging, Seed);
        var ready = false;
        try
        {
            var fingerprint = await FingerprintInputsAsync(inputs.Root, artifacts.Root, artifacts.Map(testProject),
                timeout, cancellation);
            if (fingerprint is null)
                return null;

            Directory.CreateDirectory(staging);
            var staged = new Workspace(artifacts.Root, cancellation, includeBuildOutputs: true,
                destination: Path.Combine(staging, "workspace"));
            if (staged.SkippedLinks)
                return null;
            var entry = new Entry(fingerprint, FingerprintTree(staged.Root, cancellation),
                Digest(Path.Combine(inputs.Root, editedSource)));
            File.WriteAllText(Path.Combine(staging, "entry.json"), JsonSerializer.Serialize(entry, Protocol));
            // The staged copy belongs to the publication now.
            ready = true;
            return publication;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            log?.Invoke($"Project build artifacts not saved: {ex.Message}");
            return null;
        }
        finally
        {
            if (!ready)
                publication.Dispose();
        }
    }

    private Task<string?> FingerprintInputsAsync(string sourceRoot, string artifactsRoot, string testProject,
        TimeSpan timeout, CancellationToken cancellation) =>
        FingerprintInputsAsync("rmut-project-artifacts-v3", configuration, manifest, FingerprintTree(sourceRoot, cancellation, editedSource),
            artifactsRoot, testProject, timeout, cancellation, reason => log?.Invoke($"Project build artifacts unavailable: {reason}."));

    /// <summary>
    /// Covers everything that can change a build or a test: the given sources, the environment, the SDK, the packages and
    /// the external inputs of the manifest. Returns null, with a reason, when one of them cannot be determined.
    /// </summary>
    internal static async Task<string?> FingerprintInputsAsync(string purpose, string configuration, string manifest, string sources,
        string artifactsRoot, string testProject, TimeSpan timeout, CancellationToken cancellation, Action<string> refuse)
    {
        var inputManifest = File.ReadAllText(manifest);
        var inputs = JsonSerializer.Deserialize<Manifest>(inputManifest, Protocol);
        if (inputs is not { Complete: true, ExternalInputs: not null } ||
            inputs.ExternalInputs.Any(string.IsNullOrWhiteSpace))
            return Refuse("the input manifest is not complete");

        var sdk = await CompilerServer.TryCreateAsync(Path.GetDirectoryName(testProject)!, timeout, cancellation);
        if (sdk is null)
            return Refuse("the SDK could not be resolved");
        if (sdk.FindSdkEnvironmentOverride() is { } variable)
            return Refuse($"the environment sets {variable}");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value) => hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        Add(purpose);
        Add(configuration);
        Add(inputManifest);
        Add(sources);
        foreach (DictionaryEntry item in Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
                     .OrderBy(item => (string)item.Key, StringComparer.Ordinal))
        {
            Add((string)item.Key);
            Add((string)item.Value!);
        }
        string[] installation = [sdk.SdkPath, .. new[] { "host", "packs", "shared" }.Select(name => Path.Combine(sdk.InstallPath, name))];
        foreach (var installed in installation)
            OutcomeCache.AddListing(installed, new DirectoryInfo(installed), Add, cancellation);
        var dependencies = new SortedSet<string>(StringComparer.Ordinal)
        {
            Path.Combine(sdk.InstallPath, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet")
        };
        if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { } driver)
        {
            if (!Path.IsPathFullyQualified(driver))
                return Refuse("DOTNET_HOST_PATH is not a full path");
            dependencies.Add(driver);
        }
        foreach (var external in inputs.ExternalInputs)
            dependencies.Add(Path.GetFullPath(external, Path.GetDirectoryName(manifest)!));
        var foundAssets = false;
        foreach (var file in Directory.EnumerateFiles(artifactsRoot, "project.assets.json", SearchOption.AllDirectories))
        {
            using var assets = JsonDocument.Parse(File.ReadAllText(file));
            var folders = assets.RootElement.GetProperty("packageFolders").EnumerateObject()
                .Select(folder => folder.Name).ToArray();
            foreach (var library in assets.RootElement.GetProperty("libraries").EnumerateObject())
            {
                if (library.Value.GetProperty("type").GetString() != "package")
                    continue;
                var relative = library.Value.GetProperty("path").GetString()!;
                if (Path.IsPathRooted(relative))
                    return Refuse($"{library.Name} has no package folder");
                var path = folders.Select(folder => Path.GetFullPath(relative, folder)).Where(Directory.Exists).Single();
                if (!folders.Any(folder => Workspace.Contains(folder, path)))
                    return Refuse($"{library.Name} is outside the package folders");
                dependencies.Add(path);
            }
            foundAssets = true;
        }
        if (!foundAssets)
            return Refuse("the build has no project.assets.json");
        foreach (var path in dependencies)
        {
            Add(path);
            Add(FingerprintTree(path, cancellation));
        }
        return Convert.ToHexString(hash.GetHashAndReset());

        string? Refuse(string reason)
        {
            refuse(reason);
            return null;
        }
    }

    internal static string FingerprintTree(string root, CancellationToken cancellation, string? excludedFile = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value) => hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        Visit(root, ".");
        return Convert.ToHexString(hash.GetHashAndReset());

        void Visit(string path, string relative)
        {
            cancellation.ThrowIfCancellationRequested();
            if (relative == excludedFile)
                return;
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"{path} is a link.");
            var directory = (attributes & FileAttributes.Directory) != 0;
            Add(directory ? "directory" : "file");
            Add(relative);
            if (!OperatingSystem.IsWindows())
                Add(((int)File.GetUnixFileMode(path)).ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (directory)
            {
                foreach (var child in Directory.EnumerateFileSystemEntries(path).Order(StringComparer.Ordinal))
                    Visit(child, Path.GetRelativePath(root, child));
                Add("end");
            }
            else
            {
                Add(Digest(path));
            }
        }
    }

    private static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static bool Unavailable(Exception exception) => exception is IOException or UnauthorizedAccessException or
        JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or
        System.ComponentModel.Win32Exception;

    public void Dispose() => lease.Dispose();
}
