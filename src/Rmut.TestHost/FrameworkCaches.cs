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
    /// Removes the mutants' types from every static table of a class, and keeps all other entries.
    /// Returns false when the class has no such table, or one that this method cannot change.
    /// </summary>
    public static bool RemoveCollectible(Type? type)
    {
        var tables = (type?.GetFields(BindingFlags.Static | BindingFlags.NonPublic) ?? [])
            .Where(field => typeof(IDictionary).IsAssignableFrom(field.FieldType)).ToArray();
        return tables.Length > 0 && Try(() =>
        {
            foreach (var table in tables)
                RemoveCollectible(table.GetValue(null) as IDictionary);
        });
    }

    /// <summary>
    /// Replaces the mutants' assemblies in a list that a framework makes once and never changes.
    /// Returns false when there is no such list.
    /// </summary>
    public static bool RemoveCollectible(Type? type, string field) =>
        type?.GetField(field, Any) is { } list && list.FieldType == typeof(Lazy<Assembly[]>) && Try(() =>
        {
            if (list.GetValue(null) is not Lazy<Assembly[]> { IsValueCreated: true, Value: var assemblies })
                return;
            for (var index = 0; index < assemblies.Length; index++)
            {
                if (assemblies[index].IsCollectible)
                    assemblies[index] = typeof(object).Assembly;
            }
        });

    // A table of an unknown version may refuse a change. The mutant then stays loaded, which retires the process.
    private static bool Try(Action change)
    {
        try
        {
            change();
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or
            MemberAccessException or TypeInitializationException or TargetInvocationException)
        {
            return false;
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

    private static void RemoveCollectible(Type type, object? instance, string field) =>
        RemoveCollectible(type.GetField(field, Any)?.GetValue(instance) as IDictionary);

    private static void RemoveCollectible(IDictionary? cache)
    {
        if (cache is null)
            return;
        foreach (var key in cache.Keys.OfType<Type>().Where(key => key.IsCollectible).ToArray())
            cache.Remove(key);
    }
}
