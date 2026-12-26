using System.Diagnostics;
using System.Xml.Linq;
using Xunit;

namespace Rmut.TestHost.Tests;

public sealed class XunitWarmHostTests() : WarmTestHostTests("XunitTests")
{
    [Theory]
    [InlineData("equal")]
    [InlineData("equal-object")]
    [InlineData("equal-list")]
    [InlineData("equivalent")]
    [InlineData("own-exception", 1)]
    public async Task ReusesTheProcessAfterXunitCachedAProjectType(string mutant, int failed = 0)
    {
        await using var host = CreateHost(TimeSpan.FromMinutes(1));

        for (var round = 0; round < 3; round++)
            Assert.Equal((failed == 0 ? WarmOutcome.Passed : WarmOutcome.Failed, 4 - failed, failed), await RunAsync(host, mutant));

        Assert.Equal(1, host.Starts);
    }
}
public sealed class NUnitWarmHostTests() : NUnitWarmHostTestsBase("NUnitTests");
public sealed class NUnit4WarmHostTests() : NUnitWarmHostTestsBase("NUnit4Tests");
public abstract class NUnitWarmHostTestsBase(string fixture) : WarmTestHostTests(fixture)
{
    [Fact]
    public async Task FindsASelectedTestWithANameOfItsOwn()
    {
        await using var host = CreateHost(TimeSpan.FromMinutes(1));
        var run = new WarmRun(["Tests.A name of its own"]);

        // Building only the named tests misses this one. The host refuses that run, then builds every test.
        Assert.Equal(WarmOutcome.Unknown, (await host.RunAsync(new Dictionary<string, string>(), run)).Outcome);
        var result = await host.RunAsync(new Dictionary<string, string>(), run);

        Assert.Equal((WarmOutcome.Passed, 1), (result.Outcome, result.Passed));
        Assert.Equal(1, host.Starts);
    }
}
public sealed class XunitSelectionTests
{
    [Fact]
    public async Task ReadsOnlyTheClassesOfTheSelectedTests()
    {
        await using var host = CreateHost();
        var all = await RunAsync(host, "none");
        Assert.Equal((WarmOutcome.Passed, 10), (all.Outcome, all.Passed));

        // Reading the data of the other class would end the process.
        var nested = all.Tests.Where(test => test.StartsWith("Outer+Nested.", StringComparison.Ordinal)).ToArray();
        var result = await RunAsync(host, "listed", nested);

        Assert.Equal((WarmOutcome.Passed, 4), (result.Outcome, result.Passed));
        Assert.Equal(nested.Order(), result.Tests.Order());
        Assert.Equal(1, host.Starts);
    }

    [Fact]
    public async Task NamesTheSelectedTestThatFailed()
    {
        await using var host = CreateHost();
        var all = await RunAsync(host, "none");

        var result = await RunAsync(host, "holds", [.. all.Tests]);

        Assert.Equal((WarmOutcome.Failed, 9, 1), (result.Outcome, result.Passed, result.Failed));
        Assert.Equal("Outer+Nested.Holds", result.FailedTest);
        Assert.StartsWith("Outer+Nested.Holds: Assert.False() Failure", result.Detail);
    }

    [Fact]
    public async Task TakesTheDataOfATheoryFromTheMutant()
    {
        await using var host = CreateHost();
        string[] tests = [.. (await RunAsync(host, "none")).Tests.Where(test => test.StartsWith("Outer+Nested.IsSmall", StringComparison.Ordinal))];

        // The test would fail with the value that this mutant removes, and that would be a false kill.
        var result = await RunAsync(host, "removed", tests);

        Assert.Equal((WarmOutcome.Passed, 2, 0), (result.Outcome, result.Passed, result.Failed));
        Assert.Equal(3, (await RunAsync(host, "none", tests)).Passed);
    }

