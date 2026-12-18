using System.Xml.Linq;
using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class Xunit29LauncherTests
{
    private const string Trx = """
        <TestRun xmlns="urn:trx">
          <Results>
            <UnitTestResult testId="1" testName="case 1" outcome="Passed" />
            <UnitTestResult testId="1" testName="case 2" outcome="Passed" />
          </Results>
          <TestDefinitions><UnitTest id="1">
            <TestMethod adapterTypeName="executor://xunit/VsTestRunner3/netcore/" className="Cases" name="Check" />
          </UnitTest></TestDefinitions>
        </TestRun>
        """;

    [Fact]
    public async Task ChangedOrMissingTestInputsInvalidateTheOriginalControl()
    {
        var root = Directory.CreateTempSubdirectory("rmut-xunit-control-");
        try
        {
            var assembly = Path.Combine(root.FullName, "Tests.dll");
            string[] files = ["Tests.dll", "Tests.runtimeconfig.json", "Tests.deps.json",
                "xunit.core.dll", "xunit.execution.dotnet.dll", "xunit.runner.visualstudio.testadapter.dll"];
            foreach (var name in files)
                File.WriteAllText(Path.Combine(root.FullName, name), name);
            Task<string?> Fingerprint() => Xunit29Launcher.TestFingerprintAsync(assembly, default);
            var baseline = await Fingerprint();
            Assert.NotNull(baseline);
            foreach (var name in files)
            {
                var path = Path.Combine(root.FullName, name);
                File.AppendAllText(path, "changed");
                Assert.NotEqual(baseline, await Fingerprint());
                File.Delete(path);
                Assert.Null(await Fingerprint());
                File.WriteAllText(path, name);
            }
            Assert.Equal(baseline, await Fingerprint());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Xunit29Launcher.TestFingerprintAsync(assembly, new CancellationToken(true)));
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public void TheoryRowsMustMatchMethodAndUniqueDisplayName()
    {
        var suite = Assert.IsType<Xunit29Launcher>(Xunit29Launcher.Read(XElement.Parse(Trx)));
        var one = new Xunit29Launcher.Row("case 1", "Cases.Check", true);
        var two = one with { Display = "case 2" };
        Assert.Equal(Outcome.Passed, suite.Validate([two, one])?.Outcome);
        Assert.Equal(Outcome.TestFailed, suite.Validate([one, two with { Passed = false }])?.Outcome);
        Assert.Null(suite.Validate([one]));
        Assert.Null(suite.Validate([one, one]));
        Assert.Null(suite.Validate([one, two with { Method = "Cases.Other" }]));
        Assert.Null(suite.Validate([one, two with { Display = "case 3" }]));
        Assert.False(suite.Matches(Xunit29Launcher.Read(XElement.Parse(Trx.Replace("Check", "Other")))!));
    }

    [Fact]
    public void SeedHashRequiresEveryPassingCaseInAnyOrder()
    {
        var original = Xunit29Launcher.Read(XElement.Parse(Trx))!;
        var one = new Xunit29Launcher.Row("case 1", "Cases.Check", true);
        var two = one with { Display = "case 2" };
        var hash = original.InventoryHash;
        Assert.True(original.Matches(Xunit29Launcher.MatchSeed([two, one], hash)!));
        Assert.Null(Xunit29Launcher.MatchSeed([one], hash));
        Assert.Null(Xunit29Launcher.MatchSeed([one, one], hash));
        Assert.Null(Xunit29Launcher.MatchSeed([one, two with { Passed = false }], hash));
        Assert.Null(Xunit29Launcher.MatchSeed([one, two with { Method = "Cases.Other" }], hash));
        Assert.Null(Xunit29Launcher.MatchSeed([one, two], "stale"));
        Assert.Null(Xunit29Launcher.MatchSeed([], hash));
    }

    [Theory]
    [InlineData("case 1", "case 2")]
    [InlineData("Passed", "NotExecuted")]
    [InlineData("VsTestRunner3", "Other")]
    [InlineData("testId=\"1\"", "testId=\"2\"")]
    public void RejectsUnsupportedControls(string before, string after) =>
        Assert.Null(Xunit29Launcher.Read(XElement.Parse(Trx.Replace(before, after))));
}
