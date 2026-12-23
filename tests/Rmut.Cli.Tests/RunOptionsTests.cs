using Xunit;

namespace Rmut.Cli.Tests;

public sealed class RunOptionsTests
{
    private const string Required = "run --project a.csproj --test-project b.csproj";
    private const string Replay = Required +
        " --execution switched --switched-test-assembly bin/b.dll --switched-compiler private-server-replay";

    [Fact]
    public void DefaultsToFreshExecution()
    {
        Assert.True(RunOptions.TryParse(Required.Split(' '), out var options));
        Assert.Equal(new RunOptions("a.csproj", "b.csproj", null), options);
    }

    [Fact]
    public void ReadsEveryReplayOption()
    {
        Assert.True(RunOptions.TryParse(
            (Replay + " --switched-restore separate --json out.json --outcome-cache c --cache-inputs i").Split(' '), out var options));
        Assert.Equal(new RunOptions("a.csproj", "b.csproj", "out.json", Switched: true, "bin/b.dll",
            new OutcomeCacheOptions("c", "i"), ReplayCompiler: true, SeparateRestore: true), options);

        Assert.True(RunOptions.TryParse((Replay + " --switched-replay-process standalone").Split(' '), out options));
        Assert.True(options is { StandaloneReplay: true, ReplayBeforeBaselineTest: false });
        Assert.True(RunOptions.TryParse((Replay + " --switched-replay-process before-baseline-test").Split(' '), out options));
        Assert.True(options is { StandaloneReplay: false, ReplayBeforeBaselineTest: true });
    }

    [Fact]
    public void ReadsFileAndFrameworkSelection()
    {
        Assert.True(RunOptions.TryParse((Required + " --mutate-file src/A.cs --test-framework net10.0").Split(' '), out var options));
        Assert.Equal(new RunOptions("a.csproj", "b.csproj", null, MutateFile: "src/A.cs", TestFramework: "net10.0"), options);
        Assert.True(RunOptions.TryParse((Replay + " --mutate-file src/A.cs").Split(' '), out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("test --project a.csproj --test-project b.csproj")]
    [InlineData("run --project a.csproj")]
    [InlineData("run --test-project b.csproj")]
    [InlineData(Required + " --json")]
    [InlineData(Required + " --unknown value")]
    [InlineData(Required + " --project c.csproj")]
    [InlineData(Required + " --execution other")]
    [InlineData(Required + " --switched-test-assembly bin/b.dll")]
    [InlineData(Required + " --execution switched --switched-test-assembly bin/b.exe")]
    [InlineData(Required + " --execution switched --switched-test-assembly /b.dll")]
    [InlineData(Required + " --outcome-cache c")]
    [InlineData(Required + " --cache-inputs i")]
    [InlineData(Required + " --switched-compiler other")]
    [InlineData(Required + " --execution switched --switched-compiler private-server-replay")]
    [InlineData(Required + " --switched-restore separate")]
    [InlineData(Required + " --switched-replay-process standalone")]
    [InlineData(Replay + " --switched-restore other")]
    [InlineData(Replay + " --test-framework net10.0")]
    [InlineData(Required + " --outcome-cache c --cache-inputs i --test-framework net10.0")]
    [InlineData(Required + " --test-framework net10.0;Configuration=Release")]
    [InlineData(Replay + " --switched-replay-process other")]
    public void RejectsUnknownIncompleteAndConflictingArguments(string arguments) =>
        Assert.False(RunOptions.TryParse(arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries), out _));
}
