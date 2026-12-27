using System.Text.Json.Nodes;
using Xunit;

namespace Rmut.TestHost.Tests;

public sealed class RuntimeSettingsTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("rmut-runtime-tests-");
    private string TestAssembly => Path.Combine(directory.FullName, "Tests.dll");
    private string Original => Path.Combine(directory.FullName, "Tests.runtimeconfig.json");

    [Fact]
    public void TurnsProfilingOffAndKeepsEverythingElse()
    {
        File.WriteAllText(Original,
            """{ "runtimeOptions": { "tfm": "net10.0", "configProperties": { "System.GC.Server": true, "Own": "value" } } }""");

        string copy;
        using (var settings = RuntimeSettings.Create(TestAssembly))
        {
            copy = settings.Path;
            Assert.NotEqual(directory.FullName, Path.GetDirectoryName(copy));
            var expected = JsonNode.Parse(
                """{ "runtimeOptions": { "tfm": "net10.0", "configProperties": { "System.GC.Server": true, "Own": "value", "System.Runtime.TieredPGO": false } } }""");
            Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(File.ReadAllText(copy))), File.ReadAllText(copy));
        }

        Assert.False(File.Exists(copy));
        Assert.True(File.Exists(Original));
    }

    [Fact]
    public void WorksWithoutPropertiesInTheProject()
    {
        File.WriteAllText(Original, """{ "runtimeOptions": { "tfm": "net10.0" } }""");

        using var settings = RuntimeSettings.Create(TestAssembly);

        Assert.Contains("\"System.Runtime.TieredPGO\":false", File.ReadAllText(settings.Path));
    }

    [Theory]
    [InlineData("""{ "runtimeOptions": { "configProperties": { "System.Runtime.TieredPGO": true } } }""")]
    [InlineData("""{ "runtimeOptions": [] }""")]
    [InlineData("not JSON")]
    [InlineData(null)]
    [InlineData("""{ "runtimeOptions": {} }""", true)]
    public void UsesTheOriginalFileOtherwise(string? content, bool development = false)
    {
        if (content is not null)
            File.WriteAllText(Original, content);
        if (development)
            File.WriteAllText(Path.Combine(directory.FullName, "Tests.runtimeconfig.dev.json"), "{}");

        using (var settings = RuntimeSettings.Create(TestAssembly))
            Assert.Equal(Original, settings.Path);

        Assert.Equal(content is not null, File.Exists(Original));
    }

    [Theory]
    [InlineData("{ }", 3)]
    [InlineData("{ \"System.Runtime.TieredPGO\": true }", 3)]
    [InlineData("{ \"System.Threading.ThreadPool.MinThreads\": 8 }", 8)]
    [InlineData("{ \"System.Threading.ThreadPool.MaxThreads\": 2 }", null)]
    public void SetsTheThreadPoolMinimumUnlessTheProjectConfiguresThePool(string properties, int? expected)
    {
        File.WriteAllText(Original, $$"""{ "runtimeOptions": { "configProperties": {{properties}} } }""");

        using var settings = RuntimeSettings.Create(TestAssembly, 3);

        var used = JsonNode.Parse(File.ReadAllText(settings.Path))!["runtimeOptions"]!["configProperties"]!;
        Assert.Equal(expected, (int?)used["System.Threading.ThreadPool.MinThreads"]);
    }

    [Fact]
    public void KeepsTheFileWithThePackageDirectoriesNextToTheChangedOne()
    {
        File.WriteAllText(Original, "{ \"runtimeOptions\": {} }");
        File.WriteAllText(Path.Combine(directory.FullName, "Tests.runtimeconfig.dev.json"), "packages");

        using var settings = RuntimeSettings.Create(TestAssembly, 3);

        Assert.Contains("MinThreads\":3", File.ReadAllText(settings.Path));
        Assert.Equal("packages", File.ReadAllText(Path.Combine(Path.GetDirectoryName(settings.Path)!, "Tests.runtimeconfig.dev.json")));
    }

    public void Dispose() => directory.Delete(recursive: true);
}
