using System.Text.RegularExpressions;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed partial class MutationRunnerTests
{
    private const string TwoMethods = """
        public static class Calculator
        {
            public static int Sum(int a, int b, int c) => a + b + c;
            public static int Difference(int a, int b) => a - b;
            public static int Unused() => 2 + 2;
        }
        """;

    private static Dictionary<string, string> Tests(string source) => new() { ["test/CalculatorTests.cs"] = "using Xunit;\n" + source };

    private static void AssertWarm(List<string> log, int mutants) =>
        Assert.True(log.Count(line => Regex.IsMatch(line, "^Warm execution [0-9A-Fa-f]{64}$")) == mutants, string.Join('\n', log));

    [Fact]
    public async Task FullSuiteDecidesWhenTheTestsThatRunFirstCannotReachTheMutant()
    {
        // The test that killed the mutants in Sum never calls Difference or Unused, so running it first is a wrong guess there.
        using var fixture = new Fixture("", TwoMethods, Tests("""
            public class SumTests { [Fact] public void Adds() => Assert.Equal(7, Calculator.Sum(1, 2, 4)); }
            public class DifferenceTests { [Fact] public void Subtracts() => Assert.Equal(1, Calculator.Difference(3, 2)); }
            """));
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync();
        var warm = await fixture.RunWarmAssemblyAsync(log.Add);

        Assert.Equal([Outcome.Killed, Outcome.Killed, Outcome.Killed, Outcome.Survived], fresh.Mutants.Select(mutant => mutant.Outcome));
        Assert.Equal(fresh.Mutants.Select(Identity), warm.Mutants.Select(Identity));
        AssertWarm(log, 4);
        // The second mutant in Sum was the only good guess.
        Assert.Equal([$"Warm first tests killed {warm.Mutants[1].Id}."],
            log.Where(line => line.StartsWith("Warm first tests ", StringComparison.Ordinal)));
        Assert.Single(log, line => line.StartsWith("Warm final control: ", StringComparison.Ordinal));
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task OtherTestsOfTheClassRunFirstToo()
    {
        using var fixture = new Fixture("", TwoMethods, Tests("""
            public class CalculatorTests
            {
                [Fact] public void Adds() => Assert.Equal(7, Calculator.Sum(1, 2, 4));
                [Fact] public void Subtracts() => Assert.Equal(1, Calculator.Difference(3, 2));
            }
            """));
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync();
        var warm = await fixture.RunWarmAssemblyAsync(log.Add);

        Assert.Equal(fresh.Mutants.Select(Identity), warm.Mutants.Select(Identity));
        // The class is named after the mutated file, so it runs first from the start. Nothing failed in Subtracts before the third mutant.
        Assert.Equal(warm.Mutants.Take(3).Select(mutant => $"Warm first tests killed {mutant.Id}."),
            log.Where(line => line.StartsWith("Warm first tests ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ClassNamedAfterTheFileIsOnlyAGuess()
    {
        // The class with the matching name misses every mutant in Sum, so the other class has to kill them.
        // CalculatorTestsForSum only starts with that name, so it is not chosen.
        using var fixture = new Fixture("", TwoMethods, Tests("""
            public class CalculatorTests { [Fact] public void Subtracts() => Assert.Equal(1, Calculator.Difference(3, 2)); }
            public class CalculatorTestsForSum { [Fact] public void Adds() => Assert.Equal(7, Calculator.Sum(1, 2, 4)); }
            """));
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync();
        var warm = await fixture.RunWarmAssemblyAsync(log.Add);

        Assert.Equal([Outcome.Killed, Outcome.Killed, Outcome.Killed, Outcome.Survived], fresh.Mutants.Select(mutant => mutant.Outcome));
        Assert.Equal(fresh.Mutants.Select(Identity), warm.Mutants.Select(Identity));
        Assert.Contains("Warm first guess: CalculatorTests, named after Calculator.", log);
        Assert.Equal([$"Warm first tests killed {warm.Mutants[1].Id}."],
            log.Where(line => line.StartsWith("Warm first tests ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ClassNamedAfterTheFileMustPassWithoutAMutantFirst()
    {
        // By itself the class always fails, so its failure would say nothing about a mutant.
        using var fixture = new Fixture("", TwoMethods, Tests("""
            public static class Shared { public static volatile bool Ready; }
            public class OtherTests { [Fact] public void Prepares() => Shared.Ready = true; }
            public class CalculatorTests
            {
                [Fact]
                public void ReachesUnusedAfterTheOther()
                {
                    Assert.True(System.Threading.SpinWait.SpinUntil(() => Shared.Ready, 5000));
                    Assert.Equal(4, Calculator.Unused() * 0 + 4);
                }
            }
            """));
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync();
        var warm = await fixture.RunWarmAssemblyAsync(log.Add);

        Assert.All(fresh.Mutants, mutant => Assert.Equal(Outcome.Survived, mutant.Outcome));
        Assert.Equal(fresh.Mutants.Select(Identity), warm.Mutants.Select(Identity));
        Assert.Equal(["Warm first tests leave out CalculatorTests.ReachesUnusedAfterTheOther. The control with these tests ended as Failed."],
            log.Where(line => line.StartsWith("Warm first tests ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TestThatNeedsTheOthersNeverRunsFirst()
    {
        // By itself this test always fails, so its failure would say nothing about a mutant.
        using var fixture = new Fixture("", TwoMethods, Tests("""
            public static class Shared { public static volatile bool Ready; }
            public class OtherTests { [Fact] public void Prepares() => Shared.Ready = true; }
            public class SumTests
            {
                [Fact]
                public void AddsAfterTheOther()
                {
                    Assert.True(System.Threading.SpinWait.SpinUntil(() => Shared.Ready, 5000));
                    Assert.Equal(7, Calculator.Sum(1, 2, 4));
                }
            }
            """));
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync();
        var warm = await fixture.RunWarmAssemblyAsync(log.Add);

        Assert.Equal([Outcome.Killed, Outcome.Killed, Outcome.Survived, Outcome.Survived], fresh.Mutants.Select(mutant => mutant.Outcome));
        Assert.Equal(fresh.Mutants.Select(Identity), warm.Mutants.Select(Identity));
        AssertWarm(log, 4);
        Assert.Equal(["Warm first tests leave out SumTests.AddsAfterTheOther. The control with these tests ended as Failed."],
            log.Where(line => line.StartsWith("Warm first tests ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task LeakedRuntimeStateStartsOverWithoutTheWarmHost()
    {
        // Only a mutant sets the switch. .NET keeps it, and the scan for unsafe calls cannot see it through reflection.
        using var fixture = new Fixture("", """
            public static class Calculator
            {
                public static int Tested(int a, int b)
                {
                    var sum = a + b;
                    if (sum < 0)
                        typeof(System.AppContext).GetMethod("SetSwitch")!.Invoke(null, new object[] { "Calculator.Leak", true });
                    return sum;
                }
                public static int Unused() => 2 + 2;
            }
            """, Tests("""
            public class SumTests
            {
                [Fact] public void Adds() => Assert.Equal(5, Calculator.Tested(2, 3));
                [Fact] public void StartsClean() => Assert.False(System.AppContext.TryGetSwitch("Calculator.Leak", out _));
            }
            """));
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync();
        var warm = await fixture.RunWarmAssemblyAsync(log.Add);

        Assert.Equal(Outcome.Survived, fresh.Mutants[^1].Outcome);
        Assert.Equal(fresh.Mutants.Select(Identity), warm.Mutants.Select(Identity));
        Assert.True(log.Any(line => line.StartsWith("Warm final control failed. ", StringComparison.Ordinal)), string.Join('\n', log));
        Assert.Single(log, "Starting over without the warm test host.");
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task ATestThatNeedsStateFromAnEndedProcessKillsNoMutant()
    {
        // The test in BeforeTests sets a switch that .NET keeps until the process ends. A mutant in Stored writes a file,
        // which ends the process. The mutant in Unused is the first one in the next process, where the switch is not set.
        using var fixture = new Fixture("", """
            public static class Calculator
            {
                public static int Tested(int a, int b) => a + b;
                public static void Stored(int value)
                {
                    if (value < 0)
                        System.IO.File.WriteAllText("stored.txt", "");
                }
                public static int Unused() => 2 + 2;
            }
            """, Tests("""
            using System.Linq;
            using Xunit.Abstractions;

            [assembly: CollectionBehavior(DisableTestParallelization = true)]
            [assembly: TestCollectionOrderer("ByName", "Calculator.Tests")]

            public class ByName : ITestCollectionOrderer
            {
                public System.Collections.Generic.IEnumerable<ITestCollection> OrderTestCollections(
                    System.Collections.Generic.IEnumerable<ITestCollection> collections) =>
                    collections.OrderBy(collection => collection.DisplayName, System.StringComparer.Ordinal);
            }
            public class BeforeTests
            {
                [Fact]
                public void Prepares() =>
                    typeof(System.AppContext).GetMethod("SetSwitch")!.Invoke(null, new object[] { "Tests.Ready", true });
            }
            public class CalculatorTests
            {
                [Fact]
                public void Adds()
                {
                    Calculator.Stored(1);
                    Assert.Equal(5, Calculator.Tested(2, 3));
                }
                [Fact]
                public void NeedsBeforeTests() => Assert.True(System.AppContext.TryGetSwitch("Tests.Ready", out _));
            }
            """));
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync();
        var warm = await fixture.RunWarmAssemblyAsync(log.Add);

        Assert.Equal(Outcome.Survived, fresh.Mutants[^1].Outcome);
        Assert.True(fresh.Mutants.Select(Identity).SequenceEqual(warm.Mutants.Select(Identity)), string.Join('\n', log));
        // The tests ran together in the first process, and the control in the next one then found the difference.
        Assert.True(log.Any(line => line.StartsWith("Warm first tests killed", StringComparison.Ordinal)), string.Join('\n', log));
        Assert.True(log.Any(line => line.StartsWith("Warm process retired after", StringComparison.Ordinal)), string.Join('\n', log));
        Assert.True(log.Any(line => line.StartsWith("Warm first tests leave out CalculatorTests.NeedsBeforeTests.", StringComparison.Ordinal)),
            string.Join('\n', log));
        fixture.AssertInputsUnchanged();
    }

    [Theory]
    // A static field belongs to one run, and a switch of .NET stays until the process ends.
    [InlineData("static bool ready; static void Prepare() => ready = true; static bool IsReady() => ready;")]
    [InlineData("""
        static void Prepare() => typeof(System.AppContext).GetMethod("SetSwitch")!.Invoke(null, new object[] { "Tests.Ready", true });
        static bool IsReady() => System.AppContext.TryGetSwitch("Tests.Ready", out _);
        """)]
    public async Task ATestThatNeedsTheDataOfAnotherClassKillsNoMutant(string state)
    {
        // A mutant in Stored writes a file, which ends the process. The mutant in Unused is the first one in the next process.
        // Only a run that reads the data of OtherTests prepares the state that NeedsOtherTests asks for.
        using var fixture = new Fixture("", """
            public static class Calculator
            {
                public static int Tested(int a, int b) => a + b;
                public static void Stored(int value)
                {
                    if (value < 0)
                        System.IO.File.WriteAllText("stored.txt", "");
                }
                public static int Unused() => 2 + 2;
            }
            """, Tests($$"""
            public class CalculatorTests
            {
                [Fact]
                public void Adds()
                {
                    Calculator.Stored(1);
                    Assert.Equal(5, Calculator.Tested(2, 3));
                }
                [Fact] public void NeedsOtherTests() => Assert.True(State.IsReady());
            }
            public class OtherTests
            {
                public static System.Collections.Generic.IEnumerable<object[]> Values
                {
                    get
                    {
                        State.Prepare();
                        return new[] { new object[] { 1 } };
                    }
                }
                [Theory, MemberData(nameof(Values))] public void IsPositive(int value) => Assert.True(value > 0);
            }
            public static class State
            {
                {{state.Replace("static void", "public static void").Replace("static bool Is", "public static bool Is")}}
            }
            """));
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync();
        var warm = await fixture.RunWarmAssemblyAsync(log.Add);

        Assert.Equal(Outcome.Survived, fresh.Mutants[^1].Outcome);
        Assert.Equal(fresh.Mutants.Select(Identity), warm.Mutants.Select(Identity));
        Assert.True(log.Any(line => line.StartsWith("Warm process retired after", StringComparison.Ordinal)), string.Join('\n', log));
        Assert.True(log.Any(line => line.StartsWith("Warm first tests leave out CalculatorTests.NeedsOtherTests.", StringComparison.Ordinal)),
            string.Join('\n', log));
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task OnlyATestWithoutAKillShowsTheLeakBehindAFalseKill()
    {
        // The first mutant leaks a switch. The original Stable gives 0 either way, but its mutant gives 0 only without the
        // leak. The tests that killed something therefore pass in the final control, and only OtherTests shows the leak.
        using var fixture = new Fixture("", """
            public static class Calculator
            {
                public static int Tested(int a, int b) => Leak(Sum(a, b));
                private static int Sum(int a, int b) => a + b;
                public static int Stable() => Zero(System.AppContext.TryGetSwitch("Calculator.Leak", out _) ? 1 : 0);
                private static int Zero(int leaked) => leaked - leaked;
                private static int Leak(int sum)
                {
                    if (int.IsNegative(sum))
                        typeof(System.AppContext).GetMethod("SetSwitch")!.Invoke(null, new object[] { "Calculator.Leak", true });
                    return sum;
                }
            }
            """, Tests("""
            public class CalculatorTests
            {
                [Fact] public void Adds() => Assert.Equal(5, Calculator.Tested(2, 3));
                [Fact] public void IsStable() => Assert.Equal(0, Calculator.Stable());
            }
            public class OtherTests
            {
                [Fact] public void StartsClean() => Assert.False(System.AppContext.TryGetSwitch("Calculator.Leak", out _));
            }
            """));
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync();
        var warm = await fixture.RunWarmAssemblyAsync(log.Add);

        Assert.Equal([Outcome.Killed, Outcome.Survived], fresh.Mutants.Select(mutant => mutant.Outcome));
        Assert.Equal(fresh.Mutants.Select(Identity), warm.Mutants.Select(Identity));
        // The warm host did report the false kill before its final control failed.
        Assert.True(log.Any(line => line == $"Warm first tests killed {fresh.Mutants[1].Id}."), string.Join('\n', log));
        Assert.Single(log, "Starting over without the warm test host.");
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task ALeakStartsOverAtTheNextControlDuringTheRun()
    {
        // The first mutant leaks a switch, which makes the second one fail although no test can tell it from the original.
        // The mutants in Total are killed either way, so the run reaches the control before its last mutant.
        using var fixture = new Fixture("", """
            public static class Calculator
            {
                public static int Tested(int a, int b) => Leak(Sum(a, b));
                private static int Sum(int a, int b) => a + b;
                public static int Stable() => Zero(System.AppContext.TryGetSwitch("Calculator.Leak", out _) ? 1 : 0);
                private static int Zero(int leaked) => leaked - leaked;
                private static int Leak(int sum)
                {
                    if (int.IsNegative(sum))
                        typeof(System.AppContext).GetMethod("SetSwitch")!.Invoke(null, new object[] { "Calculator.Leak", true });
                    return sum;
                }
                public static int Total(int a) => a + a + a + a;
            }
            """, Tests("""
            public class CalculatorTests
            {
                [Fact] public void Adds() => Assert.Equal(5, Calculator.Tested(2, 3));
                [Fact] public void IsStable() => Assert.Equal(0, Calculator.Stable());
                [Fact] public void AddsAll() => Assert.Equal(4, Calculator.Total(1));
            }
            public class OtherTests
            {
                [Fact] public void StartsClean() => Assert.False(System.AppContext.TryGetSwitch("Calculator.Leak", out _));
            }
            """));
        var log = new List<string>();
        var warm = await fixture.RunWarmAssemblyAsync(log.Add, killsPerControl: 2);

        Assert.Equal([Outcome.Killed, Outcome.Survived, Outcome.Killed, Outcome.Killed, Outcome.Killed], warm.Mutants.Select(mutant => mutant.Outcome));
        // The warm host did report the false kill. It stopped at the control and did not run the other mutants.
        Assert.True(log.Contains($"Warm first tests killed {warm.Mutants[1].Id}."), string.Join('\n', log));
        AssertWarm(log, 3);
        Assert.Single(log, line => line.StartsWith("Warm control failed. ", StringComparison.Ordinal));
        Assert.DoesNotContain(log, line => line.StartsWith("Warm final control", StringComparison.Ordinal));
        Assert.Single(log, "Starting over without the warm test host.");
        fixture.AssertInputsUnchanged();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KillsOfAProcessThatEndedEarlyAreRepeated(bool leaks)
    {
        // A mutant in Stored writes a file, which ends the process. The last process then never saw the leaked switch.
        using var fixture = new Fixture("", """
            public static class Calculator
            {
                public static int Tested(int a, int b)
                {
                    var sum = a + b;
                    if (sum < 0)
                        LEAK
                    return sum;
                }
                public static int Difference(int a, int b) => a - b;
                public static int Unused() => 2 + 2;
                public static void Stored(int value)
                {
                    if (value < 0)
                        System.IO.File.WriteAllText("stored.txt", "");
                }
            }
            """.Replace("LEAK", leaks
                ? """typeof(System.AppContext).GetMethod("SetSwitch")!.Invoke(null, new object[] { "Calculator.Leak", true });"""
                : "sum = 0;"), Tests("""
            public class SumTests
            {
                [Fact]
                public void AddsAndSubtracts()
                {
                    Calculator.Stored(1);
                    Assert.False(System.AppContext.TryGetSwitch("Calculator.Leak", out _));
                    Assert.Equal(1, Calculator.Difference(3, 2));
                    Assert.Equal(5, Calculator.Tested(2, 3));
                }
            }
            """));
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync();
        var warm = await fixture.RunWarmAssemblyAsync(log.Add);

        Assert.Equal(fresh.Mutants.Select(Identity), warm.Mutants.Select(Identity));
        Assert.True(log.Any(line => line.StartsWith("Warm process retired after ", StringComparison.Ordinal)), string.Join('\n', log));
        Assert.Equal(leaks, log.Contains("Starting over without the warm test host."));
        if (!leaks)
            Assert.Contains(log, line => line.StartsWith("Warm kill repeated ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StoppingWhileTestClassesWaitKeepsTheProcess()
    {
        // Only two of the classes run at once. A failure cancels the others, and xUnit 2.9 leaves that exception unhandled.
        using var fixture = new Fixture("", TwoMethods, Tests($$"""
            [assembly: CollectionBehavior(MaxParallelThreads = 2)]

            public abstract class Waiting
            {
                [Fact]
                public void Calculates()
                {
                    System.Threading.Thread.Sleep(30);
                    Assert.Equal(7, Calculator.Sum(1, 2, 4));
                    Assert.Equal(1, Calculator.Difference(3, 2));
                }
            }
            {{string.Join('\n', Enumerable.Range(1, 20).Select(number => $"public class Tests{number} : Waiting {{ }}"))}}
            """));
        var log = new List<string>();
        var fresh = await fixture.RunNativeAsync();
        var warm = await fixture.RunWarmAssemblyAsync(log.Add);

        Assert.Equal([Outcome.Killed, Outcome.Killed, Outcome.Killed, Outcome.Survived], fresh.Mutants.Select(mutant => mutant.Outcome));
        Assert.Equal(fresh.Mutants.Select(Identity), warm.Mutants.Select(Identity));
        AssertWarm(log, 4);
        Assert.False(log.Any(line => line.StartsWith("Warm process retired after ", StringComparison.Ordinal)), string.Join('\n', log));
    }

    [Fact]
    public async Task AKillReportedJustBeforeACrashIsRepeated()
    {
        // The mutant in Difference makes a timer of .NET crash the process later, when nothing refers to the mutant any more.
        // The control before the next mutant waits for that crash. Files outside the working copy make both happen only once.
        var marks = Directory.CreateTempSubdirectory("rmut-crash-");
        try
        {
            using var fixture = new Fixture("", TwoMethods, Tests($$"""
                using System.IO;
                using System.Threading;

                public class SumTests { [Fact] public void Adds() => Assert.Equal(7, Calculator.Sum(1, 2, 4)); }
                public class DifferenceTests
                {
                    private const string Armed = @"{{Path.Combine(marks.FullName, "armed")}}";
                    private const string Awaited = @"{{Path.Combine(marks.FullName, "awaited")}}";

                    [Fact]
                    public void Subtracts()
                    {
                        if (File.Exists(Armed) && !File.Exists(Awaited))
                        {
                            File.WriteAllText(Awaited, "");
                            Thread.Sleep(60_000);
                        }
                        var difference = Calculator.Difference(3, 2);
                        if (difference != 1 && !File.Exists(Armed))
                        {
                            File.WriteAllText(Armed, "");
                            CrashLater();
                        }
                        Assert.Equal(1, difference);
                    }

                    private static void CrashLater()
                    {
                        var barrier = new Barrier(1);
                        barrier.Dispose();
                        using (ExecutionContext.SuppressFlow())
                            new CancellationTokenSource(5_000).Token.Register(barrier.SignalAndWait);
                    }
                }
                """));
            var log = new List<string>();
            var warm = await fixture.RunWarmAssemblyAsync(log.Add);
            var fresh = await fixture.RunNativeAsync();

            Assert.True(fresh.Mutants.Select(Identity).SequenceEqual(warm.Mutants.Select(Identity)), string.Join('\n', log));
            Assert.Equal([Outcome.Killed, Outcome.Killed, Outcome.Killed, Outcome.Survived], warm.Mutants.Select(mutant => mutant.Outcome));
            // The kill was reported by a process that still ran, and the crash came after it.
            var reported = log.IndexOf($"Warm execution {warm.Mutants[2].Id}");
            var crashed = log.FindIndex(line => line.EndsWith("The control with these tests ended as Crashed.", StringComparison.Ordinal));
            Assert.True(reported >= 0 && reported < crashed, string.Join('\n', log));
            Assert.True(log.IndexOf($"Warm kill repeated {warm.Mutants[2].Id}.") > crashed, string.Join('\n', log));
            Assert.DoesNotContain("Starting over without the warm test host.", log);
        }
        finally
        {
            marks.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AControlThatHangsTurnsTheFirstTestsOff()
    {
        // This assembly runs from <repository>/tests/Rmut.Cli.Tests/bin/<configuration>/net10.0.
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var repository = output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
        using var template = new Workspace(Path.Combine(repository, "fixtures", "WarmHost", "XunitStopTests", "bin", output.Parent.Name, "net10.0"),
            CancellationToken.None, includeBuildOutputs: true);
        var log = new List<string>();
        await using var warm = await WarmExecution.TryStartAsync(template, Path.Combine(template.Root, "XunitStopTests.dll"), WarmExecution.BySwitch("RMUT"), 15,
            TimeSpan.FromSeconds(30), log.Add, CancellationToken.None);
        Assert.True(warm is not null, string.Join('\n', log));

        // The test that kills this mutant hangs when it runs without the others.
        foreach (var id in new[] { "needs-others", "none", "needs-others", "none" })
            Assert.True((await warm.EvaluateAsync(id, CancellationToken.None))?.Outcome == (id == "none" ? Outcome.Passed : Outcome.TestFailed),
                string.Join('\n', log));

        Assert.Equal(["Warm first tests are off. Their control ended the process. The run timed out."],
            log.Where(line => line.StartsWith("Warm first tests ", StringComparison.Ordinal)));
        Assert.True(await warm.ConfirmAsync(CancellationToken.None), string.Join('\n', log));
    }

    [Theory]
    // The 16th run ends the process, so 15 of these kills are repeated. The twelfth repetition ends the next process before
    // any control, so it runs again, and so do ten before it. The first one was clear, because it ran first in its process.
    [InlineData(16, new[] { 16, 28 }, 0, 26)]
    // Two processes each lose 29 kills. A control covers the first 51 of the 58 repetitions, so when the 55th ends the
    // process, only that one and the three before it run again.
    [InlineData(60, new[] { 30, 60, 115 }, 0, 62)]
    // The first kill is clear, and a control covers the next 50. The 55th ends the process, so only four are repeated.
    [InlineData(55, new[] { 55 }, 1, 4)]
    public async Task AProcessThatEndsLosesOnlyTheKillsSinceTheLastControl(int kills, int[] last, int controls, int repeated)
    {
        // This assembly runs from <repository>/tests/Rmut.Cli.Tests/bin/<configuration>/net10.0.
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var repository = output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
        using var template = new Workspace(Path.Combine(repository, "fixtures", "WarmHost", "XunitStopTests", "bin", output.Parent.Name, "net10.0"),
            CancellationToken.None, includeBuildOutputs: true);
        var marks = Directory.CreateTempSubdirectory("rmut-count-");
        try
        {
            var log = new List<string>();
            await using var warm = await WarmExecution.TryStartAsync(template, Path.Combine(template.Root, "XunitStopTests.dll"), WarmExecution.BySwitch("RMUT"), 15,
                TimeSpan.FromSeconds(30), log.Add, CancellationToken.None);
            Assert.True(warm is not null, string.Join('\n', log));

            var id = $"count,{Path.Combine(marks.FullName, "runs")},{string.Join(',', last)}";
            for (var kill = 0; kill < kills; kill++)
                Assert.True((await warm.EvaluateAsync(id, CancellationToken.None))?.Outcome == Outcome.TestFailed, string.Join('\n', log));

            Assert.True(await warm.ConfirmAsync(CancellationToken.None), string.Join('\n', log));
            Assert.True(log.Count(line => line.StartsWith("Warm process retired after ", StringComparison.Ordinal)) == last.Length, string.Join('\n', log));
            Assert.True(log.Count(line => line.StartsWith("Warm control: ", StringComparison.Ordinal)) == controls, string.Join('\n', log));
            Assert.True(log.Count(line => line.StartsWith("Warm kill repeated ", StringComparison.Ordinal)) == repeated, string.Join('\n', log));
        }
        finally
        {
            marks.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, new[] { "Warm process compiles quickly." })]
    // The original code passes normally and then fails with quick compiling, so the process must compile normally again.
    [InlineData(true, new[] { "Warm process compiles normally." })]
    public async Task TheProcessCompilesQuicklyOnlyAfterTheOriginalCodePassedThatWay(bool fails, string[] expected)
    {
        // This assembly runs from <repository>/tests/Rmut.Cli.Tests/bin/<configuration>/net10.0.
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var repository = output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
        using var template = new Workspace(Path.Combine(repository, "fixtures", "WarmHost", "XunitStopTests", "bin", output.Parent.Name, "net10.0"),
            CancellationToken.None, includeBuildOutputs: true);
        var log = new List<string>();
        var controls = 0;
        Task<WarmMutant?> SelectAsync(string? id, CancellationToken cancellation) => Task.FromResult<WarmMutant?>(
            new WarmMutant(id is null && ++controls == 2 && fails ? new() { ["RMUT"] = "fail" } : id is null ? [] : new() { ["RMUT"] = id }, []));
        await using var warm = await WarmExecution.TryStartAsync(template, Path.Combine(template.Root, "XunitStopTests.dll"), SelectAsync, 15,
            TimeSpan.FromSeconds(30), log.Add, CancellationToken.None, mutantCount: int.MaxValue, compileShare: 0);

        Assert.True(warm is not null, string.Join('\n', log));
        Assert.Equal(2, controls);
        Assert.Equal(expected, log.Where(line => line.StartsWith("Warm process compiles ", StringComparison.Ordinal)).Select(line => line[..(line.IndexOf('.') + 1)]));
        // This mutant fails its test in a process that compiles normally.
        if (OperatingSystem.IsLinux())
            Assert.Equal(fails ? Outcome.TestFailed : Outcome.Passed, (await warm.EvaluateAsync("quick", CancellationToken.None))?.Outcome);
    }

    [Theory]
    [InlineData(600, 800, 1.0, 100, true)]
    // Most of the time goes into the tests themselves.
    [InlineData(4900, 34300, 32.0, 10000, false)]
    // Too few mutants to earn back another control.
    [InlineData(600, 800, 1.0, 10, false)]
    [InlineData(600, 800, 1.0, 0, false)]
    public void QuickCompilingHasToPayOff(double compiling, double processor, double seconds, int mutants, bool expected) =>
        Assert.Equal(expected, WarmExecution.IsWorthCompilingQuickly(
            new Rmut.TestHost.WarmResult(Rmut.TestHost.WarmOutcome.Passed) { CompileTime = compiling, ProcessorTime = processor },
            TimeSpan.FromSeconds(seconds), mutants, WarmExecution.DefaultCompileShare));

    private sealed partial class Fixture
    {
        public Task<RunReport> RunWarmAssemblyAsync(Action<string> log, int killsPerControl = WarmExecution.DefaultKillsPerControl) => NativeRunner.RunAsync(options with
        {
            Switched = true,
            SwitchedTestAssembly = "bin/Debug/net10.0/Calculator.Tests.dll",
            WarmTestHost = true,
            KillsPerControl = killsPerControl
        }, TimeSpan.FromMinutes(2), log, CancellationToken.None);
    }
}
