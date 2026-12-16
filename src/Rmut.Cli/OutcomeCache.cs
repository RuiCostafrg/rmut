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
    private sealed record Entry(string Fingerprint, Dictionary<string, Outcome> Outcomes, string? WorkspaceFingerprint = null,
        string? NonTestFingerprint = null);
    private bool testChanges;
    private string? loadedVersion;
    private string? nonTestFingerprint;
    private Dictionary<string, Outcome>? priorTestBaseline;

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
        return new OutcomeCache(path, manifest, root, project, testProject, execution)
        {
            testChanges = options.TestChanges && !Workspace.Contains(Path.GetDirectoryName(testProject)!, project)
                && !Workspace.Contains(Path.GetDirectoryName(project)!, testProject)
        };
    }

    public async Task LoadAsync(string snapshot, string baselineRoot, string baselineProject, string baselineProduction, string? productionAssembly, string? selectedAssembly, TimeSpan timeout,
        CancellationToken cancellation, CacheAttribution? captured = null, Action<string>? log = null,
        Action<long, long>? deferredHashTiming = null, string? testFramework = null, bool evaluatedProject = false, IEnumerable<string>? productionSources = null)
    {
        try
        {
            var data = ReadCache();
            loadedVersion = VersionOf(data);
            var entry = ReadEntry(data);
            var testDirectory = Path.GetDirectoryName(baselineProject)!;
            if (testChanges && productionSources?.Any(source => Workspace.Contains(testDirectory, source)) == true)
                testChanges = false;
            var manifestData = File.ReadAllBytes(manifestPath);
            var manifest = JsonSerializer.Deserialize<InputManifest>(manifestData, JsonSerializerOptions.Web);
            if (manifest is not { Complete: true, ExternalInputs: not null } ||
                manifest.ExternalInputs.Any(string.IsNullOrWhiteSpace))
                return;

            var queryStarted = Stopwatch.GetTimestamp();
            var attribution = captured ?? await EvaluateAttributionAsync(baselineProject, testFramework, timeout, cancellation);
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
            dependencies = [manifestPath,
                typeof(OutcomeCache).Assembly.Location, Path.Combine(AppContext.BaseDirectory, binary),
                Path.Combine(install.FullName, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"),
                Path.Combine(install.FullName, "host"), Path.Combine(install.FullName, "shared"),
                Path.Combine(install.FullName, "packs"), Directory.GetParent(sdkPath)!.FullName,
                .. manifest.ExternalInputs.Select(input => Path.GetFullPath(input, Path.GetDirectoryName(manifestPath)!)),
                .. Packages(restore.RootElement, baselineRoot, baselineProduction)];
            var hashStarted = Stopwatch.GetTimestamp();
            using var nonTest = testChanges ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            var current = deferredHashTiming is null
                ? Fingerprint(snapshot, cancellation, nonTest: nonTest)
                : await Task.Run(() =>
                {
                    var started = Stopwatch.GetTimestamp();
                    try
                    {
                        return Fingerprint(snapshot, cancellation, nonTest: nonTest);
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
            nonTestFingerprint = nonTest is null ? null : Convert.ToHexString(nonTest.GetHashAndReset());
            fingerprint = current;
            snapshotRoot = snapshot;
            if (entry is not null)
            {
                if (entry.Fingerprint == fingerprint)
                {
                    // Deferred hashing can supply comparison evidence, never reuse.
                    if (deferredHashTiming is null)
                        previous = entry;
                }
                else if (nonTestFingerprint is not null && entry.NonTestFingerprint == nonTestFingerprint)
                    priorTestBaseline = entry.Outcomes;
            }
            if (captured is not null && !evaluatedProject)
                log?.Invoke("Captured cache attribution used.");
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return;
        }
    }

    public bool CanDeferMiss(string snapshot, CancellationToken cancellation)
    {
        try
        {
            workspaceFingerprint = Fingerprint(snapshot, cancellation, workspaceOnly: true);
            return ReadEntry(ReadCache()) switch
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

    private byte[]? ReadCache()
    {
        try { return File.ReadAllBytes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static string? VersionOf(byte[]? data) =>
        data is null ? null : Convert.ToHexString(SHA256.HashData(data));

    private static Entry? ReadEntry(byte[]? data)
    {
        try
        {
            if (data is null || data.Length <= 32 || !SHA256.HashData(data.AsSpan(32)).AsSpan().SequenceEqual(data.AsSpan(0, 32)))
                return null;
            var entry = JsonSerializer.Deserialize<Entry>(data.AsSpan(32));
            return entry?.Outcomes is { } outcomes && outcomes.Values.All(IsReusable) ? entry : null;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return null;
        }
    }

    internal static async Task<CacheAttribution?> TryEvaluateAttributionAsync(string project, string? framework,
        TimeSpan timeout, CancellationToken cancellation)
    {
        try
        {
            return await EvaluateAttributionAsync(project, framework, timeout, cancellation);
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return null;
        }
    }

    private static async Task<CacheAttribution?> EvaluateAttributionAsync(string project, string? framework, TimeSpan timeout,
        CancellationToken cancellation)
    {
        string[] arguments = ["msbuild", project, "-nologo", "-getProperty:MSBuildSDKsPath",
            "-getProperty:ProjectAssetsFile", "-getProperty:TargetPath"];
        if (framework is not null)
            arguments = [.. arguments, $"-property:TargetFramework={framework}"];
        var sdk = await DotnetProcess.RunAsync(Path.GetDirectoryName(project)!, timeout, cancellation, arguments);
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

    public RunReport Complete(RunReport report, CancellationToken cancellation, bool publish)
    {
        if (fingerprint is null || report.Baseline.Outcome != Outcome.Passed || report.Error is not null ||
            recorded.Count == 0 || report.Mutants.Count(mutant => mutant.Outcome != Outcome.Ignored) != recorded.Count)
            return report;

        try
        {
            if (previous is not null && (!testChanges || previous.NonTestFingerprint == nonTestFingerprint) &&
                previous.Outcomes.Count == recorded.Count &&
                recorded.All(row => previous.Outcomes.TryGetValue(row.Key, out var outcome) && outcome == row.Value))
                return report;
            if (!revalidated && Fingerprint(snapshotRoot!, cancellation) != fingerprint)
                return report;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            // Without a verified input graph neither reuse nor filtering is safe.
            return report;
        }

        var filtered = FilterTestChanges(report, priorTestBaseline);
        if (publish)
        {
            try { Publish(fingerprint, cancellation); }
            catch (Exception ex) when (Unavailable(ex))
            {
                // Publication is optional, including when another writer owns the lock.
            }
        }
        return filtered;
    }

    private void Publish(string currentFingerprint, CancellationToken cancellation)
    {
        // Keep the lock file stable across atomic replacements. A slower writer
        // must not replace a different baseline published since it loaded.
        using var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (VersionOf(ReadCache()) != loadedVersion)
            return;
        var payload = JsonSerializer.SerializeToUtf8Bytes(new Entry(currentFingerprint, recorded, workspaceFingerprint, nonTestFingerprint));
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

    internal static RunReport FilterTestChanges(RunReport report, Dictionary<string, Outcome>? prior)
    {
        if (prior is null || prior.Count != report.Mutants.Count(m => m.Outcome != Outcome.Ignored) ||
            report.Mutants.Any(m => m.Outcome != Outcome.Ignored && !prior.ContainsKey(m.Id)))
            return report;

        // Only project the incremental report. The cache keeps the actual full-suite outcome.
        return report with { Mutants = report.Mutants.Select(m =>
            m.Outcome == Outcome.NoCoverage && prior[m.Id] == Outcome.NoCoverage
                ? m with { RawOutcome = m.Outcome, RawDetails = m.Details, Outcome = Outcome.Ignored,
                    Details = "Removed by since filter" }
                : m).ToArray() };
    }

    internal string Fingerprint(string snapshot, CancellationToken cancellation, bool workspaceOnly = false,
        IncrementalHash? nonTest = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var testDirectory = Path.GetFullPath(Path.GetRelativePath(root, Path.GetDirectoryName(testProject)!), snapshot);
        void Add(string value)
        {
            var bytes = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value));
            hash.AppendData(bytes);
            nonTest?.AppendData(bytes);
        }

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
            var digest = FileDigest(file);
            hash.AppendData(digest);
            // Retain names, modes, links and the rest of the input graph. Only
            // contents of existing C# files under the test project may vary.
            if (nonTest is not null && !(target is null && file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                Workspace.Contains(testDirectory, file)))
                nonTest.AppendData(digest);
        }

        Add("rmut-outcomes-v2");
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

    private static bool IsReusable(Outcome outcome) => outcome is Outcome.Passed or Outcome.TestFailed or Outcome.NoCoverage;

    private static bool Unavailable(Exception exception) => exception is IOException or UnauthorizedAccessException or
        JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or Win32Exception;
}
