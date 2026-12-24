using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

namespace Rmut.TestHost;

/// <summary>
/// Holds the test framework and its adapter for the life of the process. Reloading them for every mutant
/// costs most of the time that a warm process saves.
/// </summary>
internal sealed class FrameworkContext(string testAssembly) : AssemblyLoadContext("rmut-framework")
{
    private readonly TestDirectory directory = new(testAssembly);
    private readonly ConcurrentDictionary<string, bool> helpers = [];

    // Use whole names where possible. A project may well be called MSTestSamples or xunit.extensions.
    public static bool IsFramework(string name) =>
        name is "MSTest.TestFramework" or "MSTest.TestFramework.Extensions" or "MSTest.TestAdapter" or
            "MSTestAdapter.PlatformServices" or "MSTestAdapter.PlatformServices.Interface" or
            "xunit.abstractions" or "xunit.assert" or "xunit.core" or "xunit.execution.dotnet" or
            "nunit.framework" or "nunit.framework.legacy" ||
        name.StartsWith("xunit.runner.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Microsoft.VisualStudio.TestPlatform.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Microsoft.TestPlatform.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Microsoft.Testing.", StringComparison.OrdinalIgnoreCase);

    // The adapter and this host must agree on the VSTest types, so those come from the host.
    private static bool IsHostOwned(string name) =>
        name is "Microsoft.VisualStudio.TestPlatform.ObjectModel" or "Microsoft.TestPlatform.CoreUtilities" or
            "Microsoft.TestPlatform.PlatformAbstractions";

    /// <summary>
    /// Whether an adapter may load its own copy of an assembly. That is safe for a package that only the adapter
    /// calls. A package that uses the test framework may be an extension whose state belongs to the tests.
    /// </summary>
    private bool IsHelper(string name) => helpers.GetOrAdd(name, _ =>
        name.EndsWith("testadapter", StringComparison.OrdinalIgnoreCase) ||
        directory.IsPackage(name) && directory.Find(new AssemblyName(name)) is { } path &&
        !ProjectScan.References(path).Any(IsFramework));

    /// <summary>Project code in this context would keep its static state from one mutant to the next.</summary>
    public string? FindStray() =>
        Assemblies.Where(assembly => !assembly.IsDynamic).Select(assembly => assembly.GetName().Name!)
            .FirstOrDefault(name => !IsFramework(name) && !IsHelper(name));

    protected override Assembly? Load(AssemblyName name) =>
        !IsHostOwned(name.Name!) && (IsFramework(name.Name!) || IsHelper(name.Name!)) &&
        directory.Find(name) is { } path ? LoadFromAssemblyPath(path) : null;

    protected override nint LoadUnmanagedDll(string name) =>
        directory.FindNative(name) is { } path ? LoadUnmanagedDllFromPath(path) : 0;
}

/// <summary>Holds everything else a mutant loads, so that all of its static state disappears with it.</summary>
internal sealed class MutantContext(string testAssembly, FrameworkContext framework, Func<string, string?> scan)
    : AssemblyLoadContext("rmut-mutant", isCollectible: true)
{
    private readonly TestDirectory directory = new(testAssembly);

    protected override Assembly? Load(AssemblyName name)
    {
        try
        {
            return Resolve(name);
        }
        catch (Exception ex)
        {
            // The test that needed this assembly now fails because of the host, not because of the mutant.
            Unsafe = $"The host could not load {name.Name}: {ex.Message}";
            throw;
        }
    }

    private Assembly? Resolve(AssemblyName name)
    {
        if (FrameworkContext.IsFramework(name.Name!))
            return framework.LoadFromAssemblyName(name);
        // The C# binder behind "dynamic" remembers every type it meets. Give each mutant a binder of its own.
        if (name.Name == "Microsoft.CSharp" && TestDirectory.FindPlatform(name.Name) is { } binder)
            return LoadFromAssemblyPath(binder);
        if (directory.Find(name) is not { } path)
            return null;
        // PROTOTYPE: use the emitted production assembly of the selected mutant.
        if (name.Name == "Ardalis.SmartEnum" && Environment.GetEnvironmentVariable("RMUT_M") is { Length: > 0 } id && Environment.GetEnvironmentVariable("RMUT_DLLS") is { } dlls)
        {
            path = Path.Combine(dlls, id + ".dll");
            while (!File.Exists(path)) Thread.Sleep(5);
        }
        // Many projects ship unsafe code that no test reaches, so judge only what a run loads.
        if (scan(path) is { } reason)
            Unsafe = reason;
        return LoadFromAssemblyPath(path);
    }

    /// <summary>Why this run may have changed the process in a way the host cannot see.</summary>
    public string? Unsafe { get; private set; }

    // .NET asks this when a run first calls into a native library, whose state no load context can isolate.
    protected override nint LoadUnmanagedDll(string name)
    {
        Unsafe = $"The run called native code in {name}.";
        return directory.FindNative(name) is { } path ? LoadUnmanagedDllFromPath(path) : 0;
    }
}

/// <summary>Finds a test project's assemblies where testhost would.</summary>
internal sealed class TestDirectory(string testAssembly)
{
    private readonly AssemblyDependencyResolver resolver = new(testAssembly);
    private readonly string directory = Path.GetDirectoryName(testAssembly)!;
    private readonly Lazy<HashSet<string>> packages = new(() => ReadPackages(Path.ChangeExtension(testAssembly, ".deps.json")));

    public string? Find(AssemblyName name)
    {
        if (resolver.ResolveAssemblyToPath(name) is { } path)
            return path;
        // Older packages copy files next to the tests without listing them as dependencies.
        // Assemblies that belong to .NET itself must still come from the runtime.
        var beside = Path.Combine(directory, name.CultureName ?? "", $"{name.Name}.dll");
        return File.Exists(beside) && !Platform.ContainsKey(name.Name!) ? beside : null;
    }

    /// <summary>Whether the project's dependency file says that an assembly comes from a package.</summary>
    public bool IsPackage(string name) => packages.Value.Contains(name);

    public string? FindNative(string name) => resolver.ResolveUnmanagedDllToPath(name);

    public static string? FindPlatform(string name) => Platform.GetValueOrDefault(name);

    private static readonly Dictionary<string, string> Platform =
        ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            // The runtime uses the first file when its list repeats a name.
            .DistinctBy(path => Path.GetFileNameWithoutExtension(path))
            .ToDictionary(path => Path.GetFileNameWithoutExtension(path));

    private static HashSet<string> ReadPackages(string dependencyFile)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(dependencyFile));
        var libraries = document.RootElement.GetProperty("libraries");
        return
        [
            .. from target in document.RootElement.GetProperty("targets").EnumerateObject()
               from library in target.Value.EnumerateObject()
               where library.Value.TryGetProperty("runtime", out _) &&
                   libraries.GetProperty(library.Name).GetProperty("type").GetString() == "package"
               from file in library.Value.GetProperty("runtime").EnumerateObject()
               select Path.GetFileNameWithoutExtension(file.Name)
        ];
    }
}
