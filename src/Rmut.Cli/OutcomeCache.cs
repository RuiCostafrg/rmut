using System.Collections;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Rmut.Cli;

internal sealed class OutcomeCache
{
    private sealed record InputManifest(bool Complete, string[] ExternalInputs);
    private sealed record Entry(string Fingerprint, Dictionary<string, Outcome> Outcomes, string? InputPrefix = null, string? XunitInventory = null,
        Dictionary<string, string>? SourceDigests = null, Dictionary<string, string>? Shapes = null,
        HashSet<string>? Compiled = null, Dictionary<string, string>? Rejections = null);

    private readonly string path;
    private readonly string manifestPath;
    private readonly string root;
    private readonly string project;
    private readonly string testProject;
    private readonly string execution;
    internal int ParallelDependencyPasses { get; private set; }
    public bool InputsVerified => fingerprint is not null;
    public bool SnapshotMatched => previous is not null;
    public bool SnapshotPresent { get; private set; }
    public bool SnapshotInvalidated { get; private set; }
    private readonly Dictionary<string, Outcome> recorded = new(StringComparer.Ordinal);
    private Entry? previous;
    internal string? ProjectInventory { get; set; }
    internal string? SeedInventory => ReadEntry()?.XunitInventory;
    private Dictionary<string, string>? sourceDigests;
    internal bool AuditInputsMatched { get; private set; }
    private readonly Dictionary<string, string> shapes = new(StringComparer.Ordinal);
    private readonly HashSet<string> compiled = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> rejections = new(StringComparer.Ordinal);
    private Entry? candidate;
    private (string Path, byte[] Digest)? original;
    private bool shapeMatched;
    private bool reusedCompilation;
    private bool reused;

    internal void MessageShape(SourceFile file, string digest)
    {
        if (sourceDigests is not null)
            shapes[file.Path] = digest;
        if (file.Selected && original is { } seed && file.Path == seed.Path &&
            candidate?.Shapes?.GetValueOrDefault(file.Path) == digest)
            shapeMatched = true;
    }

    internal void RememberCompilation(string key)
    {
        if (sourceDigests is not null)
            compiled.Add(key);
    }

    internal void RememberRejection(string key, SourceFile file, RunResult result)
    {
        if (sourceDigests is null || result is not { Outcome: Outcome.BuildFailed, Details: { } details })
            return;
        // Only source-local compiler errors qualify. Keep the actual messages and
        // locations for Rust's repair logic, excluding temporary workspace paths.
        var errors = new List<string>();
        foreach (var line in details.Split('\n'))
        {
            if (!line.Contains(": error ", StringComparison.Ordinal))
                continue;
            var start = line.IndexOf("/" + file.Path + "(", StringComparison.Ordinal);
            if (start < 0 || !line.Contains(": error CS", StringComparison.Ordinal))
                return;
            errors.Add(line[(start + 1)..].Split(" [/", 2)[0].TrimEnd());
        }
        if (errors.Count > 0)
            rejections[key] = string.Join(Environment.NewLine, errors.Distinct(StringComparer.Ordinal));
    }

    internal RunResult? ReuseCompilation(SourceFile file, string key, bool compileOnly, bool downstream, bool allowErrors,
        bool trustProjectBuild = false)
    {
        if (!shapeMatched || !compileOnly || file.Selected || original is not { } seed ||
            file.Path == seed.Path || candidate is null)
            return null;
        if (downstream)
        {
            if (!trustProjectBuild) return null;
            key = "project " + key;
            allowErrors = false;
        }
        RunResult result;
        if (candidate.Compiled?.Contains(key) == true)
            result = new(Outcome.Passed);
        else if (allowErrors && candidate.Rejections?.GetValueOrDefault(key) is { Length: > 0 } errors)
            result = new(Outcome.BuildFailed, errors);
        else
            return null;
        reusedCompilation = true;
        return result;
    }

    private string? fingerprint;
    private string? inputPrefix;
    public bool RejectedBeforeDependencies { get; private set; }
    private string[] dependencies = [];
    private string restoreGraph = "";

