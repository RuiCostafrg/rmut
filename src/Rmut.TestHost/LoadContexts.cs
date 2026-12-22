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
        name is "testhost" or "testcentric.engine.metadata" or "Microsoft.ApplicationInsights";

    /// <summary>Project code in this context would keep its static state from one mutant to the next.</summary>
    public string? FindStray() =>
        Assemblies.Where(assembly => !assembly.IsDynamic).Select(assembly => assembly.GetName().Name!)
            .FirstOrDefault(name => !IsFramework(name) && !IsToolOnly(name));

    protected override Assembly? Load(AssemblyName name) =>
        !IsHostOwned(name.Name!) && (IsFramework(name.Name!) || IsToolOnly(name.Name!)) &&
        resolver.ResolveAssemblyToPath(name) is { } path ? LoadFromAssemblyPath(path) : null;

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
