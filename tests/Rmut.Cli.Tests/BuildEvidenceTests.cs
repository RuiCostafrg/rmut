using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class BuildEvidenceTests
{
    [Fact]
    public void DifferentiatesTimeoutDuringBuildFromTimeoutInTests()
    {
        Assert.Equal("unknown", NativeRunner.BuildEvidence(new(Outcome.TimedOut), false));
        Assert.Equal("compiled", NativeRunner.BuildEvidence(new(Outcome.TimedOut), true));
        Assert.Equal("unknown", NativeRunner.BuildEvidence(new(Outcome.BuildFailed, "error MSB1001: failed"), false));
    }

    [Fact]
    public void RetainsDistinctErrorsForMissingReturnRepairs()
    {
        var result = new RunResult(Outcome.BuildFailed,
            "A.cs(5,2): error CS0177: out\nA.cs(5,2): error CS0161: return\nA.cs(5,2): error CS0177: out");
        Assert.Equal("CS0161,CS0177", NativeRunner.BuildEvidence(result, false));
    }
}
