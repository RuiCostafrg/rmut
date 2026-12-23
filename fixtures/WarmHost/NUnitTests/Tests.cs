using NUnit.Framework;
using WarmFixture;

public class Tests
{
    [Test] public void Adds() => Assert.That(Subject.Add(3, 4), Is.EqualTo(7));
    [TestCase(1), TestCase(2)] public void Compares(int value) => Assert.That(Subject.Same(value, value));
    [TestCase(TestName = "A name of its own"), Explicit("Runs only when a test selects it.")] public void Renamed() => Assert.Pass();
    [Test, Ignore("Skipped tests must not count.")] public void Skipped() => Assert.Fail();

    [Test]
    public async Task Touches()
    {
        await Task.Yield();
        Subject.Unasserted(2, 3);
        Subject.Touch();
    }
}
