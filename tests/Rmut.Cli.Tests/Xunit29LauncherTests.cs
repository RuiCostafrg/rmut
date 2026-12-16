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

    [Theory]
    [InlineData("case 1", "case 2")]
    [InlineData("Passed", "NotExecuted")]
    [InlineData("VsTestRunner3", "Other")]
    [InlineData("testId=\"1\"", "testId=\"2\"")]
    public void RejectsUnsupportedControls(string before, string after) =>
        Assert.Null(Xunit29Launcher.Read(XElement.Parse(Trx.Replace(before, after))));
}