    [Fact]
    public async Task KeepsCollectionFixturesAndTheOrderOfTheProject()
    {
        await using var host = CreateHost();
        var result = await RunAsync(host, "none", ["OrderedTests.A", "OrderedTests.B", "OrderedTests.C"]);

        // Each test checks its own place in the project's order, through a fixture that the collection shares.
        Assert.Equal((WarmOutcome.Passed, 3), (result.Outcome, result.Passed));
    }

    [Fact]
    public async Task FailsATestThatNeedsAnotherClassInItsControl()
    {
        await using var host = CreateHost();
        Assert.Equal(WarmOutcome.Passed, (await RunAsync(host, "none")).Outcome);

        // Rmut runs the selected tests without a mutant first, and leaves out a test that fails there.
        var result = await RunAsync(host, "none", ["NeighborTests.NeedsAnotherClass"]);

        Assert.Equal((WarmOutcome.Failed, "NeighborTests.NeedsAnotherClass"), (result.Outcome, result.FailedTest));
    }

    [Fact]
    public async Task LeavesAProjectWithItsOwnTestFrameworkToTheAdapter()
    {
        await using var host = CreateHost("XunitFrameworkTests");
        Assert.Equal((WarmOutcome.Passed, 1), await CountAsync("none"));

        // The adapter reads the data of every class, which ends the process with this mutant.
        Assert.Equal((WarmOutcome.Crashed, 0), await CountAsync("listed"));

        async Task<(WarmOutcome, int)> CountAsync(string mutant)
        {
            var result = await RunAsync(host, mutant, ["Tests.Holds"]);
            return (result.Outcome, result.Passed);
        }
    }

    [Fact]
    public async Task RefusesARunWhoseFixtureFails()
    {
        await using var host = CreateHost();
        string[] tests = ["FixtureTests.HasAFixture"];

        var result = await RunAsync(host, "dispose", tests);

        Assert.Equal((WarmOutcome.Unknown, "The fixture failed."), (result.Outcome, result.Detail));
        Assert.Equal(WarmOutcome.Passed, (await RunAsync(host, "none", tests)).Outcome);
        Assert.Equal(1, host.Starts);
    }

