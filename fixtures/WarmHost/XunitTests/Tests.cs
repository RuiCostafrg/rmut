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
    }
}
