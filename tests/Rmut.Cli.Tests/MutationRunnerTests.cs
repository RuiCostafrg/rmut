using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class MutationRunnerTests
{
    private const string Source = """
        // A supplementary character 😀 and operators + && outside any expression.
        public static class Calculator
        {
            public static int Tested() => 3 + 2;
            public static int Untested() => 3 + 2;
            public const int Constant = 3 * 0;
        }
        """;

    [Fact]
    public void AttributedHeapLimitRequiresExplicitOptIn()
    {
        Assert.False(EvaluationSession.CanLimitCompilerHeap(_ => null, attributed: true));
        Assert.True(EvaluationSession.CanLimitCompilerHeap(
            key => key == "RMUT_LIMIT_ATTRIBUTED_BUILD_HEAP" ? "1" : null, attributed: true));
    }

    [Theory]
    [InlineData("DOTNET_GCHeapHardLimit")]
    [InlineData("COMPlus_GCHeapHardLimitPercent")]
    [InlineData("DOTNET_GCHeapHardLimitSOHPercent")]
    [InlineData("COMPlus_GCHeapHardLimitLOH")]
    [InlineData("DOTNET_GCHeapHardLimitPOH")]
    public void PreserveConfiguredCompilerHeapLimits(string setting)
    {
        Assert.True(EvaluationSession.CanLimitCompilerHeap(_ => null));
        Assert.False(EvaluationSession.CanLimitCompilerHeap(key => key == setting ? "1" : null));
        Assert.False(EvaluationSession.CanLimitCompilerHeap(
            key => key == setting || key == "RMUT_LIMIT_ATTRIBUTED_BUILD_HEAP" ? "1" : null, attributed: true));
    }

    [Theory]
    [InlineData("standalone", false, false)]
    [InlineData("single-node", true, false)]
    [InlineData("private-server", false, true)]
    [InlineData("single-node-private", true, true)]
    public void ProjectCompilerPreservesIndependentBuildSettings(string compiler, bool single, bool shared)
    {
        string[] basic = ["run", "--project", "P.csproj", "--test-project", "T.csproj",
            "--execution", "switched", "--switched-project-compiler", compiler];
        if (single || shared)
            Assert.False(RunOptions.TryParse(basic, out _));

        Assert.True(RunOptions.TryParse([.. basic, "--switched-project-build", "reuse-baseline",
            "--test-framework", "net10.0", "--switched-assembly-launch", "nunit"], out var options));
        Assert.Equal(single, options.SingleBuildNode);
        Assert.Equal(shared, options.UseProjectCompilerServer);
        Assert.True(options.NUnitFrameworkLaunch);
    }

    [Fact]
    public void ProjectOverlapRequiresCacheAndSharedSwitchedBuild()
    {
        string[] basic = ["run", "--project", "P.csproj", "--test-project", "T.csproj",
            "--execution", "switched", "--cache-validation", "overlap"];
        string[] cache = ["--outcome-cache", "outcomes.bin", "--cache-inputs", "inputs.json"];
        string[] build = ["--switched-project-build", "reuse-baseline"];
        Assert.False(RunOptions.TryParse([.. basic, .. cache], out _));
        Assert.False(RunOptions.TryParse([.. basic, .. build], out _));
        Assert.False(RunOptions.TryParse([.. basic, .. cache, .. build, "--operators", "all",
            "--mutate-file", "Code.cs"], out _));
        Assert.True(RunOptions.TryParse([.. basic, .. cache, .. build, "--switched-project-compiler", "single-node"],
            out var options));
        Assert.True(options.OutcomeCache?.OverlapValidation);
        Assert.True(options.SingleBuildNode);
    }

    [Fact]
    public async Task RunReportsKillsSurvivorsAndBuildFailuresWithoutChangingInputs()
    {
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());");
        var reference = await fixture.RunAsync();
        var report = await fixture.RunNativeAsync();

        Assert.Equal(reference.Baseline.Outcome, report.Baseline.Outcome);
        Assert.Equal(reference.Mutants.Select(Identity), report.Mutants.Select(Identity));

        Assert.Equal(Outcome.Passed, report.Baseline.Outcome);
        Assert.Collection(report.Mutants,
            result => Assert.Equal(Outcome.Killed, result.Outcome),
            result => Assert.Equal(Outcome.Survived, result.Outcome),
            result => Assert.Equal(Outcome.BuildFailed, result.Outcome));
        Assert.All(report.Mutants, result => Assert.Equal("prod/Calculator.cs", result.Path));
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task OutcomeReuseRequiresCompleteInputsAndAnIntactCache()
    {
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", """
            public static class Calculator
            {
                public static int Tested() => 3 + 2;
            }
            """);
        using var files = new TemporaryDirectory();
        var cache = Path.Combine(files.Directory.FullName, "outcomes.bin");
        var manifest = Path.Combine(files.Directory.FullName, "inputs.json");
        var dependency = Path.Combine(files.Directory.FullName, "data.txt");
        File.WriteAllText(dependency, "first");
        File.WriteAllText(manifest, """{"complete":true,"externalInputs":["data.txt"]}""");
        var options = new OutcomeCacheOptions(cache, manifest);
        var log = new List<string>();
        var seed = await fixture.RunNativeAsync(log: log.Add, outcomeCache: options);
        var mutant = Assert.Single(seed.Mutants);
        Assert.Equal(Outcome.Killed, mutant.Outcome);
        Assert.DoesNotContain($"Reused outcome {mutant.Id}", log);

        async Task CheckAsync(bool expectedHit)
        {
            log.Clear();
            var run = await fixture.RunNativeAsync(log: log.Add, outcomeCache: options);
            Assert.Equal(Outcome.Passed, run.Baseline.Outcome);
            Assert.Equal(Identity(mutant), Identity(Assert.Single(run.Mutants)));
            Assert.Equal(expectedHit, log.Contains($"Reused outcome {mutant.Id}"));
        }

        await CheckAsync(expectedHit: true);
        File.WriteAllBytes(cache, File.ReadAllBytes(cache)[..40]);
        await CheckAsync(expectedHit: false);
        await CheckAsync(expectedHit: true);
        File.WriteAllText(dependency, "second");
        await CheckAsync(expectedHit: false);
        File.Delete(dependency);
        await CheckAsync(expectedHit: false);
    }

    [Fact]
    public async Task SwitchedCacheDoesNotReuseFreshEntriesOrPublishFallbacks()
    {
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", """
            public static class Calculator
            {
                public static int Tested() => 3 + 2;
            }
            """);
        using var files = new TemporaryDirectory();
        var cache = Path.Combine(files.Directory.FullName, "outcomes.bin");
        var manifest = Path.Combine(files.Directory.FullName, "inputs.json");
        File.WriteAllText(manifest, """{"complete":true,"externalInputs":[]}""");
        var options = new OutcomeCacheOptions(cache, manifest);
        var fresh = await fixture.RunNativeAsync(outcomeCache: options);
        Assert.Equal(Outcome.Killed, Assert.Single(fresh.Mutants).Outcome);
        var freshCache = File.ReadAllBytes(cache);

        var log = new List<string>();
        var fallback = await fixture.RunNativeAsync(switched: true, log: log.Add,
            switchedTestAssembly: "bin/Debug/net10.0/Missing.Tests.dll", outcomeCache: options);
        Assert.Equal(Identity(Assert.Single(fresh.Mutants)), Identity(Assert.Single(fallback.Mutants)));
        Assert.Contains("Switched build unavailable. Using fresh execution.", log);
        Assert.DoesNotContain(log, line => line.StartsWith("Reused outcome ", StringComparison.Ordinal));
        Assert.Equal(freshCache, File.ReadAllBytes(cache));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("bin/Debug/net10.0/Calculator.Tests.dll", true)]
    [InlineData("bin/Debug/net10.0/Missing.Tests.dll", false)]
    public async Task SwitchedExecutionMatchesFreshWithInitializationAndIsolatedState(
        string? assembly, bool expectSwitched)
    {
        using var fixture = new Fixture("""
            const string marker = "mutation-test-marker";
            Assert.False(System.IO.File.Exists(marker));
            System.IO.File.WriteAllText(marker, "");
            var values = new int[32];
            System.Threading.Tasks.Parallel.For(0, values.Length, i =>
                values[i] = Calculator.Add(3, 2));
            Assert.All(values, value => Assert.Equal(5, value));
            Assert.Equal(5, Calculator.Initialized);
            Assert.Equal(1, Calculator.Next());
            """, """
            public static class Calculator
            {
                public static readonly int Initialized = Add(3, 2);
                private static int calls;
                public static int Add(int left, int right) => left + right;
                public static bool Untested(int value) => value > 0;
                public static int Next() => System.Threading.Interlocked.Increment(ref calls);
                public static readonly int UnsupportedInitializer = 4 + 2;
                public const int UnsupportedConstant = 3 * 0;
            }
            """);
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync();
        var switched = await fixture.RunNativeAsync(switched: true, log: log.Add, switchedTestAssembly: assembly);

        Assert.Equal(Outcome.Passed, switched.Baseline.Outcome);
        Assert.Equal(fresh.Mutants.Select(Identity), switched.Mutants.Select(Identity));
        Assert.Collection(switched.Mutants,
            mutant => Assert.Equal(Outcome.Killed, mutant.Outcome),
            mutant => Assert.Equal(Outcome.Survived, mutant.Outcome),
            mutant => Assert.Equal(Outcome.Survived, mutant.Outcome),
            mutant => Assert.Equal(Outcome.BuildFailed, mutant.Outcome));
        string[] expectedExecutions = expectSwitched
            ? [$"Switched execution {switched.Mutants[0].Id}", $"Switched execution {switched.Mutants[1].Id}"]
            : [];
        Assert.Equal(expectedExecutions, log.Where(line => line.StartsWith("Switched execution ", StringComparison.Ordinal)));
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task PassingFilteredAttemptStillRunsOutsideTests()
    {
        using var fixture = new Fixture("", """
            public static class Calculator
            {
                public static int First() => 3 + 2;
                public static int Second() => 4 + 2;
                public static int Shared() => 5 + 2;
            }
            """, """
            using System.Threading;
            using Xunit;

            public sealed class CalculatorTests
            {
                [Fact]
                public void Cohort()
                {
                    Assert.Equal(5, Calculator.First());
                    Assert.Equal(6, Calculator.Second());
                    var thread = new Thread(() => { _ = Calculator.Shared(); });
                    thread.Start();
                    thread.Join();
                }

                [Fact]
                public void Outside() => Assert.Equal(7, Calculator.Shared());
            }
            """);
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync();
        var attributed = await fixture.RunNativeAsync(switched: true, log: log.Add,
            switchedTestAssembly: "bin/Debug/net10.0/Calculator.Tests.dll", attributeCoverage: true);

        Assert.Equal(Outcome.Passed, attributed.Baseline.Outcome);
        Assert.Equal(fresh.Mutants.Select(Identity), attributed.Mutants.Select(Identity));
        Assert.Equal(3, attributed.Mutants.Count);
        Assert.All(attributed.Mutants, mutant => Assert.Equal(Outcome.Killed, mutant.Outcome));
        var shared = Assert.Single(attributed.Mutants, mutant => mutant.Line == 5);
        Assert.Contains($"Coverage cohort hit {shared.Id} (1 test cases).", log);
        Assert.Contains(log, line => line.StartsWith($"Filtered test window: {shared.Id},", StringComparison.Ordinal));
        Assert.Single(log, line => line.StartsWith("Coverage test phase: full mutant,", StringComparison.Ordinal));
        Assert.Single(log, line => line.StartsWith("Coverage test phase: filtered control,", StringComparison.Ordinal));
        Assert.DoesNotContain(log, line => line.StartsWith("Coverage test phase: coverage complement,", StringComparison.Ordinal));
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task FailedSwitchedBuildFallsBackToFreshForTheWholeBatch()
    {
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", """
            public static class Calculator
            {
                public static int Tested() => 3 + 2;
                public static int Untested() => 3 * 0;
            }
            """);
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync();
        var switched = await fixture.RunNativeAsync(switched: true, log: log.Add);

        Assert.Equal(Outcome.Passed, switched.Baseline.Outcome);
        Assert.Equal(fresh.Mutants.Select(Identity), switched.Mutants.Select(Identity));
        Assert.Contains("Switched build unavailable. Using fresh execution.", log);
        Assert.Collection(switched.Mutants,
            mutant => Assert.Equal(Outcome.Killed, mutant.Outcome),
            mutant => Assert.Equal(Outcome.BuildFailed, mutant.Outcome));
    }

    [Fact]
    public async Task ConsumerEnvironmentTypeCannotInterceptTheMutationSelector()
    {
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", """
            #pragma warning disable CS0436
            namespace System
            {
                public static class Environment
                {
                    public static string GetEnvironmentVariable(string name) => "";
                }
            }

            public static class Calculator
            {
                public static int Tested() => 3 + 2;
            }
            """);
        var log = new List<string>();
        var report = await fixture.RunNativeAsync(switched: true, log: log.Add);

        Assert.Equal(Outcome.Passed, report.Baseline.Outcome);
        Assert.Equal(Outcome.Killed, Assert.Single(report.Mutants).Outcome);
        Assert.DoesNotContain(log, line => line.StartsWith("Switched execution ", StringComparison.Ordinal));
    }

    private static object Identity(MutantResult mutant) =>
        new { mutant.Id, mutant.Path, mutant.Line, mutant.Original, mutant.Replacement, mutant.Outcome };

    [Fact]
    public async Task DeferredAttributedBaselineRejectsFailingOriginalBeforeControl()
    {
        using var fixture = new Fixture("Assert.Equal(99, Calculator.Tested());",
            "public static class Calculator { public static int Tested() => 3 + 2; }");
        var log = new List<string>();
        var report = await fixture.RunDeferredAsync(log.Add);
        Assert.Equal(Outcome.TestFailed, report.Baseline.Outcome);
        Assert.Empty(report.Mutants);
        Assert.DoesNotContain(log, line => line.StartsWith("Coverage test phase:", StringComparison.Ordinal));
        var stopped = log.IndexOf("Attributed compiler stopped before switched control.");
        var restored = log.IndexOf("Restored original attributed build before baseline tests.");
        Assert.True(stopped >= 0 && restored > stopped && log.IndexOf("Baseline: TestFailed") > restored,
            string.Join(Environment.NewLine, log));
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task FailingBaselineStopsBeforeRunningMutants()
    {
        using var fixture = new Fixture("Assert.Equal(99, Calculator.Tested());");
        var report = await fixture.RunNativeAsync();

        Assert.Equal(Outcome.TestFailed, report.Baseline.Outcome);
        Assert.Empty(report.Mutants);
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task UnsupportedConditionalCompilationDoesNotProduceFalseSurvivors()
    {
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", Source + """

            #if false
            public class Disabled { public int Add() => 3 + 2; }
            #endif
            """);
        var report = await fixture.RunNativeAsync();

        Assert.Equal(Outcome.Passed, report.Baseline.Outcome);
        Assert.Equal(Outcome.RunnerError, report.Error?.Outcome);
        Assert.Empty(report.Mutants);
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task TestHostExitIsARunnerError()
    {
        using var fixture = new Fixture("System.Environment.Exit(42);");
        var report = await fixture.RunNativeAsync();

        Assert.Equal(Outcome.RunnerError, report.Baseline.Outcome);
        Assert.Empty(report.Mutants);
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task DeadlineExpiryIsATimeout()
    {
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());");
        var report = await fixture.RunNativeAsync(timeout: TimeSpan.FromMilliseconds(1));

        Assert.Equal(Outcome.TimedOut, report.Baseline.Outcome);
        Assert.Empty(report.Mutants);
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task CancelingAnActiveRunStopsItAndPreservesInputs()
    {
        using var cancellation = new CancellationTokenSource();
        using var markerDirectory = new TemporaryDirectory();
        var marker = Path.Combine(markerDirectory.Directory.FullName, "started");
        using var fixture = new Fixture($$"""
            System.IO.File.WriteAllText({{System.Text.Json.JsonSerializer.Serialize(marker)}}, "");
            System.Threading.Thread.Sleep(System.TimeSpan.FromMinutes(10));
            """);
        var run = fixture.RunNativeAsync(cancellation.Token);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            while (!File.Exists(marker))
            {
                if (run.IsCompleted)
                {
                    var report = await run;
                    Assert.Fail($"Run ended before the test started: {report.Baseline}");
                }
                await Task.Delay(50, deadline.Token);
            }
        }
        finally
        {
            cancellation.Cancel();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await run.WaitAsync(TimeSpan.FromSeconds(15)));
        fixture.AssertInputsUnchanged();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("rmut-fixture-");
        private readonly RunOptions options;
        private readonly Dictionary<string, string> inputs;

        public Fixture(string assertion, string source = Source, string? testSource = null)
        {
            inputs = new()
            {
                ["Directory.Build.props"] = """
                    <Project>
                      <PropertyGroup>
                        <TargetFramework>net10.0</TargetFramework>
                        <NuGetAudit>false</NuGetAudit>
                      </PropertyGroup>
                    </Project>
                    """,
                ["prod/Calculator.csproj"] = """<Project Sdk="Microsoft.NET.Sdk" />""",
                ["prod/Calculator.cs"] = source,
                ["test/Calculator.Tests.csproj"] = """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>
                      <ItemGroup>
                        <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                        <PackageReference Include="xunit" Version="2.9.3" />
                        <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
                        <ProjectReference Include="../prod/Calculator.csproj" />
                      </ItemGroup>
                    </Project>
                    """,
                ["test/CalculatorTests.cs"] = testSource ?? $$"""
                    using Xunit;
                    public sealed class CalculatorTests
                    {
                        [Fact]
                        public void Check()
                        {
                            {{assertion}}
                        }
                    }
                    """
            };

            foreach (var (relative, content) in inputs)
            {
                var path = Path.Combine(root.FullName, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content);
            }

            options = new RunOptions(Path.Combine(root.FullName, "prod/Calculator.csproj"),
                Path.Combine(root.FullName, "test/Calculator.Tests.csproj"), null);
        }

        public Task<RunReport> RunAsync(CancellationToken cancellation = default, TimeSpan? timeout = null) =>
            new ManagedReferenceRunner(options, timeout ?? TimeSpan.FromMinutes(2), _ => { }).RunAsync(cancellation);

        public Task<RunReport> RunNativeAsync(CancellationToken cancellation = default, TimeSpan? timeout = null,
            bool switched = false, Action<string>? log = null, string? switchedTestAssembly = null,
            OutcomeCacheOptions? outcomeCache = null, bool attributeCoverage = false) =>
            NativeRunner.RunAsync(options with
                { Switched = switched, SwitchedTestAssembly = switchedTestAssembly, OutcomeCache = outcomeCache, AttributeCoverage = attributeCoverage },
                timeout ?? TimeSpan.FromMinutes(2),
                log ?? (_ => { }), cancellation);

        public Task<RunReport> RunDeferredAsync(Action<string> log) =>
            NativeRunner.RunAsync(options with
            {
                Switched = true, SwitchedTestAssembly = "bin/Debug/net10.0/Calculator.Tests.dll",
                AttributeCoverage = true, AllOperators = true, ReuseProjectBuild = true,
                UseProjectCompilerServer = true, SingleBuildNode = true, BaselineAfterBuild = true,
                MutateFile = Path.Combine(root.FullName, "prod/Calculator.cs")
            }, TimeSpan.FromMinutes(5), log, default);

        public void AssertInputsUnchanged()
        {
            Assert.Equal(inputs.Count, root.GetFiles("*", SearchOption.AllDirectories).Length);
            foreach (var (path, content) in inputs)
                Assert.Equal(content, File.ReadAllText(Path.Combine(root.FullName, path)));
        }

        public void Dispose() => root.Delete(recursive: true);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public DirectoryInfo Directory { get; } = System.IO.Directory.CreateTempSubdirectory("rmut-marker-");
        public void Dispose() => Directory.Delete(recursive: true);
    }
}
