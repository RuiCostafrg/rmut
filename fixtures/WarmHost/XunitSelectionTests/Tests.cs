using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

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

public class NeighborTests
{
    // This test needs static state that only the data of another class sets.
    [Fact]
    public void NeedsAnotherClass() => Assert.True(ListedTests.Listed);
}

[CollectionDefinition("Together")]
public class Together : ICollectionFixture<Counter>;

public sealed class Counter
{
    public int Value;
}

public sealed class LastNameFirst : ITestCaseOrderer
{
    public IEnumerable<T> OrderTestCases<T>(IEnumerable<T> cases) where T : ITestCase =>
        cases.OrderByDescending(test => test.TestMethod.Method.Name, StringComparer.Ordinal);
}

[Collection("Together"), TestCaseOrderer("LastNameFirst", "XunitSelectionTests")]
public class OrderedTests(Counter counter)
{
    [Fact] public void A() => Assert.Equal(3, ++counter.Value);
    [Fact] public void B() => Assert.Equal(2, ++counter.Value);
    [Fact] public void C() => Assert.Equal(1, ++counter.Value);
}

public class ListedTests
{
    public static bool Listed { get; private set; }

    // Only a run that lists the tests of this class reads its data.
    public static IEnumerable<object[]> Values
    {
        get
        {
            if (Mutant.Is("listed"))
                Environment.Exit(3);
            Listed = true;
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
