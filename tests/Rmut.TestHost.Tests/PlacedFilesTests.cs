using Xunit;

namespace Rmut.TestHost.Tests;

public sealed class PlacedFilesTests
{
    private static readonly string TestAssembly = WarmTestHostTests.FixtureAssembly("XunitTests");
    private static readonly string Output = Path.GetDirectoryName(TestAssembly)!;
    private static readonly Dictionary<string, string> NoVariables = [];

    [Fact]
    public async Task RunsWithTheFilesThatWerePutInPlace()
    {
        await using var host = CreateHost();
        var original = new Dictionary<string, string> { ["Subject.dll"] = Path.Combine(Output, "Subject.dll") };

        // This assembly has none of the project's types, so every test that needs one fails.
        var replaced = await host.RunAsync(NoVariables, files: new Dictionary<string, string> { ["Subject.dll"] = Path.Combine(Output, "xunit.abstractions.dll") });
        var restored = await host.RunAsync(NoVariables, files: original);

        Assert.NotEqual(WarmOutcome.Passed, replaced.Outcome);
        Assert.True(restored.Outcome == WarmOutcome.Passed, restored.Detail);
        Assert.Null(restored.Retired);
    }

    [Fact]
    public async Task RefusesARunThatLoadedAnotherAssemblyOfThatName()
    {
        await using var host = CreateHost();

        // The tests load the file next to them, and this one only has its name.
        var result = await host.RunAsync(NoVariables, files: new Dictionary<string, string>
        {
            [Path.Combine("runtimes", "Subject.dll")] = Path.Combine(Output, "xunit.abstractions.dll")
        });

        Assert.Equal(WarmOutcome.Unknown, result.Outcome);
        Assert.Equal("The run loaded another Subject than the one put in place.", result.Retired);
    }

    [Fact]
    public async Task RefusesARunWhoseFilesCannotBeReplaced()
    {
        await using var host = CreateHost();

        var result = await host.RunAsync(NoVariables, files: new Dictionary<string, string> { ["Subject.dll"] = Path.Combine(Output, "missing.dll") });

        Assert.Equal(WarmOutcome.Unknown, result.Outcome);
        Assert.StartsWith("The files could not be replaced: ", result.Retired);
        Assert.Equal(WarmOutcome.Passed, (await host.RunAsync(NoVariables)).Outcome);
        Assert.Equal(2, host.Starts);
    }

    private static WarmTestHost CreateHost() => new(_ =>
    {
        var workspace = WorkspaceCopy.Create(Output, TestAssembly);
        Directory.CreateDirectory(Path.Combine(workspace.Root, "runtimes"));
        return workspace;
    }, TimeSpan.FromMinutes(1));
}
