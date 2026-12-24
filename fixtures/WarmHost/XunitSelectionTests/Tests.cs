using Xunit;

internal static class Mutant
{
    public static bool Is(string id) => Environment.GetEnvironmentVariable("RMUT") == id;
}

public class Outer
{
    public class Nested
    {
        // A mutant that removes a value cannot fail the test that used it.
        public static IEnumerable<object[]> Values =>
            new[] { 1, 2, 3 }.Where(value => value != 3 || !Mutant.Is("removed")).Select(value => new object[] { value });

        [Theory, MemberData(nameof(Values))]
        public void IsSmall(int value) => Assert.True(value < 3 || !Mutant.Is("removed"));

        [Fact]
        public void Holds() => Assert.False(Mutant.Is("holds"));
    }
}

public class ListedTests
{
    // Only a run that lists the tests of this class reads its data.
    public static IEnumerable<object[]> Values
    {
        get
        {
            if (Mutant.Is("listed"))
                Environment.Exit(3);
            return [[1]];
        }
    }

    [Theory, MemberData(nameof(Values))]
    public void IsPositive(int value) => Assert.True(value > 0);
}

public sealed class Shared : IDisposable
{
    public void Dispose()
    {
        if (Mutant.Is("dispose"))
            throw new InvalidOperationException("The fixture failed.");
    }
}

public class FixtureTests(Shared shared) : IClassFixture<Shared>
{
    [Fact]
    public void HasAFixture() => Assert.NotNull(shared);
}
