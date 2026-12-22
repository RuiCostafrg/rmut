using System.Reflection;
using System.Runtime.Loader;

namespace Rmut.TestHost;

/// <summary>
/// Holds the test framework and its adapter for the life of the process. Reloading them for every mutant
/// costs most of the time that a warm process saves.
/// </summary>
internal sealed class FrameworkContext(string testAssembly) : AssemblyLoadContext("rmut-framework")
{
    private readonly AssemblyDependencyResolver resolver = new(testAssembly);

    public static bool IsFramework(string name) =>
        name is "xunit.abstractions" or "xunit.assert" or "xunit.core" or "xunit.execution.dotnet" or
            "nunit.framework" or "nunit.framework.legacy" ||
        name.StartsWith("xunit.runner.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Microsoft.VisualStudio.TestPlatform.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Microsoft.TestPlatform.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Microsoft.Testing.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("MSTest", StringComparison.OrdinalIgnoreCase);

    // The adapter and this host must agree on the VSTest types, so those come from the host.
    private static bool IsHostOwned(string name) =>
        name is "Microsoft.VisualStudio.TestPlatform.ObjectModel" or "Microsoft.TestPlatform.CoreUtilities" or
            "Microsoft.TestPlatform.PlatformAbstractions";

    protected override Assembly? Load(AssemblyName name) =>
        !IsHostOwned(name.Name!) && resolver.ResolveAssemblyToPath(name) is { } path ? LoadFromAssemblyPath(path) : null;

    protected override nint LoadUnmanagedDll(string name) =>
        resolver.ResolveUnmanagedDllToPath(name) is { } path ? LoadUnmanagedDllFromPath(path) : 0;
}

/// <summary>Holds everything else a mutant loads, so that all of its static state disappears with it.</summary>
internal sealed class MutantContext(string testAssembly, FrameworkContext framework)
    : AssemblyLoadContext("rmut-mutant", isCollectible: true)
{
    private readonly AssemblyDependencyResolver resolver = new(testAssembly);

    protected override Assembly? Load(AssemblyName name)
    {
        if (FrameworkContext.IsFramework(name.Name!))
            return framework.LoadFromAssemblyName(name);
        return resolver.ResolveAssemblyToPath(name) is { } path ? LoadFromAssemblyPath(path) : null;
    }

    protected override nint LoadUnmanagedDll(string name) =>
        resolver.ResolveUnmanagedDllToPath(name) is { } path ? LoadUnmanagedDllFromPath(path) : 0;
}
