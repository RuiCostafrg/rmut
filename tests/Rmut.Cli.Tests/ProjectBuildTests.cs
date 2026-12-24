using System.Text.RegularExpressions;
using Xunit;

namespace Rmut.Cli.Tests;

// These tests change environment variables, so they share the class that runs one test at a time.
public sealed partial class MutationRunnerTests
{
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task TranslatedResourcesUseNoOtherCompilerServer(bool skipAnalyzers)
    {
        using var outside = OutsideTheTestBuild();
        using var servers = new CompilerServerLog();
        using var fixture = new Fixture(TranslationExists + "Assert.Equal(5, Calculator.Tested());");
        fixture.Add("test/Messages.fr.resx", Translation);
        var log = new List<string>();

        var report = await fixture.RunReusedAsync(skipAnalyzers, compilerServer: true, log.Add);

        Assert.True(report.Baseline.Outcome == Outcome.Passed, string.Join('\n', log));
        Assert.Contains("MSBuild private baseline compiler stopped before tests.", log);
        Assert.Contains("MSBuild reused baseline build for switched project.", log);
        Assert.Contains("Test assembly known from the original build.", log);
        servers.AssertOnlyPrivate();
        fixture.AssertInputsUnchanged();
    }

    [Theory]
    [InlineData(160, true)]
    [InlineData(120, false)]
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
            Assert.Contains(lines, line => line.StartsWith("Baseline build not reused. The instrumented build failed. ", StringComparison.Ordinal) && line.Contains("CA1502", StringComparison.Ordinal));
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
        // A backslash in the JSON below would start an escape sequence.
        var root = directory.Directory.FullName.Replace('\\', '/');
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

