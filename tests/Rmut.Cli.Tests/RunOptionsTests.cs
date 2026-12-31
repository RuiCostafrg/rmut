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
    public void ReadsTheWarmSplitAndThreadOptions()
    {
        const string direct = Replay + " --switched-replay-process before-baseline-test --switched-baseline direct";
        Assert.True(RunOptions.TryParse(direct.Split(' '), out var options));
        Assert.True(options is { WarmTestHost: false, SplitBuild: false, ExtraTestThread: false });

        Assert.True(RunOptions.TryParse((direct +
            " --switched-test-host warm --switched-build split --switched-baseline-threads extra").Split(' '), out options));
        Assert.True(options is { WarmTestHost: true, SplitBuild: true, ExtraTestThread: true, ReplayBeforeBaselineTest: true });
        Assert.True(RunOptions.TryParse((direct +
            " --switched-test-host fresh --switched-build together --switched-baseline-threads default").Split(' '), out options));
        Assert.True(options is { WarmTestHost: false, SplitBuild: false, ExtraTestThread: false });
        Assert.True(RunOptions.TryParse((Replay + " --switched-baseline direct-all --switched-baseline-threads extra").Split(' '), out options));
        Assert.True(options.ExtraTestThread);
    }

    [Fact]
    public void ReadsFileAndFrameworkSelection()
    {
        Assert.True(RunOptions.TryParse((Required + " --mutate-file src/A.cs --test-framework net10.0").Split(' '), out var options));
        Assert.Equal(new RunOptions("a.csproj", "b.csproj", null, MutateFile: "src/A.cs", TestFramework: "net10.0"), options);
        Assert.True(RunOptions.TryParse((Replay + " --mutate-file src/A.cs").Split(' '), out _));
    }

    private const string Reuse = Required + " --execution switched --switched-project-build reuse-baseline";

    [Fact]
    public void ReadsTheProjectBuildOptions()
    {
        Assert.True(RunOptions.TryParse(Reuse.Split(' '), out var options));
        Assert.Equal(new RunOptions("a.csproj", "b.csproj", null, Switched: true, ReuseProjectBuild: true), options);
        Assert.True(RunOptions.TryParse((Reuse + " --switched-test-host warm --switched-project-compiler private-server" +
            " --switched-original-build without-analyzers --mutate-file A.cs --test-framework net10.0" +
            " --cache-inputs i --project-build-artifacts d").Split(' '), out options));
        Assert.Equal(new RunOptions("a.csproj", "b.csproj", null, Switched: true, MutateFile: "A.cs", TestFramework: "net10.0",
            WarmTestHost: true, ReuseProjectBuild: true, UseProjectCompilerServer: true, SkipOriginalAnalyzers: true,
            ProjectArtifacts: new("d", "i")), options);
    }

    [Fact]
    public void ReadsTheMutantBuild()
    {
        Assert.True(RunOptions.TryParse((Required + " --mutant-build msbuild").Split(' '), out var options));
        Assert.Equal(new RunOptions("a.csproj", "b.csproj", null), options);
        Assert.True(RunOptions.TryParse((Required + " --mutant-build in-memory --discovery stryker --test-framework net10.0").Split(' '), out options));
        Assert.Equal(new RunOptions("a.csproj", "b.csproj", null, StrykerDiscovery: true, TestFramework: "net10.0", BuildMutantsInMemory: true), options);
        Assert.True(RunOptions.TryParse($"{Required} --mutant-build method-copies --test-host warm".Split(' '), out options));
        Assert.Equal(new RunOptions("a.csproj", "b.csproj", null, WarmTestHost: true, BuildMutantsInMemory: true, MethodCopies: true), options);
        Assert.True(RunOptions.TryParse($"{Required} --mutant-build method-copies --test-host warm --coverage all".Split(' '), out options));
        Assert.Equal(new RunOptions("a.csproj", "b.csproj", null, WarmTestHost: true, BuildMutantsInMemory: true, MethodCopies: true, Coverage: true), options);
        // The older name of the option keeps working.
        foreach (var name in new[] { "--test-host", "--switched-test-host" })
        {
            Assert.True(RunOptions.TryParse($"{Required} --mutant-build in-memory {name} warm".Split(' '), out options));
            Assert.Equal(new RunOptions("a.csproj", "b.csproj", null, WarmTestHost: true, BuildMutantsInMemory: true), options);
        }
    }

    [Fact]
    public void ReadsTheRecordOfTheLastRun()
    {
        Assert.True(RunOptions.TryParse($"{Required} --since-last-run d --cache-inputs i".Split(' '), out var options));
        Assert.Equal(new RunOptions("a.csproj", "b.csproj", null, RunRecord: new("d", "i")), options);
        Assert.True(RunOptions.TryParse($"{Required} --mutant-build in-memory --since-last-run d --cache-inputs i --last-build reuse".Split(' '), out options));
        Assert.Equal(new RunOptions("a.csproj", "b.csproj", null, BuildMutantsInMemory: true, RunRecord: new("d", "i", ReuseBuild: true)), options);
        Assert.True(RunOptions.TryParse($"{Required} --mutant-build in-memory --since-last-run d --cache-inputs i --last-build-failures reuse".Split(' '), out options));
        Assert.Equal(new RunOptions("a.csproj", "b.csproj", null, BuildMutantsInMemory: true, RunRecord: new("d", "i", ReuseFailures: true)), options);
        Assert.True(RunOptions.TryParse($"{Required} --mutant-build in-memory --test-threads extra".Split(' '), out options));
        Assert.True(options.ExtraTestThread);
        Assert.True(RunOptions.TryParse($"{Required} --mutant-build in-memory".Split(' '), out options));
        Assert.False(options.ExtraTestThread);
        Assert.True(RunOptions.TryParse($"{Required} --mutant-build in-memory --original-build without-analyzers".Split(' '), out options));
        Assert.Equal(new RunOptions("a.csproj", "b.csproj", null, BuildMutantsInMemory: true, SkipOriginalAnalyzers: true), options);
    }

    [Theory]
    [InlineData(" --mutant-build in-memory")]
    [InlineData(" --mutant-build method-copies --test-host warm")]
    [InlineData(" --discovery stryker")]
    [InlineData(" --test-framework net10.0")]
    [InlineData(" --execution switched")]
    [InlineData(" --mutant-build in-memory --last-build reuse")]
    [InlineData(" --mutant-build in-memory --last-build-failures reuse")]
    [InlineData(" --mutant-build in-memory --original-build without-analyzers")]
    public void ARecordBelongsToTheOptionsOfItsRun(string other)
    {
        var first = Configuration("");
        Assert.NotNull(first);
        Assert.Equal(first, Configuration(" --json report.json"));
        Assert.NotEqual(first, Configuration(other));

        static string? Configuration(string more)
        {
            Assert.True(RunOptions.TryParse($"{Required} --since-last-run d --cache-inputs i{more}".Split(' '), out var options));
            var recorded = options.WithRecordedConfiguration();
            // A run that starts over with other options still belongs to the options that the user gave.
            Assert.Equal(recorded.RunRecord, (recorded with { WarmTestHost = false, MethodCopies = false }).WithRecordedConfiguration().RunRecord);
            return recorded.RunRecord?.Configuration;
        }
    }

    [Theory]
    [InlineData(Required + " --since-last-run d")]
    [InlineData(Required + " --since-last-run d --cache-inputs i --mutate-file A.cs")]
    [InlineData(Required + " --since-last-run d --cache-inputs i --outcome-cache c")]
    [InlineData(Required + " --since-last-run d --cache-inputs i --last-build reuse")]
    [InlineData(Required + " --mutant-build in-memory --last-build reuse")]
    [InlineData(Required + " --since-last-run d --cache-inputs i --last-build-failures reuse")]
    [InlineData(Required + " --mutant-build in-memory --last-build-failures reuse")]
    [InlineData(Required + " --mutant-build in-memory --since-last-run d --cache-inputs i --last-build-failures other")]
    [InlineData(Required + " --mutant-build in-memory --since-last-run d --cache-inputs i --last-build other")]
    [InlineData(Required + " --original-build without-analyzers")]
    [InlineData(Required + " --test-threads extra")]
    [InlineData(Required + " --mutant-build in-memory --test-threads 3")]
    [InlineData(Required + " --mutant-build in-memory --test-threads extra --switched-baseline-threads extra")]
    [InlineData(Reuse + " --original-build normal --switched-original-build normal")]
    [InlineData(Required + " --mutant-build other")]
    [InlineData(Required + " --mutant-build method-copies")]
    [InlineData(Required + " --mutant-build in-memory --test-host warm --coverage all")]
    [InlineData(Required + " --mutant-build method-copies --test-host warm --coverage other")]
    [InlineData(Reuse + " --mutant-build method-copies --test-host warm")]
    [InlineData(Required + " --test-host warm")]
    [InlineData(Required + " --mutant-build in-memory --test-host other")]
    [InlineData(Required + " --mutant-build in-memory --test-host warm --switched-test-host warm")]
    [InlineData(Reuse + " --mutant-build in-memory")]
    [InlineData(Required + " --mutant-build in-memory --outcome-cache c --cache-inputs i")]
    [InlineData(Required + " --switched-project-build reuse-baseline")]
    [InlineData(Replay + " --switched-project-build reuse-baseline")]
    [InlineData(Reuse + " --switched-project-compiler other")]
    [InlineData(Reuse + " --switched-original-build other")]
    [InlineData(Required + " --execution switched --switched-project-compiler private-server")]
    [InlineData(Required + " --execution switched --switched-original-build without-analyzers")]
    [InlineData(Reuse + " --project-build-artifacts d --cache-inputs i")]
    [InlineData(Reuse + " --project-build-artifacts d --mutate-file A.cs")]
    [InlineData(Required + " --switched-test-host warm")]
    [InlineData(Replay + " --switched-test-host other")]
    [InlineData(Replay + " --switched-test-host warm --switched-workers 2 --switched-tests-isolated true")]
    [InlineData(Replay + " --switched-build split")]
    [InlineData(Replay + " --switched-replay-process before-baseline-test --switched-build other")]
    [InlineData(Replay + " --switched-baseline-threads extra")]
    [InlineData(Replay + " --switched-baseline direct --switched-baseline-threads 3")]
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
