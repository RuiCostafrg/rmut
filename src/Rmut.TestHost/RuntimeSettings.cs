using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rmut.TestHost;

/// <summary>
/// The test project's own runtime configuration, which selects its framework, garbage collector and switches. It only adds
/// that .NET compiles code without profiling it first: every mutant is loaded as new code, so a profile rarely pays off.
/// When asked, it also sets the minimum of the thread pool.
/// A setting that the project makes itself stays. An environment variable would also reach the processes that tests start.
/// </summary>
internal sealed class RuntimeSettings : IDisposable
{
    private const string Profiling = "System.Runtime.TieredPGO";
    private const string ThreadPool = "System.Threading.ThreadPool.";
    private readonly DirectoryInfo? directory;

    public string Path { get; }

    private RuntimeSettings(string path, DirectoryInfo? directory)
    {
        Path = path;
        this.directory = directory;
    }

    public static RuntimeSettings Create(string testAssembly, int? minimumThreads = null)
    {
        var original = System.IO.Path.ChangeExtension(testAssembly, ".runtimeconfig.json");
        // Older projects list the directories of their packages in a second file that .NET finds next to the first one.
        var development = System.IO.Path.ChangeExtension(testAssembly, ".runtimeconfig.dev.json");
        if (minimumThreads is null && File.Exists(development))
            return new RuntimeSettings(original, null);
        DirectoryInfo? directory = null;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(original)) is not JsonObject root || root["runtimeOptions"] is not JsonObject options)
                return new RuntimeSettings(original, null);
            if (options["configProperties"] is not JsonObject properties)
                options["configProperties"] = properties = [];
            var changed = properties.TryAdd(Profiling, false);
            if (minimumThreads is { } minimum && !properties.Any(property => property.Key.StartsWith(ThreadPool, StringComparison.OrdinalIgnoreCase)))
                changed = properties.TryAdd(ThreadPool + "MinThreads", minimum);
            if (!changed)
                return new RuntimeSettings(original, null);

            directory = Directory.CreateTempSubdirectory("rmut-runtime-");
            var path = System.IO.Path.Combine(directory.FullName, System.IO.Path.GetFileName(original));
            File.WriteAllText(path, root.ToJsonString());
            if (File.Exists(development))
                File.Copy(development, System.IO.Path.Combine(directory.FullName, System.IO.Path.GetFileName(development)));
            return new RuntimeSettings(path, directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            directory?.Delete(recursive: true);
            return new RuntimeSettings(original, null);
        }
    }

    public void Dispose() => directory?.Delete(recursive: true);
}
