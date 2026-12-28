using Xunit;

namespace Rmut.Cli.Tests;

public sealed class CacheInputsTests
{
    [Theory]
    [InlineData("PATH")]
    [InlineData("Path")]
    [InlineData("HOME")]
    [InlineData("DOTNET_ROOT")]
    [InlineData("dotnet_root")]
    [InlineData("MSBuildSDKsPath")]
    [InlineData("NUGET_PACKAGES")]
    [InlineData("RMUT_ANYTHING")]
    [InlineData("LD_PRELOAD")]
    [InlineData("Configuration")]
    [InlineData("DirectoryBuildPropsPath")]
    [InlineData("RunAnalyzers")]
    public async Task AVariableThatCanChangeTheBuildStopsTheRun(string name)
    {
        var message = await RunWithAsync($$"""{ "complete": true, "externalInputs": [], "ignoredVariables": ["GITHUB_RUN_ID", "{{name}}"] }""");
        Assert.EndsWith($"\"ignoredVariables\" has {name}, which can change the build or the tests. Rmut never ignores it.", message);
    }

    [Theory]
    [InlineData("""["GITHUB_*"]""", "exact name")]
    [InlineData("""[""]""", "exact name")]
    [InlineData("""["A=1"]""", "exact name")]
    [InlineData("""["A B"]""", "exact name")]
    [InlineData("""[1]""", "array of names")]
    [InlineData("""[null]""", "array of names")]
    [InlineData("\"GITHUB_RUN_ID\"", "array of names")]
    [InlineData("null", "array of names")]
    public async Task AFieldThatIsNoListOfExactNamesStopsTheRun(string field, string message) =>
        Assert.Contains(message, await RunWithAsync($$"""{ "complete": true, "externalInputs": [], "ignoredVariables": {{field}} }"""));

    /// <summary>Every option that reads the manifest must refuse it, before anything is built.</summary>
    private static async Task<string> RunWithAsync(string manifest)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, manifest);
            var options = new RunOptions("missing.csproj", "missing.csproj", null);
            RunOptions[] users = [options with { RunRecord = new("record", path) }, options with { OutcomeCache = new("cache", path) },
                options with { ProjectArtifacts = new("artifacts", path) }];
            var messages = new List<string>();
            foreach (var user in users)
                messages.Add((await Assert.ThrowsAsync<IOException>(() => NativeRunner.RunAsync(user, TimeSpan.FromMinutes(1), _ => { }, default))).Message);
            Assert.StartsWith(path, messages[0]);
            return Assert.Single(messages.Distinct());
        }
        finally
        {
            File.Delete(path);
        }
    }
}
