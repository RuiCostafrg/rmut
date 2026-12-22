using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Loader;

namespace Rmut.TestHost;

/// <summary>
/// Remembers the process-wide state a mutant starts with and puts it back afterwards.
/// Whatever it cannot put back retires the process.
/// </summary>
internal sealed class ProcessState(string root)
{
    private readonly Dictionary<string, string> environment = ReadEnvironment();
    private readonly string directory = Environment.CurrentDirectory;
    private readonly (CultureInfo? Format, CultureInfo? Interface) culture =
        (CultureInfo.DefaultThreadCurrentCulture, CultureInfo.DefaultThreadCurrentUICulture);
    private readonly (int Worker, int Port) minimum = Threads(ThreadPool.GetMinThreads);
    private readonly (int Worker, int Port) maximum = Threads(ThreadPool.GetMaxThreads);
    private readonly TraceListener[] listeners = [.. Trace.Listeners.Cast<TraceListener>()];
    private readonly bool autoFlush = Trace.AutoFlush;
    private readonly HashSet<string> defaultAssemblies = [];
    private readonly Dictionary<string, (long Length, long Written)> files = ReadFiles(root);

    /// <summary>Restores what can be restored, then names the first thing that could not be.</summary>
    public string? Restore()
    {
        RestoreEnvironment();
        CultureInfo.DefaultThreadCurrentCulture = culture.Format;
        CultureInfo.DefaultThreadCurrentUICulture = culture.Interface;
        Environment.ExitCode = 0;
        Trace.AutoFlush = autoFlush;
        if (!ThreadPool.SetMaxThreads(maximum.Worker, maximum.Port) || !ThreadPool.SetMinThreads(minimum.Worker, minimum.Port))
            return "The thread pool limits could not be restored.";
        if (!Trace.Listeners.Cast<TraceListener>().SequenceEqual(listeners))
            return "The trace listeners changed.";

        Console.SetIn(TextReader.Null);
        Console.SetOut(TextWriter.Null);
        Console.SetError(TextWriter.Null);

        try
        {
            Environment.CurrentDirectory = directory;
            return DescribeFileChange();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"The working files could not be checked: {ex.Message}";
        }
    }

    /// <summary>Project code in the default context keeps its static state and has a second identity.</summary>
    public string? FindStrayAssembly()
    {
        foreach (var assembly in AssemblyLoadContext.Default.Assemblies)
        {
            if (assembly.IsDynamic || !defaultAssemblies.Add(assembly.Location))
                continue;
            if (assembly.Location.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return $"{assembly.GetName().Name} was loaded outside the mutant's context.";
        }

        return null;
    }

    private void RestoreEnvironment()
    {
        foreach (var (name, value) in ReadEnvironment())
        {
            if (!environment.TryGetValue(name, out var original))
                Environment.SetEnvironmentVariable(name, null);
            else if (original != value)
                Environment.SetEnvironmentVariable(name, original);
        }

        foreach (var (name, value) in environment)
        {
            if (Environment.GetEnvironmentVariable(name) is null)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    private string? DescribeFileChange()
    {
        var current = ReadFiles(root);
        var changed = current.FirstOrDefault(file => !files.TryGetValue(file.Key, out var before) || before != file.Value).Key ??
            files.Keys.FirstOrDefault(path => !current.ContainsKey(path));
        return changed is null ? null : $"The run changed {Path.GetRelativePath(root, changed)}.";
    }

    private static Dictionary<string, string> ReadEnvironment() =>
        Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => (string?)entry.Value ?? "");

    private static Dictionary<string, (long, long)> ReadFiles(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = 0,
            IgnoreInaccessible = false
        };
        // A directory's own time also changes when an entry is added and removed again, so compare entries only.
        return new DirectoryInfo(root).EnumerateFileSystemInfos("*", options)
            .ToDictionary(entry => entry.FullName,
                entry => entry is FileInfo file ? (file.Length, file.LastWriteTimeUtc.Ticks) : (-1L, 0L));
    }

    private delegate void ReadThreads(out int worker, out int port);

    private static (int, int) Threads(ReadThreads read)
    {
        read(out var worker, out var port);
        return (worker, port);
    }
}