    [Fact]
    public async Task WarmHostRunsTheReusedProjectBuild()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());");
        var fresh = await fixture.RunNativeAsync();
        var log = new List<string>();
        var report = await fixture.RunReusedAsync(skipAnalyzers: true, compilerServer: true, log.Add, warm: true);

        AssertLogged(log, "MSBuild reused baseline build for switched project.");
        Assert.Equal(fresh.Mutants.Select(Identity), report.Mutants.Select(Identity));
        var warm = report.Mutants.Where(mutant => mutant.Outcome != Outcome.BuildFailed).Select(mutant => $"Warm execution {mutant.Id}").ToArray();
        if (OperatingSystem.IsLinux() || !log.Any(line => line.StartsWith("Warm execution unavailable", StringComparison.Ordinal)))
            Assert.Equal(warm, log.Where(line => Regex.IsMatch(line, "^Warm execution [0-9A-F]{64}$")));
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task BaselineTestsBesideTheBuildKeepOutcomes()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());");
        var alone = await fixture.RunReusedAsync(skipAnalyzers: true, compilerServer: true, _ => { }, warm: true);
        var log = new List<string>();
        var report = await fixture.RunReusedAsync(skipAnalyzers: true, compilerServer: true, log.Add, warm: true, besideBuild: true);

        AssertLogged(log, BesideBuild);
        AssertLogged(log, "MSBuild reused baseline build for switched project.");
        Assert.Contains(report.Mutants, mutant => mutant.Outcome == Outcome.Killed);
        Assert.Equal(alone.Mutants.Select(Identity), report.Mutants.Select(Identity));
        fixture.AssertInputsUnchanged();
    }

    private const string BesideBuild = "Baseline tests ran beside the instrumented build.";

    [Fact]
    public async Task FailingBaselineBesideTheBuildRunsAgainOnItsOwn()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(6, Calculator.Tested());");
        var log = new List<string>();
        var report = await fixture.RunReusedAsync(skipAnalyzers: true, compilerServer: true, log.Add, besideBuild: true);

        Assert.Equal(Outcome.TestFailed, report.Baseline.Outcome);
        Assert.Empty(report.Mutants);
        AssertLogged(log, "Baseline tests beside the instrumented build not used. They ended as TestFailed. Starting over with the tests on their own.");
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task TestsThatWriteSourcesDoNotRunBesideTheBuild()
    {
        // The compiled path leads to the workspace of the build, not to the copy in which the tests run.
        const string write = """
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(SourcePath())!, "Written.txt"), "written");
            static string SourcePath([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
            Assert.Equal(5, Calculator.Tested());
            """;
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture(write);
        fixture.Add("test/Usings.cs", "global using System.IO;");
        var freshLog = new List<string>();
        var fresh = await fixture.RunNativeAsync(log: freshLog.Add);
        var log = new List<string>();
        var report = await fixture.RunReusedAsync(skipAnalyzers: true, compilerServer: true, log.Add, besideBuild: true);

        AssertLogged(log, $"Baseline tests beside the instrumented build not used. {Path.Combine("test", "Written.txt")} changed while they ran." +
            " Starting over with the tests on their own.");
        Assert.DoesNotContain(BesideBuild, log);
        Assert.True(fresh.Mutants.Select(Identity).SequenceEqual(report.Mutants.Select(Identity)),
            string.Join('\n', ["Fresh:", .. freshLog, "Beside the build:", .. log]));
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task ChangedProductionReferenceBuildsInACleanCopy()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());");
        // The tests then use a changed file instead of the compiler's output.
        fixture.Add("Directory.Build.targets", """
            <Project>
              <Target Name="ChangeCopy" AfterTargets="Build" Condition="'$(IsTestProject)' == 'true'">
                <Copy SourceFiles="$(MSBuildThisFileDirectory)prod/Calculator.cs" DestinationFiles="$(OutDir)marker.txt" />
                <Delete Files="$(OutDir)Calculator.dll" Condition="Exists('$(MSBuildThisFileDirectory)prod/obj/second.txt')" />
                <WriteLinesToFile File="$(MSBuildThisFileDirectory)prod/obj/second.txt" Lines="built" />
              </Target>
            </Project>
            """);
        var fresh = await fixture.RunNativeAsync();
        var log = new List<string>();
        var report = await fixture.RunReusedAsync(skipAnalyzers: false, compilerServer: false, log.Add, warm: true);

        AssertLogged(log, "Baseline build not reused. The instrumented build lacks an expected output.");
        AssertLogged(log, "Warm execution unavailable. It needs the reused baseline build.");
        Assert.Equal(fresh.Mutants.Select(Identity), report.Mutants.Select(Identity));
    }

    private const string SeedUsed = "MSBuild reused seed compilation artifacts for the edited baseline.";

    [Fact]
    public async Task SeededArtifactsServeOnlyAnEditOfTheSelectedFile()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());");
        using var storage = new TemporaryDirectory();
        var directory = Path.Combine(storage.Directory.FullName, "artifacts");
        List<string> seedLog = [], editLog = [], testLog = [];

        var seed = await fixture.RunSeededAsync(storage.Directory, complete: true, seedLog.Add);
        Assert.True(seed.Baseline.Outcome == Outcome.Passed, string.Join('\n', seedLog));
        Assert.DoesNotContain(SeedUsed, seedLog);
        Assert.True(File.Exists(Path.Combine(directory, "seed", "entry.json")), string.Join('\n', seedLog));

        fixture.Replace("prod/Calculator.cs", Source + "\npublic static class Added { public static int Value() => 4 - 3; }\n");
        var edited = await fixture.RunSeededAsync(storage.Directory, complete: true, editLog.Add);
        var fresh = await fixture.RunNativeAsync();
        AssertLogged(editLog, SeedUsed);
        Assert.Equal(fresh.Mutants.Select(Identity), edited.Mutants.Select(Identity));
        Assert.True(edited.Mutants.Count > seed.Mutants.Count);

        // A change in any other file needs a build from clean inputs.
        fixture.Replace("test/CalculatorTests.cs", fixture.Read("test/CalculatorTests.cs").Replace("Equal(5", "Equal(6", StringComparison.Ordinal));
        var failing = await fixture.RunSeededAsync(storage.Directory, complete: true, testLog.Add);
        Assert.DoesNotContain(SeedUsed, testLog);
        Assert.Equal(Outcome.TestFailed, failing.Baseline.Outcome);
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task ArtifactsAreNotStoredForIncompleteInputsOrAFailedBaseline()
    {
        using var outside = OutsideTheTestBuild();
        using var passing = new Fixture("Assert.Equal(5, Calculator.Tested());");
        using var failing = new Fixture("Assert.Equal(99, Calculator.Tested());");
        using var first = new TemporaryDirectory();
        using var second = new TemporaryDirectory();

        Assert.Equal(Outcome.Passed, (await passing.RunSeededAsync(first.Directory, complete: false, _ => { })).Baseline.Outcome);
        Assert.Equal(Outcome.TestFailed, (await failing.RunSeededAsync(second.Directory, complete: true, _ => { })).Baseline.Outcome);

        Assert.False(Directory.Exists(Path.Combine(first.Directory.FullName, "artifacts", "seed")));
        Assert.False(Directory.Exists(Path.Combine(second.Directory.FullName, "artifacts", "seed")));
    }

    [Fact]
    public async Task ConditionsAndGettersKeepTheirConversionsInOneBuild()
    {
        // Both comparisons return a type of their own. A property needs its conversion, a condition only its truth.
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", """
            public readonly record struct Convertible(bool Value)
            {
                public static implicit operator bool(Convertible answer) => answer.Value;
            }
            public readonly record struct Truthful(bool Value)
            {
                public static bool operator true(Truthful answer) => answer.Value;
                public static bool operator false(Truthful answer) => !answer.Value;
            }
            public readonly record struct Size(int Value)
            {
                public static Convertible operator <(Size left, Size right) => new(left.Value.CompareTo(right.Value) is -1);
                public static Convertible operator >(Size left, Size right) => new(left.Value.CompareTo(right.Value) is 1);
                public static Convertible operator <=(Size left, Size right) => new(left.Value.CompareTo(right.Value) is not 1);
                public static Convertible operator >=(Size left, Size right) => new(left.Value.CompareTo(right.Value) is not -1);
            }
            public readonly record struct Weight(int Value)
            {
                public static Truthful operator <(Weight left, Weight right) => new(left.Value.CompareTo(right.Value) is -1);
                public static Truthful operator >(Weight left, Weight right) => new(left.Value.CompareTo(right.Value) is 1);
                public static Truthful operator <=(Weight left, Weight right) => new(left.Value.CompareTo(right.Value) is not 1);
                public static Truthful operator >=(Weight left, Weight right) => new(left.Value.CompareTo(right.Value) is not -1);
            }
            public static class Calculator
            {
                private static readonly Size Small = new(1), Large = new(2);
                private static readonly Weight Light = new(1), Heavy = new(2);
                private static bool Ordered => // The comment stays.
                    Small < Large;
                private static bool IsReady() => true;
                public static int Tested()
                {
                    var closed = false;
                    if (!Ordered)
                        return 1;
                    if (Light > Heavy)
                        return 2;
                    if (IsReady() && !closed)
                        return 5;
                    return 3;
                }
            }
            """);
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync();
        var reused = await fixture.RunReusedAsync(false, false, log.Add);

        Assert.Equal(fresh.Mutants.Select(Identity), reused.Mutants.Select(Identity));
        Assert.Equal([Outcome.Killed, Outcome.Survived, Outcome.Killed, Outcome.Survived, Outcome.Survived],
            reused.Mutants.Select(mutant => mutant.Outcome));
        Assert.All(reused.Mutants, mutant => Assert.Contains($"Switched execution {mutant.Id}", log));
    }

    [Fact]
    public async Task StatementsLiteralsAndRemovedBodiesMatchFreshBuilds()
    {
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", """
            public class Validator
            {
                private readonly System.Func<string, string> clean;
                public readonly System.Collections.Generic.List<string> Notes = new();
                public Validator(string kept)
                {
                    clean = x => x;
                }
                public string Name => "Validator";
                public bool IsValid(string value)
                {
                    if (value == null)
                    {
                        return true;
                    }
                    var text = clean(value);
                    if (text != null && !text.StartsWith(Name))
                    {
                        Notes.Add("bad");
                        return false;
                    }
                    return true;
                }
                public string Describe()
                {
                    return Name;
                }
            }
            public static class Calculator
            {
                public static int Tested()
                {
                    var validator = new Validator("!");
                    return validator.IsValid("Validator") && !validator.IsValid("x") && validator.Notes.Contains("bad") ? 5 : 6;
                }
            }
            """);
        var log = new List<string>();
        var fresh = await fixture.RunStrykerAsync(switched: false, _ => { });
        var switched = await fixture.RunStrykerAsync(switched: true, log.Add);

        Assert.Equal(fresh.Mutants.Select(Identity), switched.Mutants.Select(Identity));
        string[] shared = [.. log.Where(line => line.StartsWith("Switched execution ", StringComparison.Ordinal)).Select(line => line[19..])];
        var validator = switched.Mutants.Where(mutant => mutant.Line < 32).ToArray();
        // These blocks contain a mutant that ran.
        Assert.Equal(3, validator.Count(mutant => mutant.Outcome == Outcome.Ignored));
        // Every other mutant in the class ran in the shared build.
        Assert.Equal(validator.Where(mutant => mutant.Outcome != Outcome.Ignored).Select(mutant => mutant.Id).Order(),
            shared.Intersect(validator.Select(mutant => mutant.Id)).Order());
        // Nothing calls Describe or passes null.
        Assert.Equal(["true", "{}"], validator.Where(mutant => mutant.Outcome == Outcome.Survived)
            .Select(mutant => mutant.Replacement == "{}" ? "{}" : mutant.Original).Order(StringComparer.Ordinal));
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

    private sealed partial class Fixture
    {
        public Task<RunReport> RunReusedAsync(bool skipAnalyzers, bool compilerServer, Action<string> log, bool warm = false,
            bool besideBuild = false) =>
            NativeRunner.RunAsync(options with { Switched = true, ReuseProjectBuild = true, WarmTestHost = warm,
                UseProjectCompilerServer = compilerServer, SkipOriginalAnalyzers = skipAnalyzers, BaselineBesideBuild = besideBuild },
                TimeSpan.FromMinutes(2), log, default);

        public Task<RunReport> RunStrykerAsync(bool switched, Action<string> log) =>
            NativeRunner.RunAsync(options with { Switched = switched, StrykerDiscovery = true, ReuseProjectBuild = switched },
                TimeSpan.FromMinutes(2), log, default);

        public Task<RunReport> RunSeededAsync(DirectoryInfo storage, bool complete, Action<string> log)
        {
            var manifest = Path.Combine(storage.FullName, "inputs.json");
            File.WriteAllText(manifest, $$"""{ "complete": {{(complete ? "true" : "false")}}, "externalInputs": [] }""");
            return NativeRunner.RunAsync(options with { Switched = true, ReuseProjectBuild = true, SkipOriginalAnalyzers = true,
                MutateFile = Path.Combine(root.FullName, "prod/Calculator.cs"),
                ProjectArtifacts = new(Path.Combine(storage.FullName, "artifacts"), manifest) },
                TimeSpan.FromMinutes(2), log, default);
        }

        public void Add(string relative, string content)
        {
            inputs.Add(relative, content);
            File.WriteAllText(Path.Combine(root.FullName, relative), content);
        }

        public void Replace(string relative, string content)
        {
            inputs[relative] = content;
            File.WriteAllText(Path.Combine(root.FullName, relative), content);
        }

        public string Read(string relative) => inputs[relative];
    }
}
