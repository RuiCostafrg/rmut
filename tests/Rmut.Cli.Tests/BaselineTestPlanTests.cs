using Xunit;

namespace Rmut.Cli.Tests;

public sealed class BaselineTestPlanTests
{
    [Theory]
    [InlineData("10.0.404", true)]
    [InlineData("10.0.405", true)]
    [InlineData("10.0.399", false)]
    [InlineData("10.0.500", false)]
    [InlineData("10.0.4", false)]
    [InlineData("10.0.400-preview.1", false)]
    [InlineData("11.0.401", false)]
    public void DirectLaunchAcceptsOnlyTheAuditedFeatureBand(string sdk, bool accepted) =>
        Assert.Equal(accepted, BaselineTestPlan.IsAuditedSdkBand(sdk));
}
