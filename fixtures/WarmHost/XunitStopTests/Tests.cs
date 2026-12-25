using Xunit;

// Only two of these classes run at once. The others wait, and a failure cancels them. The time they take keeps some waiting.
public class C01 : Waiting;
public class C02 : Waiting;
public class C03 : Waiting;
public class C04 : Waiting;
public class C05 : Waiting;
public class C06 : Waiting;
public class C07 : Waiting;
public class C08 : Waiting;
public class C09 : Waiting;
public class C10 : Waiting;
public class C11 : Waiting;

public abstract class Waiting
{
    [Fact]
    public void Works()
    {
        Mutant.OthersRan.Set();
        Thread.Sleep(30);
        // An exception of the project must still end the process, even one of the kind that stopping xUnit causes.
        if (Mutant.Is("crash"))
            new Thread(() => new SemaphoreSlim(0).Wait(new CancellationTokenSource(20).Token)).Start();
        // A file that changed ends the process after the run.
        if (Mutant.Is("fail-and-write"))
            File.WriteAllText($"{GetType().Name}.txt", "");
        Assert.False(Mutant.Is("fail") || Mutant.Is("fail-and-write") || Mutant.Is("crash"));
        Assert.True(Mutant.Is("late") || Environment.GetEnvironmentVariable(Late.Trace) is null);
    }
}

public class Late
{
    public const string Trace = "WARM_LATE";

    [Fact]
    public void Works()
    {
        Mutant.OthersRan.Set();
        if (!Mutant.Is("late"))
            return;
        // The other class now fails and stops the run while this test still works.
        Mutant.LateStarted.Set();
        Thread.Sleep(50);
        Environment.SetEnvironmentVariable(Trace, "1");
    }
}

public class Stops
{
    [Fact]
    public void Works()
    {
        Mutant.OthersRan.Set();
        if (Mutant.Is("late"))
            Assert.False(Mutant.LateStarted.Wait(TimeSpan.FromSeconds(10)));
    }
}

public class NeedsOthers
{
    [Fact]
    public void Works()
    {
        // Without the other classes this test never ends.
        Mutant.OthersRan.Wait();
        Assert.False(Mutant.Is("needs-others"));
    }
}

public static class Mutant
{
    public static readonly ManualResetEventSlim OthersRan = new();
    public static readonly ManualResetEventSlim LateStarted = new();

    public static bool Is(string id) => Environment.GetEnvironmentVariable("RMUT") == id;
}
