using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class XunitLauncherTests
{
    [Fact]
    public void FullSuiteRequiresEveryTheoryRowAndItsOriginalMethod()
    {
        ExecutedTest a = new(Guid.NewGuid(), "T.A(1)", "T.A");
        ExecutedTest b = new(Guid.NewGuid(), "T.A(2)", "T.A");
        const string valid = """{"T.A(1)":"T.A","T.A(2)":"T.A"}""";
        Assert.True(XunitLauncher.MatchesFullSuite(valid, [b, a]));
        Assert.False(XunitLauncher.MatchesFullSuite(valid, [a, a]));
        Assert.False(XunitLauncher.MatchesFullSuite(valid, [a]));
        Assert.False(XunitLauncher.MatchesFullSuite(valid, [a, b with { FilterName = "T.B" }]));
        Assert.False(XunitLauncher.MatchesFullSuite(valid.Replace("(2)", "(1)"), [a, b]));
        Assert.False(XunitLauncher.MatchesFullSuite("{}", []));
    }

    [Fact]
    public void RequiresExplicitAttributedTwoWorkerExecution()
    {
        string[] basic = ["run", "--project", "P.csproj", "--test-project", "T.csproj",
            "--execution", "switched", "--switched-test-assembly", "bin/Tests.dll",
            "--operators", "all", "--mutate-file", "Code.cs", "--switched-assembly-launch", "xunit"];
        Assert.False(RunOptions.TryParse([.. basic, "--coverage", "attributed"], out _));
        string[] parallel = [.. basic, "--switched-workers", "2", "--switched-tests-isolated", "true"];
        Assert.False(RunOptions.TryParse(parallel, out _));
        Assert.True(RunOptions.TryParse([.. parallel, "--coverage", "attributed"], out var options));
        Assert.True(options.XunitFrameworkLaunch && options.DirectAssemblyLaunch);
    }

    private const string SerialSettings = """
        {"maxParallelThreads":1,"parallelizeAssembly":false,"parallelizeTestCollections":false,
         "preEnumerateTheories":false,"shadowCopy":false}
        """;

    [Theory]
    [InlineData("parallelizeAssembly")]
    [InlineData("parallelizeTestCollections")]
    [InlineData("preEnumerateTheories")]
    [InlineData("shadowCopy")]
    public void RejectsEachUnsupportedRunnerSettingIndependently(string setting)
    {
        var settings = System.Text.Json.Nodes.JsonNode.Parse(SerialSettings)!.AsObject();
        Assert.False(settings[setting]!.GetValue<bool>());
        settings[setting] = true;
        Assert.False(XunitLauncher.SupportsSettings(settings.ToJsonString()));
    }

    [Fact]
    public void RejectsUnsupportedRunnerSettings()
    {
        Assert.True(XunitLauncher.SupportsSettings(SerialSettings));
        Assert.False(XunitLauncher.SupportsSettings(SerialSettings.Replace("1", "2")));
        Assert.False(XunitLauncher.SupportsSettings(SerialSettings.Replace("}", ",\"methodDisplay\":\"method\"}")));
        Assert.False(XunitLauncher.SupportsSettings("{}"));
    }

    [Fact]
    public void OnlyExactUnambiguousTestResultsCanWitnessAKill()
    {
        ExecutedTest a = new(Guid.NewGuid(), "T.A", "T.A");
        ExecutedTest b = new(Guid.NewGuid(), "T.B", "T.B");
        const string valid = """{"T.B":false,"T.A":true}""";
        Assert.Equal(b, Assert.Single(XunitLauncher.Failures(valid, [a, b])!));
        Assert.Empty(XunitLauncher.Failures(valid.Replace("false", "true"), [a, b])!);
        Assert.Null(XunitLauncher.Failures(valid, [a, a]));
        Assert.Null(XunitLauncher.Failures(valid, [a, b with { FilterName = null }]));
        Assert.Null(XunitLauncher.Failures(valid.Replace("T.B", "T.A"), [a, b]));
        Assert.Null(XunitLauncher.Failures(valid.Replace("false", "null"), [a, b]));
        Assert.Null(XunitLauncher.Failures(valid, [a]));
        Assert.Null(XunitLauncher.Failures("{}", [a, b]));
    }
}
