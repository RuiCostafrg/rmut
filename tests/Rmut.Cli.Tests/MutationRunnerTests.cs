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

    [Theory]
    [InlineData(null, true, false, 1)]
    [InlineData("bin/Debug/net10.0/Calculator.Tests.dll", true, false, 1)]
    [InlineData("bin/Debug/net10.0/Calculator.Tests.dll", true, true, 1)]
    [InlineData("bin/Debug/net10.0/Calculator.Tests.dll", true, true, 2)]
    [InlineData("bin/Debug/net10.0/Missing.Tests.dll", false, false, 1)]
    public async Task SwitchedExecutionMatchesFreshWithInitializationAndIsolatedState(
        string? assembly, bool expectSwitched, bool reuseBaselineBuild, int switchedWorkers)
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
                public static readonly int UnsupportedInitializer = 4 + 2;
                public static readonly int Initialized = Add(3, 2);
                private static int calls;
                public static int Add(int left, int right) => left + right;
                public static bool Untested(int value) => value > 0;
                public static int Next() => System.Threading.Interlocked.Increment(ref calls);
                public const int UnsupportedConstant = 3 * 0;
            }
            """);
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync();
        var switched = await fixture.RunNativeAsync(switched: true, log: log.Add, switchedTestAssembly: assembly,
            reuseBaselineBuild: reuseBaselineBuild, switchedWorkers: switchedWorkers);

        Assert.Equal(Outcome.Passed, switched.Baseline.Outcome);
        Assert.Equal(fresh.Mutants.Select(Identity), switched.Mutants.Select(Identity));
        Assert.Collection(switched.Mutants,
            mutant => Assert.Equal(Outcome.Survived, mutant.Outcome),
            mutant => Assert.Equal(Outcome.Killed, mutant.Outcome),
            mutant => Assert.Equal(Outcome.Survived, mutant.Outcome),
            mutant => Assert.Equal(Outcome.BuildFailed, mutant.Outcome));
        Assert.Equal(reuseBaselineBuild, log.Contains("Incremental switched build ready."));
        Assert.Equal(switchedWorkers == 2, log.Contains("Switched control completed with a speculative mutant."));
        string[] expectedExecutions = expectSwitched
            ? [$"Switched execution {switched.Mutants[1].Id}", $"Switched execution {switched.Mutants[2].Id}"]
            : [];
        Assert.Equal(expectedExecutions, log.Where(line => line.StartsWith("Switched execution ", StringComparison.Ordinal)));
        fixture.AssertInputsUnchanged();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task CompilerReplayUsesSimpleProjectsAndFallsBackForBuildOverrides(bool simpleProjects, bool addsSourceDuringBaseline)
    {
        var assertion = addsSourceDuringBaseline ? """
            var output = System.IO.Path.GetDirectoryName(typeof(CalculatorTests).Assembly.Location)!;
            var source = System.IO.Path.Combine(output, "../../../../prod/AddedDuringBaseline.cs");
            System.IO.File.WriteAllText(source, "internal class AddedDuringBaseline { }");
            Assert.Equal(5, Calculator.Tested());
            """ : "Assert.Equal(5, Calculator.Tested());";
        using var fixture = new Fixture(assertion, """
            public static class Calculator
            {
                public static int Tested() => 3 + 2;
            }
            """, simpleProjects: simpleProjects);
        var log = new List<string>();
        var report = await fixture.RunNativeAsync(switched: true, log: log.Add,
            switchedTestAssembly: "bin/Debug/net10.0/Calculator.Tests.dll", reuseBaselineBuild: true,
            useCompilerServer: true, replayCompiler: true);

        Assert.True(report.Baseline.Outcome == Outcome.Passed, report.Baseline.Details);
        var mutant = Assert.Single(report.Mutants);
        Assert.Equal(Outcome.Killed, mutant.Outcome);
        Assert.Contains($"Switched execution {mutant.Id}", log);
        Assert.True((simpleProjects && !addsSourceDuringBaseline) ==
            log.Contains("Production sources read from the original build."),
            string.Join(Environment.NewLine, log));
        Assert.True(simpleProjects == log.Contains("Incremental compiler replay ready."),
            string.Join(Environment.NewLine, log));
        fixture.AssertInputsUnchanged();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task GuardedOriginalBaselinePreservesResultsAndProjectHooks(bool assertionFails, bool projectHook)
    {
        using var proof = new TemporaryDirectory();
        var logPath = Path.Combine(proof.Directory.FullName, "tests.txt");
        var hookPath = Path.Combine(proof.Directory.FullName, "hook.txt");
        using var fixture = new Fixture($$"""
            System.IO.File.AppendAllLines({{System.Text.Json.JsonSerializer.Serialize(logPath)}},
                new[] { $"{typeof(CalculatorTests).Assembly.GetName().Name}:{testCase}" });
            Assert.Equal({{(assertionFails ? 6 : 5)}}, Calculator.Tested());
            """, """
            public static class Calculator
            {
                public static int Tested() => 3 + 2;
            }
            """, projectHook ? $$"""
            <Project>
              <Target Name="RecordProjectTest" BeforeTargets="VSTest">
                <WriteLinesToFile File="{{System.Security.SecurityElement.Escape(hookPath)}}" Lines="project" />
              </Target>
            </Project>
            """ : null, simpleProjects: true, auditedTestPackages: true);

        // The outer SDK test runner injects its own artifact directory into this process.
        string[] runnerVariables = ["VSTEST_ARTIFACTS_DIRECTORY", "VSTEST_DOTNET_ROOT_PATH",
            "VSTEST_DOTNET_ROOT_ARCHITECTURE", "VSTEST_TEST_SESSION_CORRELATION_ID"];
        var inherited = runnerVariables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in inherited.Keys)
                Environment.SetEnvironmentVariable(name, null);
            foreach (var direct in new[] { false, true })
            {
                File.Delete(logPath);
                File.Delete(hookPath);
                var (baseline, usedDirect, rejection) = await fixture.RunBaselineAsync(direct);
                Assert.Equal(assertionFails ? Outcome.TestFailed : Outcome.Passed, baseline.Outcome);
                Assert.Equal(new[] { "Calculator.Tests:first", "Calculator.Tests:second" },
                    File.ReadAllLines(logPath).Order(StringComparer.Ordinal));
                Assert.Equal(projectHook, File.Exists(hookPath));
                if (!direct || projectHook)
                    Assert.False(usedDirect);
                else if (Environment.GetEnvironmentVariable("RMUT_REQUIRE_GUARDED_BASELINE_TEST") == "1")
                    Assert.True(usedDirect, rejection ?? baseline.Details);
            }
        }
        finally
        {
            foreach (var (name, value) in inherited)
                Environment.SetEnvironmentVariable(name, value);
        }

        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task FailedSharedCompilationRetriesTheOriginalBuildInACleanWorkspace()
    {
        using var proof = new TemporaryDirectory();
        var attempted = Path.Combine(proof.Directory.FullName, "attempted");
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", """
            public static class Calculator
            {
                public static int Tested() => 3 + 2;
            }
            """, $$"""
            <Project>
              <Target Name="RejectSharedCompilation" BeforeTargets="CoreCompile">
                <Error Condition="Exists('$(IntermediateOutputPath)shared-attempt')" Text="Workspace was reused." />
                <WriteLinesToFile Condition="'$(SharedCompilationId)' != ''"
                    File="$(IntermediateOutputPath)shared-attempt" Lines="shared" />
                <WriteLinesToFile Condition="'$(SharedCompilationId)' != ''"
                    File="{{System.Security.SecurityElement.Escape(attempted)}}" Lines="shared" />
                <Error Condition="'$(SharedCompilationId)' != ''" Text="No shared compilation for this project." />
              </Target>
            </Project>
            """);
        var report = await fixture.RunNativeAsync(switched: true,
            switchedTestAssembly: "bin/Debug/net10.0/Calculator.Tests.dll", reuseBaselineBuild: true, useCompilerServer: true);

        Assert.True(File.Exists(attempted));
        Assert.Equal(Outcome.Passed, report.Baseline.Outcome);
        Assert.Equal(Outcome.Killed, Assert.Single(report.Mutants).Outcome);
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task FailedSwitchedControlDiscardsSpeculativeResult()
    {
        using var fixture = new Fixture("""
            const string selectorPrefix = "RMUT_MUTANT_";
            var selectorBytes = System.Text.Encoding.Unicode.GetBytes(selectorPrefix);
            var assembly = System.IO.File.ReadAllBytes(typeof(Calculator).Assembly.Location);
            if (System.MemoryExtensions.IndexOf<byte>((System.ReadOnlySpan<byte>)assembly, selectorBytes) >= 0)
            {
                var names = System.Environment.GetEnvironmentVariables().Keys;
                Assert.Contains(System.Linq.Enumerable.Cast<string>(names),
                    name => name.StartsWith(selectorPrefix, System.StringComparison.Ordinal));
                return;
            }

            Assert.Equal(5, Calculator.Tested());
            """, """
            public static class Calculator
            {
                public static int Tested() => 3 + 2;
            }
            """);
        var log = new List<string>();
        var report = await fixture.RunNativeAsync(switched: true, log: log.Add,
            switchedTestAssembly: "bin/Debug/net10.0/Calculator.Tests.dll", reuseBaselineBuild: true, switchedWorkers: 2, useCompilerServer: true,
            baselineBuild: BaselineBuildMode.SeparateRestore);

        Assert.Contains("Baseline build mode: SeparateRestore", log);
        Assert.Equal(Outcome.Passed, report.Baseline.Outcome);
        Assert.Equal(Outcome.Killed, Assert.Single(report.Mutants).Outcome);
        Assert.Contains("Switched build unavailable. Using fresh execution.", log);
        Assert.DoesNotContain(log, line => line.StartsWith("Switched execution ", StringComparison.Ordinal));
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task FailedIncrementalBuildRetriesInACleanWorkspace()
    {
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", """
            public static class Calculator
            {
                public static int Tested() => 3 + 2;
            }
            """, """
            <Project>
              <Target Name="RequireCleanBuild" BeforeTargets="CoreCompile">
                <Error Condition="Exists('$(IntermediateOutputPath)built')" Text="Clean build required." />
                <WriteLinesToFile File="$(IntermediateOutputPath)built" Lines="built" />
              </Target>
            </Project>
            """);
        var log = new List<string>();
        var report = await fixture.RunNativeAsync(switched: true, log: log.Add,
            switchedTestAssembly: "bin/Debug/net10.0/Calculator.Tests.dll", reuseBaselineBuild: true);

        Assert.Equal(Outcome.Passed, report.Baseline.Outcome);
        var mutant = Assert.Single(report.Mutants);
        Assert.Equal(Outcome.Killed, mutant.Outcome);
        Assert.Contains("Switched build ready.", log);
        Assert.Contains($"Switched execution {mutant.Id}", log);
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

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("rmut-fixture-");
        private readonly RunOptions options;
        private readonly Dictionary<string, string> inputs;

        public Fixture(string assertion, string source = Source, string? buildTargets = null, bool simpleProjects = false,
            bool auditedTestPackages = false)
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
                ["test/CalculatorTests.cs"] = $$"""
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

            if (simpleProjects)
            {
                inputs.Remove("Directory.Build.props");
                inputs["prod/Calculator.csproj"] = """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                    </Project>
                    """;
                inputs["test/Calculator.Tests.csproj"] = inputs["test/Calculator.Tests.csproj"].Replace(
                    "<PropertyGroup>", "<PropertyGroup><TargetFramework>net10.0</TargetFramework>", StringComparison.Ordinal);
            }

            if (auditedTestPackages)
            {
                inputs["test/CalculatorTests.cs"] = inputs["test/CalculatorTests.cs"]
                    .Replace("[Fact]", "[Theory, InlineData(\"first\"), InlineData(\"second\")]", StringComparison.Ordinal)
                    .Replace("void Check()", "void Check(string testCase)", StringComparison.Ordinal);
                inputs["test/Calculator.Tests.csproj"] = inputs["test/Calculator.Tests.csproj"]
                    .Replace("17.14.1", "18.12.0", StringComparison.Ordinal)
                    .Replace("3.1.4", "3.1.5", StringComparison.Ordinal);
            }

            if (buildTargets is not null)
                inputs.Add("Directory.Build.targets", buildTargets);

            foreach (var (relative, content) in inputs)
            {
                var path = Path.Combine(root.FullName, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content);
            }

            options = new RunOptions(Path.Combine(root.FullName, "prod/Calculator.csproj"),
                Path.Combine(root.FullName, "test/Calculator.Tests.csproj"), null);
        }

        public async Task<(RunResult Result, bool UsedDirect, string? Rejection)> RunBaselineAsync(bool direct)
        {
            await using var session = new EvaluationSession(options with
            {
                Switched = true, SwitchedTestAssembly = "bin/Debug/net10.0/Calculator.Tests.dll",
                ReuseBaselineBuild = true, UseCompilerServer = true, ReplayCompiler = true,
                BaselineBuild = BaselineBuildMode.SeparateRestore, DirectBaselineTest = direct
            }, TimeSpan.FromMinutes(2), CancellationToken.None);
            var result = await session.BaselineAsync(CancellationToken.None);
            return (result, session.UsedDirectBaselineTest, session.DirectBaselineTestRejection ?? session.CompilerReplayRejection);
        }

        public Task<RunReport> RunAsync(CancellationToken cancellation = default, TimeSpan? timeout = null) =>
            new ManagedReferenceRunner(options, timeout ?? TimeSpan.FromMinutes(2), _ => { }).RunAsync(cancellation);

        public Task<RunReport> RunNativeAsync(CancellationToken cancellation = default, TimeSpan? timeout = null,
            bool switched = false, Action<string>? log = null, string? switchedTestAssembly = null,
            bool reuseBaselineBuild = false, int switchedWorkers = 1, bool useCompilerServer = false,
            BaselineBuildMode baselineBuild = BaselineBuildMode.Default, bool replayCompiler = false) =>
            NativeRunner.RunAsync(options with
            {
                Switched = switched, SwitchedTestAssembly = switchedTestAssembly, ReuseBaselineBuild = reuseBaselineBuild,
                SwitchedWorkers = switchedWorkers, UseCompilerServer = useCompilerServer, BaselineBuild = baselineBuild, ReplayCompiler = replayCompiler
            },
                timeout ?? TimeSpan.FromMinutes(2),
                log ?? (_ => { }), cancellation);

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
