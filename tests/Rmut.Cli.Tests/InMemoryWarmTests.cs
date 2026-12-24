using Xunit;

namespace Rmut.Cli.Tests;

public sealed partial class MutationRunnerTests
{
    [Fact]
    public async Task WarmHostRunsMutantsBuiltInMemory()
    {
        using var outside = OutsideTheTestBuild();
        // The static counter would fail the test of the second mutant if the first one's code were still in use.
        using var fixture = new Fixture("""
            Assert.Equal(1, Calculator.Count());
            Assert.Equal(System.IO.Path.Combine(System.AppContext.BaseDirectory, "Calculator.dll"), typeof(Calculator).Assembly.Location);
            Assert.Equal(5, Calculator.Tested());
            Assert.Equal(0, Calculator.Depth(3));
            Assert.Equal(7, Calculator.Limit);
            Assert.Equal(8, Calculator.Last());
            """, """
            public static class Calculator
            {
                private static int calls;
                public static int Count() => ++calls;
                public static int Untested() => 3 + 2;
                public static int Tested() => 3 + 2;
                private const int Invalid = 3 * 0;
                public const int Limit = 4 + 3;
                public static int Unused() => 3 + 2;
                public static int Depth(int value) => value is 0 ? 0 : Depth(value - 1);
                public static int Last() => 6 + 2;
            }
            """);
        var log = new List<string>();

        var report = await fixture.RunInMemoryAsync(log.Add, warm: true);

        var lines = string.Join('\n', log);
        Assert.True(report.Baseline.Outcome == Outcome.Passed, report.Baseline.Details);
        // The mutant of the constant gets a normal build. The one that never ends its recursion crashes every process.
        (Outcome Outcome, string Log)[] expected =
        [
            (Outcome.Survived, "Warm execution {0}"), (Outcome.Killed, "Warm execution {0}"), (Outcome.BuildFailed, "In-memory build {0}"),
            (Outcome.Killed, "In-memory build not used for {0}. The mutant changes the reference assembly."),
            (Outcome.Survived, "Warm execution {0}"), (Outcome.RunnerError, "In-memory build repeated for {0}. The tests ended as RunnerError."),
            (Outcome.Killed, "Warm execution {0}")
        ];
        Assert.Equal(expected.Select(mutant => mutant.Outcome), report.Mutants.Select(mutant => mutant.Outcome));
        foreach (var (mutant, (_, line)) in report.Mutants.Zip(expected))
            Assert.True(log.Contains(string.Format(line, mutant.Id)), $"{mutant.Id} at line {mutant.Line}\n{lines}");

        // The process of the first kill crashed before its control, so that kill is repeated. Every control has to
        // run the original code, also after the last mutant, which the tests kill.
        Assert.True(log.Contains($"Warm kill repeated {report.Mutants[1].Id}."), lines);
        Assert.True(log.Any(line => line.StartsWith("Warm final control: ", StringComparison.Ordinal)), lines);
        Assert.False(log.Any(line => line.Contains("control failed") || line.Contains("leave out") || line.StartsWith("Starting over")), lines);
        fixture.AssertInputsUnchanged();
    }
}
