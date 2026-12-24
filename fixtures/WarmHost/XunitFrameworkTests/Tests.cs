using Xunit;

// Naming a framework makes it the project's own choice, even though this is the default one.
[assembly: TestFramework("Xunit.Sdk.XunitTestFramework", "xunit.execution.dotnet")]

public class Tests
{
    [Fact]
    public void Holds() { }
}

public class ListedTests
{
    public static IEnumerable<object[]> Values
    {
        get
        {
            if (Environment.GetEnvironmentVariable("RMUT") == "listed")
                Environment.Exit(3);
            return [[1]];
        }
    }

    [Theory, MemberData(nameof(Values))]
    public void IsPositive(int value) => Assert.True(value > 0);
}
