using System.Collections;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Reflection.Emit;
using Xunit;

namespace Rmut.TestHost.Tests;

public sealed class FrameworkCachesTests
{
    private static readonly Type Collectible = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("mutant"), AssemblyBuilderAccess.RunAndCollect)
        .DefineDynamicModule("mutant").DefineType("Mutant").CreateType();

    [Fact]
    public void RemovesOnlyTheTypesOfTheProject()
    {
        Assert.True(FrameworkCaches.RemoveCollectible(typeof(Known)));
        Assert.Equal([typeof(string)], Known.Types);
        Assert.Equal(["newline"], Known.Names);

        Assert.True(FrameworkCaches.RemoveCollectible(typeof(Known), "assemblies"));
        Assert.Equal([typeof(Known).Assembly, typeof(object).Assembly], Known.Assemblies);
    }

    [Fact]
    public void ReportsATableOfAnotherVersion()
    {
        Assert.False(FrameworkCaches.RemoveCollectible(null));
        Assert.False(FrameworkCaches.RemoveCollectible(typeof(NoTable)));
        Assert.False(FrameworkCaches.RemoveCollectible(typeof(FixedTable)));
        Assert.False(FrameworkCaches.RemoveCollectible(typeof(Known), "renamed"));
        Assert.False(FrameworkCaches.RemoveCollectible(typeof(NoTable), "assemblies"));
    }

    private static class Known
    {
        private static readonly ConcurrentDictionary<Type, string> types = new() { [typeof(string)] = "", [Collectible] = "" };
        private static readonly Dictionary<char, string> names = new() { ['n'] = "newline" };
        private static readonly Lazy<Assembly[]> assemblies = new([typeof(Known).Assembly, Collectible.Assembly]);

        public static IEnumerable<Type> Types => types.Keys;
        public static IEnumerable<string> Names => names.Values;
        public static Assembly[] Assemblies => assemblies.Value;
    }

    private static class NoTable
    {
        private static readonly List<Type> types = [Collectible];
        private static readonly Assembly[] assemblies = [Collectible.Assembly];
        public static int Count => types.Count + assemblies.Length;
    }

    private static class FixedTable
    {
        private static readonly IDictionary types = new ReadOnlyDictionary<Type, string>(new Dictionary<Type, string> { [Collectible] = "" });
        public static int Count => types.Count;
    }
}
