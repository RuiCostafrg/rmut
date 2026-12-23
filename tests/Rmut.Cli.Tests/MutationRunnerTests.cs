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

    // The fixture declares types outside a namespace, so this rule breaks every build that runs analyzers.
    private const string FailingRule = "[*.cs]\ndotnet_diagnostic.CA1050.severity = error\n";
    private const string AnalyzersOff = "Original build: code analyzers off, one MSBuild node.";

    private static IDisposable OutsideTheTestBuild() => new Variables(("MSBuildExtensionsPath", null), ("MSBuildSDKsPath", null));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyTheOriginalBuildSkipsAnalyzers(bool compilerServer)
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());");
        fixture.Add("prod/.editorconfig", FailingRule);
        var log = new List<string>();

        var normal = await fixture.RunReusedAsync(skipAnalyzers: false, compilerServer, _ => { });
        var report = await fixture.RunReusedAsync(skipAnalyzers: true, compilerServer, log.Add);

        Assert.Equal(Outcome.BuildFailed, normal.Baseline.Outcome);
        Assert.Equal(Outcome.Passed, report.Baseline.Outcome);
        Assert.Single(log, line => line == AnalyzersOff);
        Assert.NotEmpty(report.Mutants);
        Assert.All(report.Mutants, mutant => Assert.Equal(Outcome.BuildFailed, mutant.Outcome));
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task ProjectsWithoutMutantsAreNotBuiltAgainForAnalyzers()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());");
        fixture.Add("test/.editorconfig", FailingRule);
        var log = new List<string>();

        var report = await fixture.RunReusedAsync(skipAnalyzers: true, compilerServer: false, log.Add);

        // Compiling the test project again, with analyzers, would have failed this build.
        Assert.Contains("MSBuild reused baseline build for switched project.", log);
        Assert.Contains(report.Mutants, mutant => mutant.Outcome == Outcome.Killed);
    }

    [Fact]
    public async Task ProjectsThatMustCompileAgainRunAnalyzers()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());");
        fixture.Add("test/.editorconfig", FailingRule);
        // Without a separate reference assembly, every change of the production assembly reaches the test project.
        fixture.Add("Directory.Build.targets", "<Project><PropertyGroup><ProduceReferenceAssembly>false</ProduceReferenceAssembly></PropertyGroup></Project>");
        var log = new List<string>();

        var report = await fixture.RunReusedAsync(skipAnalyzers: true, compilerServer: false, log.Add);

        Assert.Contains(AnalyzersOff, log);
        Assert.DoesNotContain("MSBuild reused baseline build for switched project.", log);
        Assert.All(report.Mutants, mutant => Assert.Equal(Outcome.BuildFailed, mutant.Outcome));
    }

    [Theory]
    [InlineData(120, true)]
    [InlineData(20, false)]
    public async Task CompilerRestartsOnlyAfterALargeProjectWithoutOriginalAnalyzers(int files, bool restarts)
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());");
        for (var index = 0; index < files; index++)
            fixture.Add($"prod/Extra{index}.cs", $"internal static class Extra{index};");
        var log = new List<string>();

        var normal = await fixture.RunReusedAsync(skipAnalyzers: false, compilerServer: true, _ => { });
        var report = await fixture.RunReusedAsync(skipAnalyzers: true, compilerServer: true, log.Add);

        Assert.Contains("MSBuild private baseline compiler stopped before tests.", log);
        Assert.Contains("MSBuild reused baseline build for switched project.", log);
        Assert.Equal(restarts ? ["Private compiler restarted after Calculator."] : [],
            log.Where(line => line.StartsWith("Private compiler restarted", StringComparison.Ordinal)));
        Assert.Equal(normal.Mutants.Select(mutant => (mutant.Id, mutant.Outcome)),
            report.Mutants.Select(mutant => (mutant.Id, mutant.Outcome)));
    }

    [Fact]
    public async Task AnalyzerErrorOnlyInInstrumentedCodeWithoutOriginalAnalyzersKeepsOutcomes()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());");
        // A method may have no branch. The original code has none, and each mutant switch adds one.
        fixture.Add("prod/.editorconfig", "[*.cs]\ndotnet_diagnostic.CA1502.severity = error\n");
        fixture.Add("prod/CodeMetricsConfig.txt", "CA1502(Method): 1\n");
        fixture.Add("Directory.Build.targets", "<Project><ItemGroup><AdditionalFiles Include=\"CodeMetricsConfig.txt\" Condition=\"Exists('CodeMetricsConfig.txt')\" /></ItemGroup></Project>");
        List<string> normalLog = [], log = [];

        var normal = await fixture.RunReusedAsync(skipAnalyzers: false, compilerServer: false, normalLog.Add);
        var report = await fixture.RunReusedAsync(skipAnalyzers: true, compilerServer: false, log.Add);

        Assert.Equal(Outcome.Passed, normal.Baseline.Outcome);
        Assert.Contains(AnalyzersOff, log);
        foreach (var lines in new[] { normalLog, log })
        {
            Assert.Contains(lines, line => line.StartsWith("Incremental switched MSBuild failed: ", StringComparison.Ordinal) && line.Contains("CA1502", StringComparison.Ordinal));
            Assert.Contains("Switched build unavailable. Using fresh execution.", lines);
        }
        Assert.Contains(report.Mutants, mutant => mutant.Outcome == Outcome.Killed);
        Assert.Equal(normal.Mutants.Select(mutant => (mutant.Id, mutant.Outcome)),
            report.Mutants.Select(mutant => (mutant.Id, mutant.Outcome)));
    }

    [Fact]
    public async Task SkippingOriginalAnalyzersKeepsOutcomes()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());");
        var log = new List<string>();

        var normal = await fixture.RunReusedAsync(skipAnalyzers: false, compilerServer: false, _ => { });
        var report = await fixture.RunReusedAsync(skipAnalyzers: true, compilerServer: false, log.Add);

        Assert.Contains(AnalyzersOff, log);
        Assert.Contains("MSBuild reused baseline build for switched project.", log);
        Assert.Contains(report.Mutants, mutant => mutant.Outcome == Outcome.Killed);
        Assert.Equal(normal.Mutants.Select(mutant => (mutant.Id, mutant.Outcome)),
            report.Mutants.Select(mutant => (mutant.Id, mutant.Outcome)));
    }

    [Theory]
    [InlineData("prod/Calculator.csproj.user", "<Project><PropertyGroup><RunAnalyzers>true</RunAnalyzers></PropertyGroup></Project>")]
    [InlineData("Directory.Build.targets", "<Project><PropertyGroup><RunAnalyzersDuringBuild>true</RunAnalyzersDuringBuild></PropertyGroup></Project>")]
    [InlineData(null, "RunAnalyzers")]
    [InlineData(null, "runanalyzersduringbuild")]
    public async Task ChosenAnalyzerSettingKeepsTheNormalBuild(string? file, string content)
    {
        using var outside = OutsideTheTestBuild();
        using var chosen = new Variables(file is null ? [(content, "true")] : []);
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());");
        fixture.Add("prod/.editorconfig", FailingRule);
        if (file is not null)
            fixture.Add(file, content);
        var log = new List<string>();

        var report = await fixture.RunReusedAsync(skipAnalyzers: true, compilerServer: false, log.Add);

        Assert.Equal(Outcome.BuildFailed, report.Baseline.Outcome);
        Assert.Contains("CA1050", report.Baseline.Details);
        Assert.Single(log, line => line.StartsWith("Original build: using the normal build. ", StringComparison.Ordinal));
        Assert.DoesNotContain(AnalyzersOff, log);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompileErrorFailsTheBaselineWithoutAnalyzers(bool compilerServer)
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Missing());");
        var log = new List<string>();

        var report = await fixture.RunReusedAsync(skipAnalyzers: true, compilerServer, log.Add);

        Assert.Equal(Outcome.BuildFailed, report.Baseline.Outcome);
        Assert.Contains("CS0117", report.Baseline.Details);
        Assert.Contains(AnalyzersOff, log);
        Assert.Empty(report.Mutants);
    }

    [Theory]
    [InlineData("a.props", "<Project><Import Project=\"$(MSBuildThisFileDirectory)b.props\" /></Project>", true)]
    [InlineData("a.props", "<Project><Import Project=\"$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))\" /></Project>", true)]
    [InlineData("a.csproj", "<Project><Import Project=\"$(MSBuildToolsPath)\\Microsoft.CSharp.targets\" /></Project>", true)]
    [InlineData("a.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />", true)]
    [InlineData("a.props", "<Project><Import Project=\"/elsewhere/b.props\" /></Project>", false)]
    [InlineData("a.props", "<Project><Import Project=\"../b.props\" /></Project>", false)]
    [InlineData("a.props", "<Project><Import Project=\"$(Somewhere)/b.props\" /></Project>", false)]
    [InlineData("a.props", "<Project><Import Project=\"settings.xml\" /></Project>", false)]
    [InlineData("a.csproj", "<Project Sdk=\"Company.Sdk/1.0.0\" />", false)]
    [InlineData("a.csproj", "<Project><Sdk Name=\"Company.Sdk\" /></Project>", false)]
    [InlineData("a.props", "<Project><PropertyGroup><CustomAfterMicrosoftCommonTargets>x</CustomAfterMicrosoftCommonTargets></PropertyGroup></Project>", false)]
    [InlineData("a.props", "<Project>", false)]
    [InlineData("Directory.Build.rsp", "-p:Setting=true", false)]
    [InlineData("a.csproj.BuildWithSkipAnalyzers", "", false)]
    [InlineData("global.json", "{ \"msbuild-sdks\": { \"Company.Sdk\": \"1.0.0\" } }", false)]
    public void AnalyzersStayOnWhenAnImportCannotBeFollowed(string file, string content, bool accepted)
    {
        using var outside = OutsideTheTestBuild();
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Directory.FullName, file), content);

        Assert.Equal(accepted, OriginalBuildGuard.CheckInputs(directory.Directory.FullName) is null);
    }

    [Theory]
    [InlineData("<Project />", "test/Test.csproj", true)]
    [InlineData("<Project><PropertyGroup><RunAnalyzers>true</RunAnalyzers></PropertyGroup></Project>", "test/Test.csproj", false)]
    [InlineData("<Project />", "test/Other.csproj", false)]
    public void AnalyzersStayOnWhenAPackageSetsThem(string content, string testProject, bool accepted)
    {
        using var directory = new TemporaryDirectory();
        var root = directory.Directory.FullName;
        Directory.CreateDirectory(Path.Combine(root, "packages/tool/1.0.0/build"));
        Directory.CreateDirectory(Path.Combine(root, "test/obj"));
        File.WriteAllText(Path.Combine(root, "packages/tool/1.0.0/build/tool.targets"), content);
        File.WriteAllText(Path.Combine(root, "test/obj/project.assets.json"), $$"""
            {
              "libraries": { "tool/1.0.0": { "type": "package", "path": "tool/1.0.0", "files": ["build/tool.targets", "lib/tool.dll"] } },
              "packageFolders": { "{{root}}/packages/": {} },
              "project": { "restore": { "projectPath": "{{root}}/test/Test.csproj" } }
            }
            """);

        Assert.Equal(accepted, OriginalBuildGuard.CheckPackages(root, Path.Combine(root, testProject)) is null);
    }

    [Theory]
    [InlineData(true, "--execution", "switched", "--switched-project-build", "reuse-baseline")]
    [InlineData(false, "--execution", "switched")]
    [InlineData(false, "--execution", "switched", "--switched-test-assembly", "bin/T.dll", "--switched-compiler", "private-server-replay")]
    public void SkippingOriginalAnalyzersNeedsTheReusedProjectBuild(bool valid, params string[] others)
    {
        string[] basic = ["run", "--project", "a.csproj", "--test-project", "b.csproj", .. others];

        Assert.True(RunOptions.TryParse(basic, out var options));
        Assert.False(options.SkipOriginalAnalyzers);
        Assert.Equal(valid, RunOptions.TryParse([.. basic, "--switched-original-build", "without-analyzers"], out options));
        Assert.Equal(valid, options?.SkipOriginalAnalyzers ?? false);
    }

    private sealed class Variables : IDisposable
    {
        private readonly (string Name, string? Value)[] previous;

        public Variables(params (string Name, string? Value)[] values)
        {
            previous = [.. values.Select(value => (value.Name, Environment.GetEnvironmentVariable(value.Name)))];
            foreach (var (name, value) in values)
                Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose()
        {
            foreach (var (name, value) in previous)
                Environment.SetEnvironmentVariable(name, value);
        }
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

        public Task<RunReport> RunReusedAsync(bool skipAnalyzers, bool compilerServer, Action<string> log) =>
            NativeRunner.RunAsync(options with { Switched = true, ReuseProjectBuild = true,
                UseProjectCompilerServer = compilerServer, SkipOriginalAnalyzers = skipAnalyzers },
                TimeSpan.FromMinutes(2), log, default);

        public void Add(string relative, string content)
        {
            inputs.Add(relative, content);
            File.WriteAllText(Path.Combine(root.FullName, relative), content);
        }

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