    [Theory]
    [InlineData("""{ "parallelizeTestCollections": false, "maxParallelThreads": 2 }""", 2)]
    [InlineData("""{ "diagnosticMessages": true }""", 0)]
    [InlineData("""{ "stopOnFail": true }""", null)]
    [InlineData("""{ "maxParallelThreads": "2x" }""", null)]
    public void LeavesProjectsWithUnknownSettingsToTheAdapter(string settings, int? options)
    {
        var directory = Directory.CreateTempSubdirectory("rmut-settings-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "xunit.runner.json"), settings);
            Assert.Equal(options, XunitSelection.ReadOptions(Path.Combine(directory.FullName, "Tests.dll"))?.Count);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static WarmTestHost CreateHost(string fixture = "XunitSelectionTests")
    {
        var assembly = WarmTestHostTests.FixtureAssembly(fixture);
        return new(_ => WorkspaceCopy.Create(Path.GetDirectoryName(assembly)!, assembly), TimeSpan.FromMinutes(1));
    }

    private static Task<WarmResult> RunAsync(WarmTestHost host, string mutant, string[]? tests = null) =>
        host.RunAsync(new Dictionary<string, string> { ["RMUT"] = mutant }, new WarmRun(tests));
}
public sealed class MSTestWarmHostTests() : WarmTestHostTests("MSTestTests");

public abstract class WarmTestHostTests(string fixture)
{
    private const string Control = "none";

    private static readonly string[] Harmless = ["add", "same", "unasserted", Control];

    // Each of these damages the process it runs in, although its own tests pass.
    private static readonly string[] Leaking =
    [
        "environment", "directory", "culture", "console", "native-output",
        "thread-pool", "trace", "file", "thread", "timer"
    ];

    [Fact]
    public async Task ReusesOneProcessForHarmlessMutants()
    {
        await using var host = CreateHost(TimeSpan.FromMinutes(1));

        for (var round = 0; round < 5; round++)
        {
            Assert.Equal((WarmOutcome.Failed, 3, 1), await RunAsync(host, "add"));
            Assert.Equal((WarmOutcome.Failed, 2, 2), await RunAsync(host, "same"));
            Assert.Equal((WarmOutcome.Passed, 4, 0), await RunAsync(host, "unasserted"));
            Assert.Equal((WarmOutcome.Passed, 4, 0), await RunAsync(host, Control));
        }

        Assert.Equal(1, host.Starts);
    }

    [Fact]
    public async Task RunsOnlyTheSelectedTests()
    {
        await using var host = CreateHost(TimeSpan.FromMinutes(1));

        var all = await host.RunAsync(Select(Control));
        Assert.Equal(4, all.Passed);
        foreach (var test in all.Tests)
        {
            var result = await host.RunAsync(Select(Control), new WarmRun([test]));
            Assert.Equal((WarmOutcome.Passed, test), (result.Outcome, Assert.Single(result.Tests)));
        }

        var adds = all.Tests.Single(test => test.Contains("Adds"));
        var others = all.Tests.Where(test => test != adds).ToArray();
        Assert.Equal(WarmOutcome.Failed, (await host.RunAsync(Select("add"), new WarmRun([adds]))).Outcome);
        var missed = await host.RunAsync(Select("add"), new WarmRun(others));
        Assert.Equal((WarmOutcome.Passed, 3), (missed.Outcome, missed.Passed));
        Assert.Equal(1, host.Starts);
    }

    [Fact]
    public async Task RefusesAResultWhenASelectedTestDidNotRun()
    {
        await using var host = CreateHost(TimeSpan.FromMinutes(1));
        var all = await host.RunAsync(Select(Control));

        var result = await host.RunAsync(Select(Control), new WarmRun([all.Tests[0], "Tests.Renamed"]));

        Assert.Equal((WarmOutcome.Unknown, "Tests.Renamed did not run."), (result.Outcome, result.Detail));
    }

    [Fact]
    public async Task StopsAtTheFirstFailure()
    {
        await using var host = CreateHost(TimeSpan.FromMinutes(1));

        // This mutant fails every test, so a run that continued would report more than one failure.
        Assert.Equal((WarmOutcome.Failed, 0, 4), await RunAsync(host, "all"));
        var stopped = await host.RunAsync(Select("all"), new WarmRun(StopAtFirstFailure: true));
        Assert.Equal((WarmOutcome.Failed, 1), (stopped.Outcome, stopped.Failed));
        Assert.Equal((WarmOutcome.Passed, 4, 0), await RunAsync(host, Control));
        Assert.Equal(1, host.Starts);
    }

    [Theory]
    [InlineData("type-cache")]
    [InlineData("dynamic")]
    public async Task ReusesTheProcessAfterDotNetCachedAProjectType(string mutant)
    {
        await using var host = CreateHost(TimeSpan.FromMinutes(1));

        for (var round = 0; round < 3; round++)
            Assert.Equal((WarmOutcome.Passed, 4, 0), await RunAsync(host, mutant));

        Assert.Equal(1, host.Starts);
    }

    [Fact]
    public async Task RefusesTheProjectOnceARunCallsNativeCode()
    {
        await using var host = CreateHost(TimeSpan.FromMinutes(1));

        // Every run may load the assembly that can call native code, but only this mutant makes the call.
        Assert.Equal((WarmOutcome.Passed, 4, 0), await RunAsync(host, Control));
        Assert.Equal(WarmOutcome.Unknown, (await host.RunAsync(Select("native"))).Outcome);
        Assert.Equal("The run called native code in rmut-does-not-exist.", host.Unsupported);
        Assert.Equal(WarmOutcome.Unknown, (await host.RunAsync(Select(Control))).Outcome);
        Assert.Equal(1, host.Starts);
    }

    [Fact]
    public async Task KeepsDamageAwayFromTheNextMutant()
    {
        await using var host = CreateHost(TimeSpan.FromMinutes(1));

        foreach (var mutant in Leaking)
        {
            Assert.Equal((mutant, (WarmOutcome.Passed, 4, 0)), (mutant, await RunAsync(host, mutant)));
            // The fixture's control fails when it finds anything the previous mutant left behind.
            Assert.Equal((mutant, (WarmOutcome.Passed, 4, 0)), (mutant, await RunAsync(host, Control)));
        }
    }

    [Theory]
    [InlineData("overflow")]
    [InlineData("fail-fast")]
    [InlineData("exit")]
    public async Task RestartsAfterTheProcessEnds(string mutant)
    {
        await using var host = CreateHost(TimeSpan.FromMinutes(1));

        var result = await host.RunAsync(Select(mutant));

        Assert.Equal(WarmOutcome.Crashed, result.Outcome);
        Assert.Contains("Exit code", result.Detail);
        Assert.Equal((WarmOutcome.Passed, 4, 0), await RunAsync(host, Control));
        Assert.Equal(2, host.Starts);
    }

    [Fact]
    public async Task DoesNotBlameTheNextMutantForALateCrash()
    {
        await using var host = CreateHost(TimeSpan.FromMinutes(1));

        // The crash can land before or after the mutant's own result.
        Assert.Contains((await host.RunAsync(Select("late-crash"))).Outcome, new[] { WarmOutcome.Crashed, WarmOutcome.Passed });
        Assert.Equal((WarmOutcome.Passed, 4, 0), await RunAsync(host, Control));
        Assert.Equal(2, host.Starts);
    }

    [Theory]
    [InlineData("hang")]
    [InlineData("spin")]
    public async Task StopsAMutantThatDoesNotEnd(string mutant)
    {
        await using var host = CreateHost(TimeSpan.FromSeconds(20));

        Assert.Equal(WarmOutcome.TimedOut, (await host.RunAsync(Select(mutant))).Outcome);
        Assert.Equal((WarmOutcome.Passed, 4, 0), await RunAsync(host, Control));
        Assert.Equal(2, host.Starts);
    }

    [Fact]
    public async Task RefusesAResultWhenProjectCodeEscapesItsContext()
    {
        await using var host = CreateHost(TimeSpan.FromMinutes(1));

        Assert.Equal(WarmOutcome.Unknown, (await host.RunAsync(Select("load-from"))).Outcome);
        Assert.Equal((WarmOutcome.Passed, 4, 0), await RunAsync(host, Control));
        Assert.Equal(2, host.Starts);
    }

    [Fact]
    public async Task IsolatesMutantsInALinkedDirectory()
    {
        // Creating a link needs extra rights on Windows. macOS always reaches its temporary directory through one.
        if (OperatingSystem.IsWindows())
            return;
        var links = Directory.CreateTempSubdirectory("rmut-link-");
        try
        {
            await using var host = new WarmTestHost(_ =>
            {
                var copy = WorkspaceCopy.Create(Path.GetDirectoryName(TestAssembly)!, TestAssembly);
                var link = Path.Combine(links.FullName, Path.GetFileName(copy.Root));
                Directory.CreateSymbolicLink(link, copy.Root);
                return new WarmWorkspace(link, Path.Combine(link, Path.GetFileName(copy.TestAssembly)), copy.Owner);
            }, TimeSpan.FromMinutes(1));

            Assert.Equal((WarmOutcome.Passed, 4, 0), await RunAsync(host, Control));
            Assert.Equal((WarmOutcome.Failed, 3, 1), await RunAsync(host, "add"));
            Assert.Equal(1, host.Starts);
            Assert.Equal(WarmOutcome.Unknown, (await host.RunAsync(Select("load-from"))).Outcome);
        }
        finally
        {
            links.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CancellationStopsTheRun()
    {
        await using var host = CreateHost(TimeSpan.FromMinutes(5));
        await RunAsync(host, Control);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.RunAsync(Select("hang"), cancellation: cancellation.Token));

        Assert.Equal((WarmOutcome.Passed, 4, 0), await RunAsync(host, Control));
    }

    [Fact]
    public async Task RunsMutantsInParallelWithoutMixingThemUp()
    {
        await using var pool = CreatePool(3);
        // Damaging and crashing mutants run beside harmless ones.
        string[] mutants = ["add", Control, "environment", "same", "exit", "unasserted", "file", "add", Control, "same", Control, "add"];

        var results = await Task.WhenAll(mutants.Select(mutant => pool.RunAsync(Select(mutant))));

        Assert.Equal(
            mutants.Select(mutant => (mutant, mutant switch
            {
                "add" or "same" => WarmOutcome.Failed,
                "exit" => WarmOutcome.Crashed,
                _ => WarmOutcome.Passed
            })),
            mutants.Zip(results, (mutant, result) => (mutant, result.Outcome)));
        // Three workers, and one new process each after "exit" and "file". The last run of a worker needs no successor.
        Assert.InRange(pool.Starts, 3, 5);
    }

    [Fact]
    public async Task ThePoolRefusesTheProjectOnceOneRunCallsNativeCode()
    {
        await using var pool = CreatePool(2);

        Assert.Equal(WarmOutcome.Unknown, (await pool.RunAsync(Select("native"))).Outcome);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => pool.RunAsync(Select(Control))));

        Assert.All(results, result => Assert.Equal(WarmOutcome.Unknown, result.Outcome));
        Assert.Equal(1, pool.Starts);
    }

    [Fact]
    public async Task MatchesAFreshVSTestProcessForEachMutant()
    {
        await using var host = CreateHost(TimeSpan.FromMinutes(1));

        foreach (var mutant in Harmless.Concat(Leaking))
        {
            var fresh = await RunFreshAsync(mutant);
            Assert.Equal((mutant, fresh), (mutant, await RunAsync(host, mutant)));
        }
    }

    protected WarmTestHost CreateHost(TimeSpan timeout) =>
        new(_ => WorkspaceCopy.Create(Path.GetDirectoryName(TestAssembly)!, TestAssembly), timeout);

    private WarmTestHostPool CreatePool(int workers) =>
        new(workers, _ => WorkspaceCopy.Create(Path.GetDirectoryName(TestAssembly)!, TestAssembly), TimeSpan.FromMinutes(1));

    private string TestAssembly => FixtureAssembly(fixture);

    internal static string FixtureAssembly(string fixture)
    {
        // This assembly runs from <repository>/tests/Rmut.TestHost.Tests/bin/<configuration>/net10.0.
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var repository = output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
        return Path.Combine(repository, "fixtures", "WarmHost", fixture, "bin", output.Parent.Name, "net10.0", $"{fixture}.dll");
    }

    private static Dictionary<string, string> Select(string mutant) => new() { ["RMUT"] = mutant };

    protected static async Task<(WarmOutcome, int, int)> RunAsync(WarmTestHost host, string mutant)
    {
        var result = await host.RunAsync(Select(mutant));
        // The detail explains a mismatch better than the counts do.
        Assert.False(result.Outcome is WarmOutcome.Unknown or WarmOutcome.Crashed, $"{mutant}: {result}");
        return (result.Outcome, result.Passed, result.Failed);
    }

    private async Task<(WarmOutcome, int, int)> RunFreshAsync(string mutant)
    {
        var workspace = WorkspaceCopy.Create(Path.GetDirectoryName(TestAssembly)!, TestAssembly);
        using var owner = workspace.Owner;
        var results = Path.Combine(workspace.Root, "results");
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workspace.Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "vstest", workspace.TestAssembly, "--logger:trx", $"--ResultsDirectory:{results}" })
            start.ArgumentList.Add(argument);
        start.Environment["RMUT"] = mutant;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(Directory.Exists(results), $"{await output}{await error}");

        var counters = XDocument.Load(Directory.GetFiles(results, "*.trx").Single())
            .Descendants().Single(element => element.Name.LocalName == "Counters");
        var passed = (int)counters.Attribute("passed")!;
        var failed = (int)counters.Attribute("failed")!;
        return (failed == 0 ? WarmOutcome.Passed : WarmOutcome.Failed, passed, failed);
    }
}