    private OutcomeCache(string path, string manifestPath, string root, string project, string testProject, string execution)
    {
        this.path = path;
        this.manifestPath = manifestPath;
        this.root = root;
        this.project = project;
        this.testProject = testProject;
        this.execution = execution;
    }

    // A speculative load must never publish hits into the active session.
    internal OutcomeCache IndependentLoad() => new(path, manifestPath, root, project, testProject, execution);

    public static OutcomeCache? Open(OutcomeCacheOptions? options, string root, string project, string testProject, string execution)
    {
        if (options is null)
            return null;

        var path = Path.GetFullPath(options.CachePath);
        var manifest = Path.GetFullPath(options.InputsPath);
        if (Workspace.Contains(root, path) || Workspace.Contains(path, manifest))
            throw new IOException("The outcome cache must be outside the input workspace and separate from the input manifest.");
        return new OutcomeCache(path, manifest, root, project, testProject, execution);
    }

    public async Task LoadAsync(string snapshot, string baselineRoot, string baselineProject, string baselineProduction, string? selectedAssembly, TimeSpan timeout,
        CancellationToken cancellation, CompilerReplay.Evaluation? captured = null, bool rejectChangedInputs = false, IReadOnlySet<string>? auditChanges = null)
    {
        try
        {
            var manifestData = File.ReadAllBytes(manifestPath);
            var manifest = JsonSerializer.Deserialize<InputManifest>(manifestData, JsonSerializerOptions.Web);
            if (manifest is not { Complete: true, ExternalInputs: not null } ||
                manifest.ExternalInputs.Any(string.IsNullOrWhiteSpace))
                return;

            string sdkPath, assetsPath, testAssembly, productionAssembly;
            if (captured is not null)
            {
                (sdkPath, assetsPath, testAssembly, productionAssembly) =
                    (captured.SdkPath, captured.Assets, captured.Test, captured.Production);
            }
            else
            {
                var sdk = await DotnetProcess.RunAsync(Path.GetDirectoryName(baselineProject)!, timeout, cancellation,
                    "msbuild", baselineProject, "-nologo", "-getProperty:MSBuildSDKsPath",
                    "-getProperty:ProjectAssetsFile", "-getProperty:TargetPath");
                if (sdk.ExitCode != 0 || sdk.TimedOut)
                    return;

                using var evaluation = JsonDocument.Parse(sdk.Output);
                var properties = evaluation.RootElement.GetProperty("Properties");
                sdkPath = properties.GetProperty("MSBuildSDKsPath").GetString()!;
                assetsPath = properties.GetProperty("ProjectAssetsFile").GetString()!;

                testAssembly = properties.GetProperty("TargetPath").GetString()!;
                var production = await DotnetProcess.RunAsync(Path.GetDirectoryName(baselineProduction)!, timeout,
                    cancellation, "msbuild", baselineProduction, "-nologo", "-getProperty:TargetPath");
                productionAssembly = production.Output.Trim();
                if (production.ExitCode != 0 || production.TimedOut)
                    return;
            }
            var install = Directory.GetParent(sdkPath)?.Parent?.Parent;
            if (install is null || !Path.IsPathFullyQualified(assetsPath) ||
                !Workspace.Contains(baselineRoot, assetsPath) ||
                !Path.IsPathFullyQualified(testAssembly) || !Path.IsPathFullyQualified(productionAssembly) ||
                !Workspace.Contains(baselineRoot, testAssembly) || !Workspace.Contains(baselineRoot, productionAssembly) ||
                !File.Exists(testAssembly) || (selectedAssembly is not null &&
                    !Path.GetRelativePath(testAssembly, selectedAssembly).Equals(".", StringComparison.Ordinal)))
                return;

            var copiedAssembly = Path.Combine(Path.GetDirectoryName(testAssembly)!, Path.GetFileName(productionAssembly));
            if (!FileDigest(productionAssembly).AsSpan().SequenceEqual(FileDigest(copiedAssembly)))
                return;

            var binary = OperatingSystem.IsWindows() ? "rmut-native.exe" : "rmut-native";
            var assets = File.ReadAllText(assetsPath);
            restoreGraph = assets.Replace(JsonEncodedText.Encode(baselineRoot).ToString(), "<workspace>",
                StringComparison.Ordinal);
            using var restore = JsonDocument.Parse(assets);
            dependencies = [manifestPath,
                typeof(OutcomeCache).Assembly.Location, Path.Combine(AppContext.BaseDirectory, binary),
                Path.Combine(install.FullName, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"),
                Path.Combine(install.FullName, "host"), Path.Combine(install.FullName, "shared"),
                Path.Combine(install.FullName, "packs"), Directory.GetParent(sdkPath)!.FullName,
                .. manifest.ExternalInputs.Select(input => Path.GetFullPath(input, Path.GetDirectoryName(manifestPath)!)),
                .. Packages(restore.RootElement, baselineRoot, baselineProduction)];
            var entry = ReadEntry();
            var expected = rejectChangedInputs && entry?.InputPrefix is { Length: 64 } prefix ? prefix : null;
            if (auditChanges is { Count: 0 })
                sourceDigests = new(StringComparer.Ordinal);
            var current = Fingerprint(snapshot, cancellation, out inputPrefix, expected, collect: sourceDigests);
            // Reconstruct the seed with its original file bytes'
            // digest, preserving current paths, file modes and every other input.
            if (current is null && auditChanges is { Count: 1 } && entry?.SourceDigests is { } digests &&
                digests.TryGetValue(auditChanges.Single(), out var old) && old is { Length: 64 } &&
                old.All(Uri.IsHexDigit))
            {
                original = (auditChanges.Single(), Convert.FromHexString(old));
                AuditInputsMatched = Fingerprint(snapshot, cancellation, out _, expected,
                    replace: original) == entry.Fingerprint;
            }
            if (!manifestData.AsSpan().SequenceEqual(File.ReadAllBytes(manifestPath)))
                return;
            if (current is null)
            {
                // A prefix mismatch can only reject. Leave the cache read-only:
                // no dependency fingerprint means no hits and no publication.
                if (AuditInputsMatched)
                    candidate = entry;
                SnapshotInvalidated = RejectedBeforeDependencies = true;
                return;
            }
            fingerprint = current;
            if (entry is not null)
            {
                if (entry.Fingerprint == fingerprint)
                    previous = entry;
                else
                    SnapshotInvalidated = true;
            }
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return;
        }
    }

    private Entry? ReadEntry()
    {
        try
        {
            SnapshotPresent = File.Exists(path);
            var data = File.ReadAllBytes(path);
            if (data.Length <= 32 || !SHA256.HashData(data.AsSpan(32)).AsSpan().SequenceEqual(data.AsSpan(0, 32)))
                return null;
            var entry = JsonSerializer.Deserialize<Entry>(data.AsSpan(32));
            return entry is { Fingerprint.Length: 64, Outcomes.Count: > 0 } &&
                entry.Outcomes.Values.All(IsReusable) ? entry : null;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return null;
        }
    }

    public RunResult? Find(string key)
    {
        if (previous?.Outcomes.TryGetValue(key, out var outcome) != true)
            return null;

        reused = true;
        return new RunResult(outcome);
    }

    public bool ReusedOutcomesStillValid(CancellationToken cancellation, bool? parallelDependencies = null)
    {
        try
        {
            if (reusedCompilation)
            {
                using var current = new Workspace(root, cancellation);
                Fingerprint(current.Root, cancellation, out var prefix, prefixOnly: true);
                if (prefix != inputPrefix)
                    return false;
                return Fingerprint(current.Root, cancellation, out _, candidate!.InputPrefix, replace: original,
                    parallelDependencies: parallelDependencies)
                    == candidate.Fingerprint;
            }
            return !reused || AuthoredInputsStillMatch(cancellation);
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return false;
        }
    }

    public void Remember(string key, RunResult result)
    {
        if (fingerprint is not null && IsReusable(result.Outcome))
            recorded[key] = result.Outcome;
    }

    public void Save(RunReport report, CancellationToken cancellation)
    {
        if (fingerprint is null || report.Baseline.Outcome != Outcome.Passed || report.Error is not null ||
            recorded.Count == 0 || report.Mutants.Any(mutant => mutant.Outcome == Outcome.RunnerError))
            return;

        try
        {
            if (previous is not null && previous.Outcomes.Count == recorded.Count &&
                recorded.All(row => previous.Outcomes.TryGetValue(row.Key, out var outcome) && outcome == row.Value))
                return;
            if (!AuthoredInputsStillMatch(cancellation))
                return;

            var payload = JsonSerializer.SerializeToUtf8Bytes(new Entry(fingerprint, recorded, inputPrefix, ProjectInventory, sourceDigests,
                sourceDigests is null ? null : shapes, sourceDigests is null ? null : compiled,
                rejections.Count == 0 ? null : rejections));
            var directory = Path.GetDirectoryName(path)!;
            var temporary = Path.Combine(directory, $".rmut-outcomes-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                {
                    stream.Write(SHA256.HashData(payload));
                    stream.Write(payload);
                    stream.Flush(flushToDisk: true);
                }
                cancellation.ThrowIfCancellationRequested();
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            // The completed run is still valid if the optional cache cannot be published.
        }
    }

    private bool AuthoredInputsStillMatch(CancellationToken cancellation)
    {
        using var current = new Workspace(root, cancellation);
        return Fingerprint(current.Root, cancellation, out _) == fingerprint;
    }

    private string? Fingerprint(string snapshot, CancellationToken cancellation, out string prefix, string? expected = null,
        Dictionary<string, string>? collect = null, (string Path, byte[] Digest)? replace = null, bool prefixOnly = false,
        bool? parallelDependencies = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value) => hash.AppendData(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

        void AddDirectoryHeader(DirectoryInfo directory, string name, MemoryStream? buffer)
        {
            if (directory.LinkTarget is not null)
                throw new IOException("Linked directory in outcome inputs.");
            void Field(string value)
            {
                if (buffer is null) Add(value);
                else buffer.Write(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
            }
            Field("directory");
            Field(name);
            if (!OperatingSystem.IsWindows())
                Field(((int)File.GetUnixFileMode(directory.FullName)).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        void AddTree(string name, string file, bool workspace = false, MemoryStream? buffer = null)
        {
            void Append(byte[] bytes)
            {
                if (buffer is null) hash.AppendData(bytes);
                else buffer.Write(bytes);
            }
            void Field(string value) => Append(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
            cancellation.ThrowIfCancellationRequested();
            if (Directory.Exists(file))
            {
                var directory = new DirectoryInfo(file);
                AddDirectoryHeader(directory, name, buffer);
                foreach (var child in directory.EnumerateFileSystemInfos().OrderBy(entry => entry.Name, StringComparer.Ordinal))
                    AddTree(child.Name, child.FullName, workspace, buffer);
                Field("end");
                return;
            }

            Field("file");
            Field(name);
            if (!OperatingSystem.IsWindows())
                Field(((int)File.GetUnixFileMode(file)).ToString(System.Globalization.CultureInfo.InvariantCulture));
            var target = new FileInfo(file).LinkTarget;
            Field(target ?? "");
            var digest = FileDigest(file);
            if (workspace && target is null && (collect is not null || replace.HasValue) &&
                file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                var relative = Path.GetRelativePath(snapshot, file).Replace(Path.DirectorySeparatorChar, '/');
                if (collect is not null)
                    collect[relative] = Convert.ToHexString(digest);
                if (replace is { } seed && seed.Path == relative && !digest.AsSpan().SequenceEqual(seed.Digest))
                    digest = seed.Digest;
            }
            Append(digest);
        }

        Add("rmut-outcomes-v2");
        Add(execution);
        Add(root);
        Add(project);
        Add(testProject);
        Add(RuntimeInformation.OSDescription);
        Add(RuntimeInformation.RuntimeIdentifier);
        AddTree("workspace", snapshot, true);
        prefix = Convert.ToHexString(hash.GetCurrentHash());
        if (prefixOnly || (expected is not null && prefix != expected))
            return null;
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
                     .OrderBy(entry => (string)entry.Key, StringComparer.Ordinal))
        {
            Add((string)variable.Key);
            Add((string)variable.Value!);
        }
        Add("dependencies");
        Add(restoreGraph);
        var ordered = dependencies.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (replace.HasValue && (parallelDependencies ?? Environment.GetEnvironmentVariable("RMUT_PARALLEL_DIGESTS") == "1"))
        {
            // Split large SDK roots into immediate children so a single
            // worker does not own the entire SDK. Commit the field digests in
            // serial traversal order, regardless of completion order.
            var entries = new List<(string Name, string Path, MemoryStream Buffer)>();
            var trees = new List<MemoryStream>();
            void QueueTree(string name, string path)
            {
                var buffer = new MemoryStream();
                entries.Add((name, path, buffer));
                trees.Add(buffer);
            }
            foreach (var dependency in ordered)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!Directory.Exists(dependency))
                {
                    QueueTree(dependency, dependency);
                    continue;
                }
                var header = new MemoryStream();
                trees.Add(header);
                var directory = new DirectoryInfo(dependency);
                AddDirectoryHeader(directory, dependency, header);
                foreach (var child in directory.EnumerateFileSystemInfos().OrderBy(entry => entry.Name, StringComparer.Ordinal))
                    QueueTree(child.Name, child.FullName);
                var footer = new MemoryStream();
                footer.Write(SHA256.HashData("end"u8));
                trees.Add(footer);
            }
            try
            {
                Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(entries, loadBalance: true),
                    new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = cancellation },
                    entry => AddTree(entry.Name, entry.Path, buffer: entry.Buffer));
            }
            catch (AggregateException ex) when (ex.Flatten().InnerExceptions.All(e =>
                Unavailable(e) || e is OperationCanceledException))
            {
                cancellation.ThrowIfCancellationRequested();
                throw new IOException("Unable to read dependency inputs.", ex);
            }
            foreach (var tree in trees)
            {
                cancellation.ThrowIfCancellationRequested();
                hash.AppendData(tree.GetBuffer().AsSpan(0, checked((int)tree.Length)));
            }
            ParallelDependencyPasses++;
        }
        else
            foreach (var dependency in ordered)
                AddTree(dependency, dependency);

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static IEnumerable<string> Packages(JsonElement assets, string baselineRoot, string baselineProduction)
    {
        var restore = assets.GetProperty("project").GetProperty("restore");
        var projectDirectory = Path.GetDirectoryName(restore.GetProperty("projectPath").GetString()!)!;
        string? productionLibrary = null;
        var folders = assets.GetProperty("packageFolders").EnumerateObject().Select(folder => folder.Name).ToArray();
        foreach (var library in assets.GetProperty("libraries").EnumerateObject().OrderBy(library => library.Name))
        {
            var relative = library.Value.GetProperty("path").GetString()!;
            switch (library.Value.GetProperty("type").GetString())
            {
                case "package" when !Path.IsPathRooted(relative):
                    var locations = folders.Select(folder => Path.GetFullPath(relative, folder))
                        .Where(Directory.Exists).ToArray();
                    if (locations.Length != 1)
                        throw new IOException("Ambiguous or unavailable restored package.");
                    yield return locations[0];
                    break;
                case "project":
                    var reference = Path.GetFullPath(relative, projectDirectory);
                    if (!Workspace.Contains(baselineRoot, reference) || !File.Exists(reference))
                        throw new IOException("Project reference is outside the baseline workspace.");
                    if (reference.Equals(baselineProduction,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                        productionLibrary = library.Name;
                    break;
                default:
                    throw new IOException("Untracked library in the restore graph.");
            }
        }
        if (productionLibrary is null || !assets.GetProperty("targets").EnumerateObject().All(target =>
            target.Value.TryGetProperty(productionLibrary, out var production) &&
            production.TryGetProperty("compile", out var compile) && compile.EnumerateObject().Any() &&
            production.TryGetProperty("runtime", out var runtime) && runtime.EnumerateObject().Any()))
            throw new IOException("The production project is not attributable in the test restore graph.");
    }

    private static byte[] FileDigest(string path)
    {
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }

    private static bool IsReusable(Outcome outcome) => outcome is Outcome.Passed or Outcome.TestFailed;

    private static bool Unavailable(Exception exception) => exception is IOException or UnauthorizedAccessException or
        JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or Win32Exception;
}
