using System.Runtime.InteropServices;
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
    public void WorkspacePathsFollowLinksInEveryParent()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var files = new TemporaryDirectory();
        var root = Workspace.RealPath(files.Directory.FullName);
        var target = Directory.CreateDirectory(Path.Combine(root, "real", "inner", "work")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(root, "outer"), "real");
        Directory.CreateSymbolicLink(Path.Combine(root, "chained"), Path.Combine(root, "outer", "inner"));

        Assert.Equal(target, Workspace.RealPath(Path.Combine(root, "outer", "inner", "work")));
        Assert.Equal(target, Workspace.RealPath(Path.Combine(root, "chained", "work")));
        Assert.Equal(target, Workspace.RealPath(target));
    }

    [Fact]
    public void InstallationListingNoticesChangedAddedAndRenamedFiles()
    {
        using var files = new TemporaryDirectory();
        var nested = Directory.CreateDirectory(Path.Combine(files.Directory.FullName, "sdk", "tools"));
        var file = Path.Combine(nested.FullName, "tool.dll");
        File.WriteAllText(file, "one");
        var written = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, written);

        string List()
        {
            var parts = new List<string>();
            OutcomeCache.AddListing("sdk", new DirectoryInfo(files.Directory.FullName), parts.Add, default);
            return string.Join('\n', parts);
        }

        var original = List();
        Assert.Equal(original, List());
        File.WriteAllText(file, "two");
        Assert.NotEqual(original, List());
        File.WriteAllText(file, "longer");
        File.SetLastWriteTimeUtc(file, written);
        Assert.NotEqual(original, List());
        File.WriteAllText(file, "one");
        File.SetLastWriteTimeUtc(file, written);
        Assert.Equal(original, List());
        File.Move(file, file + ".bak");
        Assert.NotEqual(original, List());
        File.Move(file + ".bak", file);
        File.WriteAllText(Path.Combine(nested.FullName, "extra.dll"), "");
        Assert.NotEqual(original, List());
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
            mutant => Assert.Equal(Outcome.Survived, mutant.Outcome),
            mutant => Assert.Equal(Outcome.BuildFailed, mutant.Outcome));
        string[] expectedExecutions = expectSwitched
            ? [.. switched.Mutants.Take(3).Select(mutant => $"Switched execution {mutant.Id}")]
            : [];
        Assert.Equal(expectedExecutions, log.Where(line => line.StartsWith("Switched execution ", StringComparison.Ordinal)));
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task RelationalAlternativesMatchInManagedFreshAndSwitchedRuns()
    {
        using var fixture = new Fixture("""
            Assert.False(Calculator.Less(0));
            Assert.True(Calculator.LessOrEqual(-1));
            Assert.True(Calculator.Greater(1));
            Assert.True(Calculator.GreaterOrEqual(0));
            """, """
            // 😀
            public static class Calculator
            {
                public static bool Less(int value) => value < 0;
                public static bool LessOrEqual(int value) => value <= 0;
                public static bool Greater(int value) => value > 0;
                public static bool GreaterOrEqual(int value) => value >= 0;
            }
            """);

        var log = new List<string>();
        var reference = await fixture.RunAsync();
        var fresh = await fixture.RunNativeAsync();
        var switched = await fixture.RunNativeAsync(switched: true, log: log.Add);

        Assert.All(new[] { reference, fresh, switched }, report =>
            Assert.Equal(Outcome.Passed, report.Baseline.Outcome));
        Assert.Equal(reference.Mutants.Select(Identity), fresh.Mutants.Select(Identity));
        Assert.Equal(fresh.Mutants.Select(Identity), switched.Mutants.Select(Identity));
        Assert.Equal(new[]
        {
            ("<", ">", Outcome.Survived), ("<", "<=", Outcome.Killed),
            ("<=", ">", Outcome.Killed), ("<=", "<", Outcome.Survived),
            (">", "<", Outcome.Killed), (">", ">=", Outcome.Survived),
            (">=", "<", Outcome.Killed), (">=", ">", Outcome.Killed)
        }, switched.Mutants.Select(mutant => (mutant.Original, mutant.Replacement, mutant.Outcome)));
        Assert.Equal(8, switched.Mutants.Select(mutant => mutant.Id).Distinct().Count());
        Assert.Equal(switched.Mutants.Select(mutant => $"Switched execution {mutant.Id}"),
            log.Where(line => line.StartsWith("Switched execution ", StringComparison.Ordinal)));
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

    [Theory]
    [InlineData("linux-x64", "linux")]
    [InlineData("ubuntu.25.10-x64", "linux")]
    [InlineData("linux-musl-x64", "linux-musl")]
    [InlineData("alpine.3.22-x64", "linux-musl")]
    public void DistributionRuntimesMatchThePortableEngine(string runtimeIdentifier, string linuxSystem)
    {
        var system = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : linuxSystem;
        var architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

        Assert.Equal($"{system}-{architecture}", NativeRunner.PortableRid(runtimeIdentifier));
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

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task CompilerReplayReportsKillsAndSurvivorsInEveryOrder(bool separateRestore, bool standalone, bool beforeBaseline)
    {
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", ReplayableSource, replayable: true);
        var log = new List<string>();
        var report = await fixture.RunReplayAsync(log.Add, separateRestore, standalone, beforeBaseline);

        Assert.True(report.Baseline.Outcome == Outcome.Passed, string.Join('\n', log));
        Assert.Equal([Outcome.Killed, Outcome.Survived], report.Mutants.Select(mutant => mutant.Outcome));
        AssertLogged(log, "Switched compiler replay used.");
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task ReplayBeforeAFailingBaselineReportsNoMutants()
    {
        using var fixture = new Fixture("Assert.Equal(99, Calculator.Tested());", ReplayableSource, replayable: true);
        var log = new List<string>();
        var report = await fixture.RunReplayAsync(log.Add, separateRestore: true, standalone: false, beforeBaseline: true);

        Assert.Equal(Outcome.TestFailed, report.Baseline.Outcome);
        Assert.Empty(report.Mutants);
        // Otherwise the baseline would have run first and this would prove nothing about its order.
        AssertLogged(log, "Shared compiler replay completed before baseline tests.");
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task ReplayWithConditionalCompilationDoesNotProduceFalseSurvivors()
    {
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", ReplayableSource + """


            #if false
            public class Disabled { public int Add() => 3 + 2; }
            #endif
            """, replayable: true);
        var log = new List<string>();
        var report = await fixture.RunReplayAsync(log.Add, separateRestore: false, standalone: false, beforeBaseline: false);

        Assert.Equal(Outcome.Passed, report.Baseline.Outcome);
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(Outcome.RunnerError, report.Error?.Outcome);
            Assert.Empty(report.Mutants);
        }
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task MutatesOneFileForOneTargetOfMultiTargetedProjects()
    {
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", """
            public static class Calculator
            {
            #if NET10_0
                public static int Tested() => 3 + 2;
            #else
                public static int Tested() => 9 - 4;
            #endif
            }
            """, new Dictionary<string, string>
            {
                ["Directory.Build.props"] = "<Project><PropertyGroup><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>",
                ["prod/Calculator.csproj"] = """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFrameworks>netstandard2.0;net10.0</TargetFrameworks></PropertyGroup>
                    </Project>
                    """,
                ["test/Calculator.Tests.csproj"] = Fixture.TestProject.Replace("<PropertyGroup>",
                    "<PropertyGroup><TargetFrameworks>net9.0;net10.0</TargetFrameworks>", StringComparison.Ordinal),
                ["prod/Other.cs"] = "public static class Other { public static int Value() => 7 + 2; }"
            });
        var report = await fixture.RunNativeAsync(mutateFile: "prod/Calculator.cs", testFramework: "net10.0");

        Assert.True(report.Baseline.Outcome == Outcome.Passed, report.Baseline.Details);
        Assert.True(report.Error is null, report.Error?.Details);
        var mutant = Assert.Single(report.Mutants);
        Assert.Equal(("prod/Calculator.cs", 4, Outcome.Killed), (mutant.Path, mutant.Line, mutant.Outcome));

        report = await fixture.RunNativeAsync(mutateFile: "prod/Missing.cs", testFramework: "net10.0");
        Assert.Equal(Outcome.RunnerError, report.Error?.Outcome);
        Assert.Contains("Missing.cs", report.Error?.Details, StringComparison.Ordinal);
        fixture.AssertInputsUnchanged();
    }

    private const string ReplayableSource = """
        public static class Calculator
        {
            public static int Tested() => 3 + 2;
            public static int Untested() => 3 + 2;
        }
        """;

    // Other systems may fall back to a normal build. The outcomes must be the same there.
    private static void AssertLogged(List<string> log, string line)
    {
        if (OperatingSystem.IsLinux())
            Assert.True(log.Contains(line), string.Join('\n', log));
    }

    [Fact]
    public async Task DiscoversOnlyActiveAuthoredCompilerInputs()
    {
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", """
            #define LOCAL
            #if DEBUG && NET10_0 && LOCAL && BUILD_SYMBOL
            public static class Calculator
            {
                #if MISSING
                😀 This branch is intentionally invalid C#.
                #elif LOCAL
                public static int Tested() => Linked.Sum();
                #else
                public static int Tested() => 9 + 9;
                #endif
            }
            #else
            public static class Calculator { public static int Tested() => 1 + 1; }
            #endif
            """, new Dictionary<string, string>
            {
                ["prod/Calculator.csproj"] = """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <ItemGroup>
                        <Compile Remove="Excluded.cs" />
                      </ItemGroup>
                      <Target Name="AddLinkedSource" BeforeTargets="CoreCompile"
                              Condition="'$(MutationFlavor)' == 'Consumer'">
                        <PropertyGroup>
                          <DefineConstants>$(DefineConstants);BUILD_SYMBOL</DefineConstants>
                        </PropertyGroup>
                        <ItemGroup>
                          <Compile Include="../shared/Linked.cs" Link="Linked.cs" />
                        </ItemGroup>
                      </Target>
                    </Project>
                    """,
                ["test/Calculator.Tests.csproj"] = Fixture.TestProject.Replace(
                    "Include=\"../prod/Calculator.csproj\"",
                    "Include=\"../prod/Calculator.csproj\" AdditionalProperties=\"MutationFlavor=Consumer\"", StringComparison.Ordinal),
                ["prod/Excluded.cs"] = "public class Excluded { public int Value() => 7 + 2; }",
                ["prod/Generated.cs"] = "// <auto-generated/>\npublic class Generated { public int Value() => 8 + 2; }",
                ["shared/Linked.cs"] = """
                    #if false
                    😀
                    #endif
                    public static class Linked { public static int Sum() => 3 + 2; }
                    """
            });
        var report = await fixture.RunNativeAsync(switched: true);

        Assert.True(report.Baseline.Outcome == Outcome.Passed, report.Baseline.Details);
        Assert.Null(report.Error);
        var mutant = Assert.Single(report.Mutants);
        Assert.Equal("shared/Linked.cs", mutant.Path);
        Assert.Equal(4, mutant.Line);
        Assert.Equal(Outcome.Killed, mutant.Outcome);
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

        public const string TestProject = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                <PackageReference Include="xunit" Version="2.9.3" />
                <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
                <ProjectReference Include="../prod/Calculator.csproj" />
              </ItemGroup>
            </Project>
            """;

        public Fixture(string assertion, string source = Source,
            IReadOnlyDictionary<string, string>? additionalInputs = null,
            bool replayable = false)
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
                ["test/Calculator.Tests.csproj"] = TestProject,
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

            if (additionalInputs is not null)
                foreach (var (relative, content) in additionalInputs)
                    inputs[relative] = content;

            if (replayable)
            {
                // Compiler replay accepts only projects that carry their own settings.
                inputs.Remove("Directory.Build.props");
                const string framework = "<TargetFramework>net10.0</TargetFramework>";
                inputs["prod/Calculator.csproj"] =
                    $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>{framework}</PropertyGroup></Project>""";
                inputs["test/Calculator.Tests.csproj"] =
                    inputs["test/Calculator.Tests.csproj"].Replace("<PropertyGroup>", "<PropertyGroup>" + framework);
            }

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
            OutcomeCacheOptions? outcomeCache = null, string? mutateFile = null, string? testFramework = null) =>
            NativeRunner.RunAsync(options with
                {
                    Switched = switched,
                    SwitchedTestAssembly = switchedTestAssembly,
                    OutcomeCache = outcomeCache,
                    MutateFile = mutateFile is null ? null : Path.Combine(root.FullName, mutateFile),
                    TestFramework = testFramework
                },
                timeout ?? TimeSpan.FromMinutes(2),
                log ?? (_ => { }), cancellation);

        public Task<RunReport> RunReplayAsync(Action<string> log, bool separateRestore, bool standalone, bool beforeBaseline) =>
            NativeRunner.RunAsync(options with
            {
                Switched = true,
                SwitchedTestAssembly = "bin/Debug/net10.0/Calculator.Tests.dll",
                ReplayCompiler = true,
                SeparateRestore = separateRestore,
                StandaloneReplay = standalone,
                ReplayBeforeBaselineTest = beforeBaseline
            }, TimeSpan.FromMinutes(2), log, CancellationToken.None);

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
