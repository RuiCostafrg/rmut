using Microsoft.VisualStudio.TestTools.UnitTesting;
using WarmFixture;

[TestClass]
public class Tests
{
    [TestMethod] public void Adds() => Assert.AreEqual(7, Subject.Add(3, 4));
    [TestMethod, DataRow(1), DataRow(2)] public void Compares(int value) => Assert.IsTrue(Subject.Same(value, value));
    [TestMethod, Ignore("Skipped tests must not count.")] public void Skipped() => Assert.Fail();

    [TestMethod]
    public async Task Touches()
    {
        await Task.Yield();
        Subject.Unasserted(2, 3);
        Subject.Touch();
    }
}
