using System.Text;
using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class AttributedBuildTests
{
    [Fact]
    public async Task SwitchEvidenceComesFromTheTemplateAfterBaselineRestore()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var target = Path.Combine(root.FullName, "bin", "Subject.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            string id = new('A', 64), other = new('B', 64);
            File.WriteAllBytes(target, Encoding.Unicode.GetBytes(id));
            using var template = new Workspace(root.FullName, default, includeBuildOutputs: true);
            File.WriteAllBytes(target, Encoding.Unicode.GetBytes(other));
            Assert.True(await EvaluationSession.ContainsSwitchAsync(template, target, id, default));
            Assert.False(await EvaluationSession.ContainsSwitchAsync(template, target, other, default));
            File.Delete(template.Map(target));
            Assert.False(await EvaluationSession.ContainsSwitchAsync(template, target, id, default));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FullSuiteSharesTwoSlotsWithAllRemainingFilteredJobs()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var fullStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var filteredFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visits = new int[5];
        var active = 0;
        var completed = 0;
        await NativeRunner.RunBatchAsync([0, 1, 2, 3, 4], i => i == 3, async (i, full, token) =>
        {
            Assert.InRange(Interlocked.Increment(ref active), 1, 2);
            Assert.Equal(1, Interlocked.Increment(ref visits[i]));
            Assert.Equal(i == 3, full);
            if (full)
            {
                fullStarted.SetResult();
                await filteredFinished.Task.WaitAsync(token);
            }
            else
            {
                await fullStarted.Task.WaitAsync(token);
                if (Interlocked.Increment(ref completed) == 4)
                    filteredFinished.SetResult();
            }
            Interlocked.Decrement(ref active);
        }, timeout.Token);
        Assert.All(visits, count => Assert.Equal(1, count));
        Assert.Equal(0, active);
    }

    [Fact]
    public async Task CancelledQueueDoesNotStartJobs()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NativeRunner.RunBatchAsync([0], _ => false, (_, _, _) => throw new InvalidOperationException(),
                new CancellationToken(true)));
    }

    [Fact]
    public void UncoveredRequiresMatchingLiveProbesAndIdenticalTests()
    {
        var root = Directory.CreateTempSubdirectory("rmut-coverage-check-");
        try
        {
            string target = new('A', 64), other = new('B', 64), third = new('C', 64);
            ExecutedTest test = new(Guid.NewGuid(), "Suite.Test", "Suite.Test");
            var control = new HashSet<string> { other };
            bool Check() => AttributedCoverage.ConfirmUncovered(target, control, root.FullName, [test], [test]);

            Assert.False(Check());
            root.CreateSubdirectory(Path.Combine(other, "unattributed"));
            Assert.True(Check());
            Assert.False(AttributedCoverage.ConfirmUncovered(other, control, root.FullName, [test], [test]));
            Assert.False(AttributedCoverage.ConfirmUncovered(target, control, root.FullName, [], []));
            Assert.False(AttributedCoverage.ConfirmUncovered(target, control, root.FullName,
                [test], [test with { Id = Guid.NewGuid() }]));
            control.Add(third);
            Assert.False(Check());
            root.CreateSubdirectory(Path.Combine(third, "static-initialization"));
            Assert.True(Check());
            root.CreateSubdirectory("probe-error");
            Assert.False(Check());
            Directory.Delete(Path.Combine(root.FullName, "probe-error"));
            root.CreateSubdirectory(Path.Combine(target, "unattributed"));
            Assert.False(Check());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void ReuseWithAssemblyRequiresAttributionAndExcludesExternalSeeds()
    {
        string[] basic = ["run", "--project", "P.csproj", "--test-project", "T.csproj",
            "--execution", "switched", "--switched-project-build", "reuse-baseline",
            "--switched-test-assembly", "bin/Tests.dll", "--operators", "all", "--mutate-file", "Code.cs"];
        Assert.False(RunOptions.TryParse(basic, out _));
        string[] attributed = [.. basic, "--coverage", "attributed"];
        Assert.True(RunOptions.TryParse(attributed, out var options));
        Assert.True(options.ReuseProjectBuild && options.AttributeCoverage);
        Assert.False(options.BaselineAfterBuild);
        Assert.False(RunOptions.TryParse([.. attributed, "--switched-baseline", "after-build"], out _));
        string[] deferred = [.. attributed, "--switched-project-compiler", "single-node-private",
            "--switched-baseline", "after-build"];
        Assert.True(RunOptions.TryParse(deferred, out var after));
        Assert.True(after.BaselineAfterBuild);
        Assert.False(after.DirectBaseline);
        Assert.False(RunOptions.TryParse([.. deferred, "--cache-validation", "overlap"], out _));
        Assert.True(RunOptions.TryParse([.. deferred, "--cache-validation", "overlap", "--outcome-cache",
            "results", "--cache-inputs", "inputs.json"], out _));
        Assert.False(RunOptions.TryParse([.. attributed, "--project-build-artifacts", "seed",
            "--outcome-cache", "outcomes.bin", "--cache-inputs", "cache-inputs.json"], out _));
    }

    [Fact]
    public async Task ReuseRequiresCurrentSelectorMatchingDependencyAndStableTestReference()
    {
        var root = Directory.CreateTempSubdirectory("rmut-attribution-");
        try
        {
            var production = Path.Combine(root.FullName, "Subject.dll");
            var project = Path.Combine(root.FullName, "Tests.csproj");
            var bin = root.CreateSubdirectory("bin/Debug/net10.0");
            var obj = root.CreateSubdirectory("obj/Debug/net10.0");
            var copy = Path.Combine(bin.FullName, "Subject.dll");
            var tests = Path.Combine(bin.FullName, "Tests.dll");
            File.WriteAllText(tests, "tests");
            Assert.Null(await AttributedCoverage.TestBuild.CaptureAsync(project, tests, default));
            var intermediate = Path.Combine(obj.FullName, "Tests.dll");
            var reference = Path.Combine(obj.CreateSubdirectory("ref").FullName, "Tests.dll");
            File.Copy(tests, intermediate);
            File.WriteAllText(reference, "api");
            var build = await AttributedCoverage.TestBuild.CaptureAsync(project, tests, default);
            Assert.NotNull(build);
            Task<bool> Verify() => build.VerifyAsync(production, "selector", default);
            Assert.False(await Verify());
            File.WriteAllBytes(production, Encoding.Unicode.GetBytes("stale"));
            File.Copy(production, copy);
            Assert.False(await Verify());
            File.WriteAllBytes(production, Encoding.Unicode.GetBytes("selector"));
            Assert.False(await Verify());
            File.Copy(production, copy, true);
            Assert.True(await Verify());
            File.WriteAllText(tests, "different");
            Assert.False(await Verify());
            File.Copy(tests, intermediate, true);
            Assert.True(await Verify());
            File.WriteAllText(reference, "different api");
            Assert.False(await Verify());
            File.WriteAllText(reference, "api");
            File.Delete(copy);
            Assert.False(await Verify());
        }
        finally
        {
            root.Delete(true);
        }
    }
}
