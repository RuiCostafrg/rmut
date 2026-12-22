using System.Reflection;
using System.Runtime.Loader;

namespace Rmut.TestHost;

/// <summary>
/// Holds the test framework and its adapter for the life of the process. Reloading them for every mutant
/// costs most of the time that a warm process saves.
/// </summary>
internal sealed class FrameworkContext(string testAssembly) : AssemblyLoadContext("rmut-framework")
{
    private readonly TestDirectory directory = new(testAssembly);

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

    // Tools that adapters and engines use on their own behalf. Tests do not call them.
    public static bool IsToolOnly(string name) =>
        name.EndsWith("testadapter", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("nunit.engine", StringComparison.OrdinalIgnoreCase) ||
        name is "testhost" or "testcentric.engine.metadata" or "Microsoft.ApplicationInsights" or
            // Old xUnit runners read the dependency list with these. A project that uses them gets its own copy.
            "Microsoft.Extensions.DependencyModel" or "Microsoft.DotNet.PlatformAbstractions";

    /// <summary>Project code in this context would keep its static state from one mutant to the next.</summary>
    public string? FindStray() =>
        Assemblies.Where(assembly => !assembly.IsDynamic).Select(assembly => assembly.GetName().Name!)
            .FirstOrDefault(name => !IsFramework(name) && !IsToolOnly(name));

    protected override Assembly? Load(AssemblyName name) =>
        !IsHostOwned(name.Name!) && (IsFramework(name.Name!) || IsToolOnly(name.Name!)) &&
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
        if (FrameworkContext.IsFramework(name.Name!))
            return framework.LoadFromAssemblyName(name);
        if (directory.Find(name) is not { } path)
            return null;
        // Many projects ship unsafe code that no test reaches, so judge only what a run loads.
        if (scan(path) is { } reason)
            Unsafe = reason;
        return LoadFromAssemblyPath(path);
    }

    /// <summary>Why this run may have changed the process in a way the host cannot see.</summary>
    public string? Unsafe { get; private set; }

    protected override nint LoadUnmanagedDll(string name) =>
        directory.FindNative(name) is { } path ? LoadUnmanagedDllFromPath(path) : 0;
}

/// <summary>Finds a test project's assemblies where testhost would.</summary>
internal sealed class TestDirectory(string testAssembly)
{
    private readonly AssemblyDependencyResolver resolver = new(testAssembly);
    private readonly string directory = Path.GetDirectoryName(testAssembly)!;

    public string? Find(AssemblyName name)
    {
        if (resolver.ResolveAssemblyToPath(name) is { } path)
            return path;
        // Older packages copy files next to the tests without listing them as dependencies.
        // Assemblies that belong to .NET itself must still come from the runtime.
        var beside = Path.Combine(directory, name.CultureName ?? "", $"{name.Name}.dll");
        return File.Exists(beside) && !Platform.Contains(name.Name!) ? beside : null;
    }

    public string? FindNative(string name) => resolver.ResolveUnmanagedDllToPath(name);

    private static readonly HashSet<string> Platform =
        [.. ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator)
            .Select(path => Path.GetFileNameWithoutExtension(path))];
}
