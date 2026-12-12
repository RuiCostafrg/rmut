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
    public async Task ExceptionMessagesSwitchOnlyAfterIsolatedCompilation()
    {
        using var fixture = new Fixture("""
            Assert.Equal("bad 7", Assert.Throws<System.Exception>(() => Calculator.Fail(7)).Message);
            Assert.Throws<System.ArgumentException>(() => Calculator.Other("x"));
            """, """
            public static class Calculator
            {
                public static void Fail(int n) => throw new System.Exception($"bad {n}");
                public static void Other(string p) => throw new System.ArgumentException("invalid", p);
            }
            """);
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync(strykerDiscovery: true);
        var switched = await fixture.RunNativeAsync(switched: true, log: log.Add, strykerDiscovery: true,
            switchedWorkers: 2, reuseFreshBuild: true, useFreshCompilerServer: true);

        Assert.Equal(Outcome.Passed, fresh.Baseline.Outcome);
        Assert.Equal(Outcome.Passed, switched.Baseline.Outcome);
        Assert.Equal(fresh.Mutants.Select(Identity), switched.Mutants.Select(Identity));
        Assert.Collection(switched.Mutants,
            mutant => Assert.Equal(Outcome.Killed, mutant.Outcome),
            mutant => Assert.Equal(Outcome.Survived, mutant.Outcome));
        Assert.True(log.Contains("Switched batch completed with 2 workers."), string.Join(Environment.NewLine, log));
        Assert.Equal(2, log.Count(line => line == "Fresh compile-only classification reused the verified test reference."));
        Assert.Equal(switched.Mutants.Select(mutant => $"Switched execution {mutant.Id}"),
            log.Where(line => line.StartsWith("Switched execution ", StringComparison.Ordinal)));
        Assert.DoesNotContain("Switched control completed with a speculative mutant.", log);
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task BooleanReturnsSwitchOnlyInExplicitBooleanMethods()
    {
        using var fixture = new Fixture("""
            Assert.True(Calculator.Yes());
            Assert.False(Calculator.No());
            Assert.True((bool)Calculator.Boxed());
            Assert.False(Calculator.Initialized);
            Assert.False(Calculator.Constant);
            """, """
            public static class Calculator
            {
                public static bool Yes() { return true; }
                public static bool No() { return false; }
                public static object Boxed() { return true; }
                public static readonly bool Initialized = false;
                public const bool Constant = false;
            }
            """);
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync(strykerDiscovery: true);
        var switched = await fixture.RunNativeAsync(switched: true, log: log.Add, strykerDiscovery: true);

        Assert.Equal(Outcome.Passed, fresh.Baseline.Outcome);
        Assert.Equal(Outcome.Passed, switched.Baseline.Outcome);
        Assert.Equal(fresh.Mutants.Select(Identity), switched.Mutants.Select(Identity));
        var literals = switched.Mutants.Where(mutant => mutant.Original is "true" or "false").ToArray();
        Assert.Equal(4, literals.Length);
        Assert.All(literals, mutant => Assert.Equal(Outcome.Killed, mutant.Outcome));
        Assert.Equal(literals.Take(2).Select(mutant => $"Switched execution {mutant.Id}"),
            log.Where(line => line.StartsWith("Switched execution ", StringComparison.Ordinal)));
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task StandaloneNullConditionsSwitchAndOtherPatternContextsStayFresh()
    {
        using var fixture = new Fixture("""
            Assert.Equal(1, Calculator.WhenNull(null));
            Assert.Equal(1, Calculator.WhenPresent(new object()));
            Assert.True(Calculator.ReturnsPattern(null));
            """, """
            public static class Calculator
            {
                public static int WhenNull(object value)
                {
                    if (value is null)
                        return 1;
                    return 0;
                }

                public static int WhenPresent(object value)
                {
                    if (value is not null)
                        return 1;
                    return 0;
                }

                public static bool ReturnsPattern(object input) => input is null;
            }
            """);
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync(strykerDiscovery: true);
        var switched = await fixture.RunNativeAsync(switched: true, log: log.Add, strykerDiscovery: true);

        Assert.Equal(Outcome.Passed, fresh.Baseline.Outcome);
        Assert.Equal(Outcome.Passed, switched.Baseline.Outcome);
        Assert.Equal(fresh.Mutants.Select(Identity), switched.Mutants.Select(Identity));
        var conditions = switched.Mutants.Where(mutant => mutant.Original is "value is null" or "value is not null")
            .ToArray();
        Assert.Equal(2, conditions.Length);
        Assert.All(conditions, mutant => Assert.Equal(Outcome.Killed, mutant.Outcome));
        Assert.Equal(conditions.Select(mutant => $"Switched execution {mutant.Id}"),
            log.Where(line => line.StartsWith("Switched execution ", StringComparison.Ordinal)));
        var returnedPattern = Assert.Single(switched.Mutants, mutant => mutant.Original == "input is null");
        Assert.Equal(Outcome.Killed, returnedPattern.Outcome);
        Assert.Contains(log, line => line.StartsWith($"Fresh fallback {returnedPattern.Id}:", StringComparison.Ordinal));
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task SwitchedIfConditionsPreservePrecedenceShortCircuitingAndTruthOperators()
    {
        using var fixture = new Fixture("""
            Assert.Equal(1, Calculator.Evaluate(true, false, false));
            Assert.Equal(1, Calculator.Evaluate(false, true, true));
            Assert.Equal(0, Calculator.Evaluate(false, false, true));
            Assert.Equal(0, Calculator.Evaluate(false, true, false));
            Assert.Equal(2, Calculator.Calls);
            Assert.Equal(0, Calculator.Compare(4));
            Assert.Equal(1, Calculator.Compare(5));
            Assert.Equal(1, Calculator.Compare(6));
            Assert.Equal(0, Calculator.Custom());
            Assert.Equal(2, Calculator.Calls);
            """, """
            public static class Calculator
            {
                public static int Calls { get; private set; }

                public static int Evaluate(bool first, bool second, bool third)
                {
                    if (first || second && Probe() && third) return 1;
                    return 0;
                }

                public static int Compare(int value)
                {
                    if (value >= 5) return 1;
                    return 0;
                }

                public static int Custom()
                {
                    if (new Truth(false) && CustomProbe()) return 1;
                    return 0;
                }

                private static bool Probe() { Calls++; return true; }
                private static Truth CustomProbe() => new Truth(Probe());

                private sealed class Truth(bool value)
                {
                    private bool Value => value;
                    public static bool operator true(Truth input) => input.Value;
                    public static bool operator false(Truth input) => !input.Value;
                    public static Truth operator &(Truth left, Truth right) => right;
                    public static Truth operator |(Truth left, Truth right) => right;
                }
            }
            """);
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync();
        var switched = await fixture.RunNativeAsync(switched: true, log: log.Add);

        Assert.Equal(Outcome.Passed, fresh.Baseline.Outcome);
        Assert.Equal(Outcome.Passed, switched.Baseline.Outcome);
        Assert.Equal(fresh.Mutants.Select(Identity), switched.Mutants.Select(Identity));
        Assert.Equal(6, switched.Mutants.Count);
        Assert.All(switched.Mutants, mutant => Assert.Equal(Outcome.Killed, mutant.Outcome));
        Assert.Equal(switched.Mutants.Select(mutant => $"Switched execution {mutant.Id}"),
            log.Where(line => line.StartsWith("Switched execution ", StringComparison.Ordinal)));
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task SwitchedInvocationRemovalPreservesEvaluationAndNestedElseBinding()
    {
        using var fixture = new Fixture("""
            var events = new System.Collections.Generic.List<string>();
            System.Action<int> Receiver()
            {
                events.Add("receiver");
                return value => events.Add("call:" + value);
            }

            int Argument()
            {
                events.Add("argument");
                return 7;
            }

            int ThrowingArgument()
            {
                events.Add("argument");
                throw new System.InvalidOperationException("argument failed");
            }

            void Otherwise() => events.Add("else");

            Calculator.Invoke(true, true, Receiver, Argument, Otherwise);
            if (events.Count != 0)
                Assert.Equal(new[] { "receiver", "argument", "call:7" }, events);

            events.Clear();
            var error = Record.Exception(() => Calculator.Invoke(true, true, Receiver, ThrowingArgument, Otherwise));
            if (events.Count == 0)
                Assert.Null(error);
            else
            {
                Assert.Equal(new[] { "receiver", "argument" }, events);
                Assert.Equal("argument failed", Assert.IsType<System.InvalidOperationException>(error).Message);
            }

            events.Clear();
            Calculator.Invoke(false, false, Receiver, Argument, Otherwise);
            Assert.Empty(events);
            Calculator.Invoke(true, false, Receiver, Argument, Otherwise);
            Assert.Equal(new[] { "else" }, events);
            Assert.Equal(7, Calculator.Parse());
            """, """
            public static class Calculator
            {
                public static void Invoke(bool outer, bool inner, System.Func<System.Action<int>> receiver,
                    System.Func<int> argument, System.Action otherwise)
                {
                    if (outer)
                        if (inner)
                            receiver()(argument());
                        else
                            otherwise();
                }

                public static int Parse()
                {
                    int.TryParse("7", out var result);
                    return result;
                }
            }
            """);
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync(strykerDiscovery: true);
        var switched = await fixture.RunNativeAsync(switched: true, log: log.Add, strykerDiscovery: true);

        Assert.Equal(Outcome.Passed, fresh.Baseline.Outcome);
        Assert.Equal(Outcome.Passed, switched.Baseline.Outcome);
        Assert.Equal(fresh.Mutants.Select(Identity), switched.Mutants.Select(Identity));
        var removedInvocation = Assert.Single(switched.Mutants, mutant => mutant.Original == "receiver()(argument());");
        var removedElse = Assert.Single(switched.Mutants, mutant => mutant.Original == "otherwise();");
        var removedMethod = Assert.Single(switched.Mutants, mutant =>
            mutant.Replacement == "{}" && mutant.Original.Contains("receiver()(argument());", StringComparison.Ordinal));
        Assert.Equal(Outcome.Killed, removedMethod.Outcome);
        Assert.Equal(Outcome.Survived, removedInvocation.Outcome);
        Assert.Equal(Outcome.Killed, removedElse.Outcome);
        var outer = Assert.Single(switched.Mutants, mutant => mutant.Replacement == "!(outer)");
        var inner = Assert.Single(switched.Mutants, mutant => mutant.Replacement == "!(inner)");
        Assert.Equal(Outcome.Killed, outer.Outcome);
        Assert.Equal(Outcome.Killed, inner.Outcome);
        Assert.Equal(new[] { removedMethod, outer, inner, removedInvocation, removedElse }
                .Select(mutant => $"Switched execution {mutant.Id}"),
            log.Where(line => line.StartsWith("Switched execution ", StringComparison.Ordinal)));
        Assert.DoesNotContain(switched.Mutants, mutant => mutant.Original.StartsWith("int.TryParse(", StringComparison.Ordinal)
            && mutant.Replacement == ";");
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task NestedBranchBlocksAndCallsSwitchIndependently()
    {
        using var fixture = new Fixture("""
            var values = new System.Collections.Generic.List<int>();
            Calculator.Add(values, true, true);
            Assert.Equal(new[] { 1, 2 }, values);
            """, """
            public static class Calculator
            {
                public static void Add(System.Collections.Generic.List<int> values, bool outer, bool inner)
                {
                    if (outer)
                    {
                        values.Add(1);
                        if (inner)
                        {
                            values.Add(2);
                        }
                    }
                }
            }
            """);
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync(strykerDiscovery: true);
        var switched = await fixture.RunNativeAsync(switched: true, log: log.Add, strykerDiscovery: true);

        Assert.Equal(Outcome.Passed, fresh.Baseline.Outcome);
        Assert.Equal(Outcome.Passed, switched.Baseline.Outcome);
        Assert.Equal(fresh.Mutants.Select(Identity), switched.Mutants.Select(Identity));
        var removals = switched.Mutants.Where(mutant => mutant.Replacement is ";" or "{}").ToArray();
        Assert.Equal(5, removals.Length);
        Assert.All(removals, mutant => Assert.Equal(Outcome.Killed, mutant.Outcome));
        Assert.Equal(7, switched.Mutants.Count);
        Assert.All(switched.Mutants, mutant => Assert.Equal(Outcome.Killed, mutant.Outcome));
        Assert.Equal(switched.Mutants.Select(mutant => $"Switched execution {mutant.Id}"),
            log.Where(line => line.StartsWith("Switched execution ", StringComparison.Ordinal)));
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task CompileOnlyReplayUsesCurrentDependencyBinding()
    {
        const string baseline = "public static class Calculator { public static int Tested() => 5; }";
        const string mutant = "public static class Calculator { public static int Tested() => Support.Pick(1); }";
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", baseline);
        var dependency = Path.Combine(Path.GetDirectoryName(fixture.BuildPropsPath)!, "prod", "Support.cs");
        File.WriteAllText(dependency, "internal static class Support { internal static int Pick(int value) => value; }");
        try
        {
            await using var session = fixture.CreateFreshSession();
            var discovery = await session.DiscoverAsync(default);
            Assert.Equal(Outcome.Passed, discovery.Result.Outcome);
            var index = Array.FindIndex(discovery.Paths.ToArray(), source => source.Content == baseline);
            Assert.True(index >= 0);
            Assert.Equal(Outcome.Passed, (await session.EvaluateMutantAsync(index, mutant, default, compileOnly: true)).Outcome);
            Assert.Equal("Fresh compile-only classification reused the verified test reference.", session.FreshBuildDiagnostic);

            File.WriteAllText(dependency, "internal static class Support { internal static int Pick(string value) => value.Length; }");
            var result = await session.EvaluateMutantAsync(index, mutant, default, compileOnly: true);
            Assert.Equal(Outcome.BuildFailed, result.Outcome);
            Assert.Contains("CS1503", result.Details);
            Assert.Equal("Fresh incremental build skipped: authored inputs changed.", session.FreshBuildDiagnostic);
        }
        finally
        {
            File.Delete(dependency);
        }
        fixture.AssertInputsUnchanged();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompileOnlyBuildChecksTestsAfterProductionReferenceChanges(bool checkDownstream)
    {
        const string baseline = "public static class Calculator { public static int Tested() => 5; }";
        const string renamed = "public static class Calculator { public static int Renamed() => 5; }";
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", baseline);
        await using var session = fixture.CreateFreshSession();
        var discovery = await session.DiscoverAsync(default);
        Assert.Equal(Outcome.Passed, discovery.Result.Outcome);
        var index = Array.FindIndex(discovery.Paths.ToArray(), source => source.Content == baseline);
        Assert.True(index >= 0);

        Assert.Equal(Outcome.Passed,
            (await session.EvaluateMutantAsync(index, baseline, default, compileOnly: true)).Outcome);
        Assert.Equal("Fresh compile-only classification reused the verified test reference.", session.FreshBuildDiagnostic);
        if (checkDownstream)
        {
            var changed = baseline.Replace("public static int", "public const int Extra = 0; public static int");
            Assert.Equal(Outcome.Passed, (await session.EvaluateMutantAsync(index, changed, default,
                compileOnly: true, checkDownstream: true)).Outcome);
            Assert.Equal("Fresh compile-only classification recompiled tests against the changed reference.",
                session.FreshBuildDiagnostic);
        }
        var result = await session.EvaluateMutantAsync(index, renamed, default, compileOnly: true,
            checkDownstream: checkDownstream);

        Assert.Equal(Outcome.BuildFailed, result.Outcome);
        Assert.Contains("CalculatorTests.cs", result.Details);
        Assert.Contains("CS0117", result.Details);
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task BlockProbeRejectsFrameworkShadowingWhileOrdinaryCompilationAllowsTheWarning()
    {
        const string baseline = """
            namespace System { internal static class Environment { public static int Value => 6; } }
            public static class Calculator { public static int Tested() => 5; }
            """;
        var shadowed = baseline.Replace("=> 5;", "=> global::System.Environment.Value;");
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", baseline);
        await using var session = fixture.CreateFreshSession(probeBlocks: true);
        var discovery = await session.DiscoverAsync(default);
        var index = Array.FindIndex(discovery.Paths.ToArray(), source => source.Content == baseline);
        Assert.True(index >= 0);

        var probe = await session.CompileBlockProbeAsync(index, shadowed, default);
        Assert.Equal(Outcome.BuildFailed, probe.Outcome);
        Assert.Contains("CS0436", probe.Details);
        var ordinary = await session.EvaluateMutantAsync(index, shadowed, default, compileOnly: true);
        Assert.Equal(Outcome.Passed, ordinary.Outcome);
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task CompileOnlyReplayReportsProductionErrorsAndRecoversForNextCandidate()
    {
        const string baseline = "public static class Calculator { public static int Tested() => 5; }";
        const string invalid = "public static class Calculator { public static int Tested() { } }";
        const string valid = "public static class Calculator { public static int Tested() => 6; }";
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", baseline);
        await using var session = fixture.CreateFreshSession(probeBlocks: true);
        var discovery = await session.DiscoverAsync(default);
        Assert.Equal(Outcome.Passed, discovery.Result.Outcome);
        var index = Array.FindIndex(discovery.Paths.ToArray(), source => source.Content == baseline);
        Assert.True(index >= 0);

        Assert.Equal(Outcome.Passed, (await session.CompileBlockProbeAsync(index, valid, default)).Outcome);
        Assert.True(session.UsedCapturedFreshOutputs);
        var result = await session.EvaluateMutantAsync(index, invalid, default, compileOnly: true);
        Assert.Equal(Outcome.BuildFailed, result.Outcome);
        Assert.Contains("CS0161", result.Details);
        Assert.Equal("Fresh compile-only classification rejected by the production compiler.", session.FreshBuildDiagnostic);
        Assert.Equal(Outcome.Passed,
            (await session.EvaluateMutantAsync(index, valid, default, compileOnly: true)).Outcome);
        Assert.Equal(Outcome.BuildFailed, (await session.CompileBlockProbeAsync(index, invalid, default)).Outcome);
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task FreshSnapshotRebuildsChangedReferencesAndInvalidatesChangedProps()
    {
        using var fixture = new Fixture("""
            Assert.Equal(5, Calculator.Constant);
            Assert.Equal(5, Calculator.Tested());
            Assert.Equal(5, Calculator.Other());
            """, """
            public static class Calculator
            {
                public const int Constant = 3 + 2;
                public static int Tested() => 3 + 2;
                public static int Other() => 3 + 2;
            }
            """);
        var fresh = await fixture.RunNativeAsync();
        var log = new List<string>();
        var props = File.ReadAllText(fixture.BuildPropsPath);
        var reused = 0;
        try
        {
            var incremental = await fixture.RunNativeAsync(reuseFreshBuild: true, useFreshCompilerServer: true, log: line =>
            {
                log.Add(line);
                if (line.StartsWith("Fresh incremental build used:", StringComparison.Ordinal) && ++reused == 2)
                    File.WriteAllText(fixture.BuildPropsPath, props + Environment.NewLine);
            });

            Assert.Equal(Outcome.Passed, incremental.Baseline.Outcome);
            Assert.Equal(fresh.Mutants.Select(Identity), incremental.Mutants.Select(Identity));
            Assert.Equal(3, incremental.Mutants.Count);
            Assert.All(incremental.Mutants, mutant => Assert.Equal(Outcome.Killed, mutant.Outcome));
            Assert.True(reused == 2, string.Join(Environment.NewLine, log.Where(line =>
                line.StartsWith("Fresh incremental", StringComparison.Ordinal))));
            Assert.Contains("Fresh incremental build skipped: authored inputs changed.", log);
        }
        finally
        {
            File.WriteAllText(fixture.BuildPropsPath, props);
        }
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task RelationalOperatorSwitchesPreserveVirtualCompareToAndCallCount()
    {
        using var fixture = new Fixture("""
            var left = new Ranked();
            var right = new Calculator();
            Assert.True(left < right);
            Assert.False(left > right);
            Assert.False(right < right);
            Assert.False(right > right);
            Assert.Equal(2, left.Calls);
            """, """
            public class Calculator
            {
                public virtual int CompareTo(Calculator other) => 0;

                public static bool operator <(Calculator left, Calculator right) => left.CompareTo(right) < 0;
                public static bool operator >(Calculator left, Calculator right) => left.CompareTo(right) > 0;
            }

            public sealed class Ranked : Calculator
            {
                public int Calls { get; private set; }

                public override int CompareTo(Calculator other)
                {
                    Calls++;
                    return -1;
                }
            }
            """);
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync();
        var switched = await fixture.RunNativeAsync(switched: true, log: log.Add);

        Assert.Equal(Outcome.Passed, fresh.Baseline.Outcome);
        Assert.Equal(Outcome.Passed, switched.Baseline.Outcome);
        Assert.Equal(fresh.Mutants.Select(Identity), switched.Mutants.Select(Identity));
        Assert.Equal(4, switched.Mutants.Count);
        Assert.All(switched.Mutants, mutant => Assert.Equal(Outcome.Killed, mutant.Outcome));
        Assert.Equal(switched.Mutants.Select(mutant => $"Switched execution {mutant.Id}"),
            log.Where(line => line.StartsWith("Switched execution ", StringComparison.Ordinal)));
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
            mutant => Assert.Equal(Outcome.Survived, mutant.Outcome),
            mutant => Assert.Equal(Outcome.BuildFailed, mutant.Outcome));
        Assert.Equal(reuseBaselineBuild, log.Contains("Incremental switched build ready."));
        Assert.Equal(switchedWorkers == 2, log.Contains("Switched control completed with a speculative mutant."));
        string[] expectedExecutions = expectSwitched
            ? [$"Switched execution {switched.Mutants[1].Id}", $"Switched execution {switched.Mutants[2].Id}", $"Switched execution {switched.Mutants[3].Id}"]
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

        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync(log: log.Add, reuseFreshBuild: true, useFreshCompilerServer: true);
        Assert.Equal(Outcome.Passed, fresh.Baseline.Outcome);
        Assert.Equal(report.Mutants.Select(Identity), fresh.Mutants.Select(Identity));
        Assert.Contains("Fresh incremental build skipped: Unsupported build input Directory.Build.targets.", log);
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

        public Fixture(string assertion, string source = Source, string? buildTargets = null, bool simpleProjects = false)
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

        public string BuildPropsPath => Path.Combine(root.FullName, "Directory.Build.props");

        public EvaluationSession CreateFreshSession(bool probeBlocks = false) => new(
            options with
            {
                ReuseFreshBuild = true, UseFreshCompilerServer = true,
                ProbeBlocks = probeBlocks, UseBlockProbeCompilerServer = probeBlocks
            }, TimeSpan.FromMinutes(2), default);

        public Task<RunReport> RunAsync(CancellationToken cancellation = default, TimeSpan? timeout = null) =>
            new ManagedReferenceRunner(options, timeout ?? TimeSpan.FromMinutes(2), _ => { }).RunAsync(cancellation);

        public Task<RunReport> RunNativeAsync(CancellationToken cancellation = default, TimeSpan? timeout = null,
            bool switched = false, Action<string>? log = null, string? switchedTestAssembly = null,
            bool reuseBaselineBuild = false, int switchedWorkers = 1, bool useCompilerServer = false,
            BaselineBuildMode baselineBuild = BaselineBuildMode.Default, bool replayCompiler = false, bool strykerDiscovery = false, bool reuseFreshBuild = false,
            bool useFreshCompilerServer = false) =>
            NativeRunner.RunAsync(options with
            {
                Switched = switched, SwitchedTestAssembly = switchedTestAssembly, ReuseBaselineBuild = reuseBaselineBuild,
                SwitchedWorkers = switchedWorkers, UseCompilerServer = useCompilerServer, BaselineBuild = baselineBuild, ReplayCompiler = replayCompiler, StrykerDiscovery = strykerDiscovery, ReuseFreshBuild = reuseFreshBuild, UseFreshCompilerServer = useFreshCompilerServer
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
