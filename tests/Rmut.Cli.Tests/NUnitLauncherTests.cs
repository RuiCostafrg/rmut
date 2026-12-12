using System.Xml.Linq;
using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class NUnitLauncherTests
{
    private static readonly ExecutedTest[] Control =
    [
        new(Guid.NewGuid(), "Adds(3,4)", null, "Sample.Math.Adds(3,4)"),
        new(Guid.NewGuid(), "Adds(4,3)", null, "Sample.Math.Adds(4,3)")
    ];

    private const string FailedSuite = """
        <test-suite type="Assembly" result="Failed" site="Child" total="2" passed="1" failed="1">
          <test-case fullname="Sample.Math.Adds(4,3)" result="Passed" />
          <test-case fullname="Sample.Math.Adds(3,4)" result="Failed"><failure><message>wrong sum</message></failure></test-case>
        </test-suite>
        """;

    [Fact]
    public void RequiresEveryProjectCaseIncludingParameters()
    {
        var result = NUnitLauncher.Validate(XElement.Parse(FailedSuite), Control);
        Assert.Equal(Outcome.TestFailed, result?.Outcome);
        Assert.Contains("wrong sum", result?.Details);
        Assert.Null(NUnitLauncher.Validate(XElement.Parse(FailedSuite), [Control[0], Control[0]]));
        Assert.Null(NUnitLauncher.Validate(XElement.Parse(FailedSuite), [Control[0]]));
        Assert.Null(NUnitLauncher.Validate(XElement.Parse(FailedSuite), [Control[0], Control[1] with { NUnitName = null }]));
    }

    [Theory]
    [InlineData("Adds(4,3)", "Adds(3,4)")]
    [InlineData("Sample.Math", "Other.Math")]
    [InlineData("Passed", "Skipped")]
    [InlineData("Child", "SetUp")]
    [InlineData("total=\"2\"", "total=\"2\" skipped=\"1\"")]
    [InlineData("failed=\"1\"", "failed=\"0\"")]
    [InlineData("result=\"Failed\"><failure>", "result=\"Failed\" site=\"TearDown\"><failure>")]
    public void RejectsMismatchedOrIncompleteResults(string from, string to)
    {
        Assert.Null(NUnitLauncher.Validate(XElement.Parse(FailedSuite.Replace(from, to)), Control));
    }
}
