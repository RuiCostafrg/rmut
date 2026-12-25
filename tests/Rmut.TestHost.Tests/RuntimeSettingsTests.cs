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

    public void Dispose() => directory.Delete(recursive: true);
}
