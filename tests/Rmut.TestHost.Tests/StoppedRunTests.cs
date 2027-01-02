using Xunit;

namespace Rmut.TestHost.Tests;

public sealed class StoppedRunTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReusesTheProcessAfterAFailureStopsTheWaitingClasses(bool selected)
    {
        await using var host = CreateHost();
        var tests = selected ? Enumerable.Range(1, 11).Select(number => $"C{number:00}.Works").ToArray() : null;

        for (var round = 0; round < 15; round++)
        {
            var result = await RunAsync(host, "fail", stop: true, tests);
            Assert.True(result is { Outcome: WarmOutcome.Failed, Failed: 1 }, result.ToString());
        }

        AssertClean(await RunAsync(host, "none", stop: false));
        Assert.Equal(1, host.Starts);
    }

    [Fact]
    public async Task KeepsAwayWhatATestDoesAfterTheRunStopped()
    {
        await using var host = CreateHost();

        for (var round = 0; round < 8; round++)
        {
            var result = await RunAsync(host, "late", stop: true);
            Assert.True(result is { Outcome: WarmOutcome.Failed, Failed: 1 }, result.ToString());
            AssertClean(await RunAsync(host, "none", stop: false));
        }
    }

    [Fact]
    public async Task ReusesTheProcessAfterAThreadOutlivesTheRun()
    {
        await using var host = CreateHost();

        // A busy machine can delay the thread beyond the limit of the host, so one process that goes on is enough.
        WarmResult result;
        var round = 0;
        do
        {
            result = await RunAsync(host, "thread", stop: false, ["Late.Works"]);
            Assert.True(result is { Outcome: WarmOutcome.Passed, Passed: 1 }, result.ToString());
        }
        while (result.Retired is not null && ++round < 5);

        Assert.Null(result.Retired);
        var starts = host.Starts;
        // The thread changed the environment after the run.
        AssertClean(await RunAsync(host, "none", stop: false));
        Assert.Equal(starts, host.Starts);
    }

    [Fact]
    public async Task AnUnhandledExceptionOfTheProjectStillEndsTheProcess()
    {
        await using var host = CreateHost();

        var result = await RunAsync(host, "crash", stop: true, ["Crashes.Works"]);

        Assert.Equal(WarmOutcome.Crashed, result.Outcome);
        Assert.Contains("OperationCanceledException", result.Detail);
        AssertClean(await RunAsync(host, "none", stop: false));
        Assert.Equal(2, host.Starts);
    }

    [Fact]
    public async Task TheProcessDoesNotProfileCodeBeforeItCompilesItForGood()
    {
        await using var host = CreateHost();

        AssertClean(await RunAsync(host, "profiled", stop: false));
    }

    [Fact]
    public async Task QuickCompilingStaysOutOfTheEnvironmentOfTheTests()
    {
        await using var host = CreateHost();
        var normal = await RunAsync(host, "none", stop: false);
        AssertClean(normal);
        Assert.InRange(normal.CompileTime, 1, double.MaxValue);
        Assert.InRange(normal.ProcessorTime, 1, double.MaxValue);

        await host.RestartAsync(compilesQuickly: true);

        AssertClean(await RunAsync(host, "compiler", stop: false));
        AssertClean(await RunAsync(host, "quick", stop: false));
        Assert.Equal(2, host.Starts);
    }

    [Fact]
    public async Task IgnoresOnlyTheCancellationOfAWaitingClass()
    {
        Assert.False(StoppedRun.IsWaitingClass(new OperationCanceledException()));
        Assert.False(StoppedRun.IsWaitingClass(await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new SemaphoreSlim(0).WaitAsync(new CancellationTokenSource(10).Token))));
    }

    private static void AssertClean(WarmResult result) =>
        Assert.True(result is { Outcome: WarmOutcome.Passed, Passed: 15 }, result.ToString());

    private static Task<WarmResult> RunAsync(WarmTestHost host, string mutant, bool stop, string[]? tests = null) =>
        host.RunAsync(new Dictionary<string, string> { ["RMUT"] = mutant }, new WarmRun(tests, stop));

    private static WarmTestHost CreateHost()
    {
        // This assembly runs from <repository>/tests/Rmut.TestHost.Tests/bin/<configuration>/net10.0.
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var repository = output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
        var directory = Path.Combine(repository, "fixtures", "WarmHost", "XunitStopTests", "bin", output.Parent.Name, "net10.0");
        return new WarmTestHost(_ => WorkspaceCopy.Create(directory, Path.Combine(directory, "XunitStopTests.dll")), TimeSpan.FromMinutes(1));
    }
}
