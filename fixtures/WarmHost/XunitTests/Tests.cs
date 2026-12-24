using WarmFixture;
using Xunit;

public class Tests
{
    [Fact] public void Adds() => Assert.Equal(7, Subject.Add(3, 4));
    [Theory, InlineData(1), InlineData(2)] public void Compares(int value) => Assert.True(Subject.Same(value, value));
    [Fact(Skip = "Skipped tests must not count.")] public void Skipped() => Assert.Fail();

    [Fact]
    public async Task Touches()
    {
        await Task.Yield();
        Subject.Unasserted(2, 3);
        Subject.Touch();
        // xUnit remembers the types that these assertions meet.
        switch (Environment.GetEnvironmentVariable("RMUT"))
        {
            case "equal":
                Assert.Equal(new Value(1), new Value(1));
                break;
            case "equal-object":
                Assert.Equal<object>(new Value(1), new Value(1));
                break;
            case "equal-list":
                Assert.Equal([new Value(1)], new List<Value> { new(1) });
                break;
            case "equivalent":
                Assert.Equivalent(new Value(1), new Value(1));
                break;
            case "own-exception":
                throw new ValueException();
        }
    }

    private sealed record Value(int Number);

    private sealed class ValueException : Exception;
}
