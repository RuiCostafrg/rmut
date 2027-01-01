using Xunit;

namespace Rmut.Cli.Tests;

public sealed partial class MutationRunnerTests
{
    /// <summary>
    /// Each part of this code is reached in a way that a simple record of statements would miss, or not reached at all.
    /// The run without coverage tells which outcome is right.
    /// </summary>
    [Fact]
    public async Task OnlyMutantsThatNoTestReachesAreSkipped()
    {
        using var outside = OutsideTheTestBuild();
        const string source = """
            #pragma warning disable CS0162, CS0164
            public static class Calculator
            {
                private static readonly int Started = Start(1);
                private static readonly System.Func<int, int> Kept = Make(true);
                private static int Start(int value) { return value + 1; }
                private static System.Func<int, int> Make(bool known)
                {
                    if (known) return value => value + 2;
                    return value => value + 3; // unreached
                }
                public static int FromStart() => Started * 1;
                public static int Later(int value) => Kept(value);
                public static int Function(int value)
                {
                    return Inner(value);
                    int Inner(int other) => other + 4;
                }
                public static int Constant(int value)
                {
                    switch (value)
                    {
                        case 0:
                            const int Shared = 5 + 6;
                            return 0;
                        case 1:
                            return Shared;
                        default:
                            return value + 7; // unreached
                    }
                }
                public static int Jump(int value)
                {
                    if (value > 100) goto Big;
                    if (value > 10) return value + 8;
                    else return value - 8; // unreached
                    Big: return value + 9;
                }
                public static int Loop(int count)
                {
                    var sum = 0;
                    for (var index = 0; index < count; index = index + 1)
                        if (index == 50)
                            sum = sum + 10; // unreached
                        else
                            sum = sum + 1;
                    while (sum > 1000) { sum = sum - 1; } // unreached
                    return sum;
                }
                public static int Caught(int value)
                {
                    try
                    {
                        if (value == 0) throw new System.ArgumentException("zero");
                        return value + 11; // unreached
                    }
                    catch (System.ArgumentException error) when (error.Message.Length == 4)
                    {
                        return value + 12;
                    }
                    finally
                    {
                        Finished = Finished + 1;
                    }
                }
                public static int Finished;
                public static int Unused() => 2 + 2; // unreached
                public static int Loose(int value) => value + 0;
            }
            public class Thing
            {
                public int Value;
                public Thing(int value)
                {
                    if (value > 5)
                    {
                        Value = value + 13; // unreached
                        return;
                    }
                    Value = value + 14;
                }
            }
            """;
        using var fixture = new Fixture("", source, Tests("""
            public class CalculatorTests
            {
                [Fact] public void Starts() => Assert.Equal(2, Calculator.FromStart());
                [Fact] public void Kept() => Assert.Equal(5, Calculator.Later(3));
                [Fact] public void Functions() => Assert.Equal(5, Calculator.Function(1));
                [Fact] public void Constants() => Assert.Equal(11, Calculator.Constant(1));
                [Fact] public void Jumps() { Assert.Equal(20, Calculator.Jump(12)); Assert.Equal(209, Calculator.Jump(200)); }
                [Fact] public void Loops() => Assert.Equal(3, Calculator.Loop(3));
                [Fact] public void Catches() { Assert.Equal(12, Calculator.Caught(0)); Assert.Equal(1, Calculator.Finished); }
                [Fact] public void Creates() => Assert.Equal(15, new Thing(1).Value);
                [Fact] public void Checks() => Assert.True(Calculator.Loose(1) < 5);
            }
            """));

        var log = new List<string>();
        var runs = await Task.WhenAll(fixture.RunInMemoryAsync(_ => { }, copies: true), fixture.RunInMemoryAsync(log.Add, copies: true, coverage: true));
        var (full, covered) = (runs[0], runs[1]);

        var lines = string.Join('\n', log);
        Assert.True(full.Baseline.Outcome == Outcome.Passed, full.Baseline.Details);
        Assert.Contains(log, line => line.StartsWith("Coverage ready. ", StringComparison.Ordinal));
        Assert.Equal(full.Mutants.Select(mutant => mutant.Id), covered.Mutants.Select(mutant => mutant.Id));
        foreach (var (before, after) in full.Mutants.Zip(covered.Mutants))
        {
            var unreached = source.Split('\n')[before.Line - 1].TrimEnd().EndsWith("// unreached", StringComparison.Ordinal);
            // The condition of the loop on its line runs, although its body does not.
            var expected = unreached && !before.Original.Contains('>') ? Outcome.NoCoverage : before.Outcome;
            Assert.True(expected == after.Outcome && (after.Outcome != Outcome.NoCoverage || before.Outcome == Outcome.Survived),
                $"{before.Line}: {before.Original} → {before.Replacement} {before.Outcome} {after.Outcome}\n{lines}");
        }
        Assert.Contains(covered.Mutants, mutant => mutant.Outcome == Outcome.Survived);
        fixture.AssertInputsUnchanged();
    }

    [Theory]
    [InlineData(new[] { "1\n12\n", "3\n" }, new[] { 1, 3, 12 })]
    [InlineData(new[] { "" }, new int[0])]
    [InlineData(new[] { "1\n12" }, null)]
    [InlineData(new[] { "1\n", "1x\n" }, null)]
    [InlineData(new[] { "1\n\n" }, null)]
    [InlineData(new[] { "1\n999\n" }, null)]
    public void ADamagedRecordIsNoRecord(string[] records, int[]? places) =>
        Assert.Equal(places, InMemoryWorkspace.ReadPlaces(records, [1, 3, 12])?.Order().ToArray());

    [Fact]
    public async Task WithoutARecordEveryMutantIsTested()
    {
        using var outside = OutsideTheTestBuild();
        // The variable that asks for the record disappears before the code under test starts.
        using var fixture = new Fixture("""
            foreach (string name in System.Environment.GetEnvironmentVariables().Keys)
                if (name.EndsWith("_HITS")) System.Environment.SetEnvironmentVariable(name, null);
            Assert.Equal(5, Calculator.Tested());
            """, "public static class Calculator { public static int Tested() => 3 + 2; public static int Untested() => 3 + 2; }");
        var log = new List<string>();

        var report = await fixture.RunInMemoryAsync(log.Add, copies: true, coverage: true);

        Assert.True(log.Contains("Coverage unavailable. The tests recorded nothing."), string.Join('\n', log));
        Assert.Equal([Outcome.Killed, Outcome.Survived], report.Mutants.Select(mutant => mutant.Outcome));
    }
}
