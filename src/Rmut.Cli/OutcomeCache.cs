using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Rmut.Cli;

internal sealed record CacheAttribution(string SdkPath, string AssetsPath, string TestAssembly);

internal sealed class OutcomeCache
{
    private sealed record InputManifest(bool Complete, string[] ExternalInputs);
    private sealed record Entry(string Fingerprint, Dictionary<string, Outcome> Outcomes, string? WorkspaceFingerprint = null);

    private readonly string path;
    private readonly string manifestPath;
    private readonly string root;
    private readonly string project;
    private readonly string testProject;
    private readonly string execution;
    private readonly Dictionary<string, Outcome> recorded = new(StringComparer.Ordinal);
    private Entry? previous;
    private bool reused;
    private bool revalidated;
    private string? fingerprint;
    private string[] dependencies = [];
    private string[] installation = [];
    private string? snapshotRoot;
    private string? workspaceFingerprint;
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

    public async Task LoadAsync(string snapshot, string baselineRoot, string baselineProject, string baselineProduction, string? productionAssembly, string? selectedAssembly, TimeSpan timeout,
        CancellationToken cancellation, CacheAttribution? captured = null, Action<string>? log = null, Action<long, long>? deferredHashTiming = null)
    {
        try
        {
            var manifestData = File.ReadAllBytes(manifestPath);
            var manifest = JsonSerializer.Deserialize<InputManifest>(manifestData, JsonSerializerOptions.Web);
            if (manifest is not { Complete: true, ExternalInputs: not null } ||
                manifest.ExternalInputs.Any(string.IsNullOrWhiteSpace))
                return;

            var queryStarted = Stopwatch.GetTimestamp();
            var attribution = captured ?? await EvaluateAttributionAsync(baselineProject, timeout, cancellation);
            log?.Invoke(FormattableString.Invariant(
                $"Outcome cache attribution: {Stopwatch.GetElapsedTime(queryStarted).TotalSeconds:F6} s"));
            if (attribution is null)
                return;

            var sdkPath = attribution.SdkPath;
            var install = Directory.GetParent(sdkPath)?.Parent?.Parent;
            var assetsPath = attribution.AssetsPath;
            if (install is null || !Path.IsPathFullyQualified(assetsPath) ||
                !Workspace.Contains(baselineRoot, assetsPath))
                return;

            var testAssembly = attribution.TestAssembly;
            if (productionAssembly is null ||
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
            installation = [Path.Combine(install.FullName, "host"), Path.Combine(install.FullName, "shared"),
                Path.Combine(install.FullName, "packs"), Directory.GetParent(sdkPath)!.FullName];
            dependencies = [manifestPath,
                typeof(OutcomeCache).Assembly.Location, Path.Combine(AppContext.BaseDirectory, binary),
                Path.Combine(install.FullName, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"),
                .. manifest.ExternalInputs.Select(input => Path.GetFullPath(input, Path.GetDirectoryName(manifestPath)!)),
                .. Packages(restore.RootElement, baselineRoot, baselineProduction)];
            var hashStarted = Stopwatch.GetTimestamp();
            var current = deferredHashTiming is null
                ? Fingerprint(snapshot, cancellation)
                : await Task.Run(() =>
                {
                    var started = Stopwatch.GetTimestamp();
                    try
                    {
                        return Fingerprint(snapshot, cancellation);
                    }
                    finally
                    {
                        deferredHashTiming(started, Stopwatch.GetTimestamp());
                    }
                }, cancellation);
            log?.Invoke(FormattableString.Invariant(
                $"Outcome cache fingerprint: {Stopwatch.GetElapsedTime(hashStarted).TotalSeconds:F6} s"));
            if (!manifestData.AsSpan().SequenceEqual(File.ReadAllBytes(manifestPath)))
                return;
            fingerprint = current;
            snapshotRoot = snapshot;
            if (captured is not null)
                log?.Invoke("Captured cache attribution used.");
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return;
        }

        if (deferredHashTiming is null && ReadEntry() is { } entry && entry.Fingerprint == fingerprint)
            previous = entry;
    }

    public bool CanDeferMiss(string snapshot, CancellationToken cancellation)
    {
        try
        {
            workspaceFingerprint = Fingerprint(snapshot, cancellation, workspaceOnly: true);
            return ReadEntry() switch
            {
                null => true,
                { WorkspaceFingerprint: { } prior } => prior != workspaceFingerprint,
                _ => false
            };
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return false;
        }
    }

    private Entry? ReadEntry()
    {
        try
        {
            var data = File.ReadAllBytes(path);
            if (data.Length <= 32 || !SHA256.HashData(data.AsSpan(32)).AsSpan().SequenceEqual(data.AsSpan(0, 32)))
                return null;
            var entry = JsonSerializer.Deserialize<Entry>(data.AsSpan(32));
            return entry?.Outcomes is { } outcomes && outcomes.Values.All(IsReusable) ? entry : null;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return null;
        }
    }

    private static async Task<CacheAttribution?> EvaluateAttributionAsync(string project, TimeSpan timeout,
        CancellationToken cancellation)
    {
        var sdk = await DotnetProcess.RunAsync(Path.GetDirectoryName(project)!, timeout, cancellation,
            "msbuild", project, "-nologo", "-getProperty:MSBuildSDKsPath",
            "-getProperty:ProjectAssetsFile", "-getProperty:TargetPath");
        if (sdk.ExitCode != 0 || sdk.TimedOut)
            return null;

        using var evaluation = JsonDocument.Parse(sdk.Output);
        var properties = evaluation.RootElement.GetProperty("Properties");
        return new CacheAttribution(properties.GetProperty("MSBuildSDKsPath").GetString()!,
            properties.GetProperty("ProjectAssetsFile").GetString()!, properties.GetProperty("TargetPath").GetString()!);
    }

    public Dictionary<string, RunResult>? FindComplete(string[] ids)
    {
        if (previous is null || previous.Outcomes.Count != ids.Length ||
            !ids.All(previous.Outcomes.ContainsKey))
            return null;

        reused = true;
        return ids.ToDictionary(id => id, id => new RunResult(previous.Outcomes[id]), StringComparer.Ordinal);
    }

    public RunResult? Find(string key)
    {
        if (previous?.Outcomes.TryGetValue(key, out var outcome) != true)
            return null;

        reused = true;
        return new RunResult(outcome);
    }

    public bool ReusedOutcomesStillValid(CancellationToken cancellation)
    {
        try
        {
            if (!reused)
                return true;

            revalidated = Fingerprint(snapshotRoot!, cancellation) == fingerprint;
            return revalidated;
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
            report.Mutants.Count == 0 || report.Mutants.Count != recorded.Count)
            return;

        try
        {
            if (previous is not null && previous.Outcomes.Count == recorded.Count &&
                recorded.All(row => previous.Outcomes.TryGetValue(row.Key, out var outcome) && outcome == row.Value))
                return;
            if (!revalidated && Fingerprint(snapshotRoot!, cancellation) != fingerprint)
                return;

            var payload = JsonSerializer.SerializeToUtf8Bytes(new Entry(fingerprint, recorded, workspaceFingerprint));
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

    private string Fingerprint(string snapshot, CancellationToken cancellation, bool workspaceOnly = false)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value) => hash.AppendData(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

        void AddTree(string name, string file)
        {
            cancellation.ThrowIfCancellationRequested();
            if (Directory.Exists(file))
            {
                var directory = new DirectoryInfo(file);
                if (directory.LinkTarget is not null)
                    throw new IOException("Linked directory in outcome inputs.");
                Add("directory");
                Add(name);
                if (!OperatingSystem.IsWindows())
                    Add(((int)File.GetUnixFileMode(file)).ToString(System.Globalization.CultureInfo.InvariantCulture));
                foreach (var child in directory.EnumerateFileSystemInfos().OrderBy(entry => entry.Name, StringComparer.Ordinal))
                    AddTree(child.Name, child.FullName);
                Add("end");
                return;
            }

            Add("file");
            Add(name);
            if (!OperatingSystem.IsWindows())
                Add(((int)File.GetUnixFileMode(file)).ToString(System.Globalization.CultureInfo.InvariantCulture));
            var target = new FileInfo(file).LinkTarget;
            Add(target ?? "");
            hash.AppendData(FileDigest(file));
        }

        Add("rmut-outcomes-v3");
        Add(execution);
        Add(root);
        Add(project);
        Add(testProject);
        Add(RuntimeInformation.OSDescription);
        Add(RuntimeInformation.RuntimeIdentifier);
        AddTree("workspace", snapshot);
        if (workspaceOnly)
            return Convert.ToHexString(hash.GetHashAndReset());
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
                     .OrderBy(entry => (string)entry.Key, StringComparer.Ordinal))
        {
            Add((string)variable.Key);
            Add((string)variable.Value!);
        }
        Add("dependencies");
        Add(restoreGraph);
        foreach (var dependency in dependencies.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            AddTree(dependency, dependency);
        Add("installation");
        foreach (var directory in installation)
            AddListing(directory, new DirectoryInfo(directory), Add, cancellation);

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>
    /// Identify the .NET installation by names, sizes and modification times. It holds tens of
    /// thousands of files, and reading them all can take minutes.
    /// </summary>
    internal static void AddListing(string name, DirectoryInfo directory, Action<string> add, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (directory.LinkTarget is not null)
            throw new IOException("Linked directory in the .NET installation.");
        add("listing");
        add(name);
        foreach (var child in directory.EnumerateFileSystemInfos().OrderBy(entry => entry.Name, StringComparer.Ordinal))
        {
            if (child is DirectoryInfo nested)
            {
                AddListing(child.Name, nested, add, cancellation);
                continue;
            }

            var file = (FileInfo)child;
            var target = file.Attributes.HasFlag(FileAttributes.ReparsePoint) ? file.LinkTarget : null;
            if (target is not null)
                file = file.ResolveLinkTarget(returnFinalTarget: true) as FileInfo ?? throw new IOException("Unresolved link in the .NET installation.");
            add(FormattableString.Invariant($"{child.Name}\0{target}\0{file.Length}\0{file.LastWriteTimeUtc.Ticks}\0{(int)file.UnixFileMode}"));
        }
        add("end");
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
