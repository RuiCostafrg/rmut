using System.Collections;
using System.ComponentModel;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.Loader;

namespace Rmut.TestHost;

/// <summary>
/// Empties caches that keep a finished mutant's types in use. The host checks the result by unloading the mutant,
/// so a cache that this class misses costs time and never correctness.
/// </summary>
internal static class FrameworkCaches
{
    private const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static void Clear(Type? type)
    {
        foreach (var field in type?.GetFields(BindingFlags.Static | BindingFlags.NonPublic) ?? [])
        {
            if (typeof(IDictionary).IsAssignableFrom(field.FieldType))
                (field.GetValue(null) as IDictionary)?.Clear();
        }
    }

    /// <summary>
    /// Asks every .NET library to forget what it cached about types, through the hooks that Hot Reload uses
    /// after it changes a type.
    /// </summary>
    public static void ClearPlatform()
    {
        // These have no hook. Remove only the mutants' types, because the tables also describe .NET's own.
        RemoveCollectible(typeof(TypeDescriptor), null, "s_defaultProviderInitialized");
        if (typeof(TypeDescriptor).GetField("s_providerTable", Any)?.GetValue(null) is IDictionary providers)
        {
            foreach (var node in providers.Values.Cast<object>().ToArray())
            {
                if (node.GetType().GetField("Provider", Any)?.GetValue(node) is { } provider)
                    RemoveCollectible(provider.GetType(), provider, "_typeData");
            }
        }

        if (Find("System.ComponentModel.Annotations", "System.ComponentModel.DataAnnotations.ValidationAttributeStore") is { } store)
            RemoveCollectible(store, store.GetProperty("Instance", Any)?.GetValue(null), "_typeStoreItems");

        foreach (var assembly in AssemblyLoadContext.Default.Assemblies)
        {
            foreach (var handler in assembly.GetCustomAttributes<MetadataUpdateHandlerAttribute>())
            {
                handler.HandlerType.GetMethod("ClearCache",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, [typeof(Type[])])?.Invoke(null, [null]);
            }
        }
    }

    private static Type? Find(string assembly, string type) =>
        AssemblyLoadContext.Default.Assemblies.FirstOrDefault(loaded => loaded.GetName().Name == assembly)?.GetType(type);

    private static void RemoveCollectible(Type type, object? instance, string field)
    {
        if (type.GetField(field, Any)?.GetValue(instance) is not IDictionary cache)
            return;
        foreach (var key in cache.Keys.OfType<Type>().Where(key => key.IsCollectible).ToArray())
            cache.Remove(key);
    }
}
