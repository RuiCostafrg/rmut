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
        Assert.False(Mutant.Is("fail"));
        Assert.True(Mutant.Is("late") || Environment.GetEnvironmentVariable(Late.Trace) is null);
    }
}

/// <summary>
/// Fails, and then throws an exception on another thread. The exception must still end the process, even though it is of
/// the kind that stopping xUnit causes. When this class runs alone, the run cannot end first, because it waits for the
/// fixture.
/// </summary>
public class Crashes(Crashes.AfterTheTest fixture) : IClassFixture<Crashes.AfterTheTest>
{
    [Fact]
    public void Works()
    {
        Assert.NotNull(fixture);
        Mutant.OthersRan.Set();
        Assert.False(Mutant.Is("crash"));
    }

    public class AfterTheTest : IDisposable
    {
        public void Dispose()
        {
            if (!Mutant.Is("crash"))
                return;
            // The delay gives the host time to stop the run because of the failure.
            var thread = new Thread(() => new SemaphoreSlim(0).Wait(new CancellationTokenSource(20).Token));
            thread.Start();
            thread.Join();
        }
    }
}

public class Late
{
    public const string Trace = "WARM_LATE";

    [Fact]
    public void Works()
    {
        Mutant.OthersRan.Set();
        if (Mutant.Is("thread"))
            new Thread(() => { Thread.Sleep(400); Environment.SetEnvironmentVariable(Trace, "1"); }) { IsBackground = true }.Start();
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
        // .NET reads this setting from the runtime configuration of the process.
        if (Mutant.Is("profiled"))
            Assert.True(AppContext.TryGetSwitch("System.Runtime.TieredPGO", out var profiled) && !profiled);
        // The process that this test would start gets the variables that it sees here.
        if (Mutant.Is("compiler"))
            Assert.Null(Environment.GetEnvironmentVariable("DOTNET_JITMinOpts"));
        // Linux shows the variables that the process started with.
        if (Mutant.Is("quick") && OperatingSystem.IsLinux())
            Assert.Contains("DOTNET_JITMinOpts=1", File.ReadAllText("/proc/self/environ").Split('\0'));
        if (!Mutant.CountRun(out var ends))
            return;
        // A file that changed ends the process after the run.
        if (ends)
            File.WriteAllText("changed.txt", "");
        Assert.Fail("The mutant is active.");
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

    /// <summary>
    /// The mutant "count,path,16,28" counts its runs in that file, which all processes share. The 16th and the 28th end their process.
    /// </summary>
    public static bool CountRun(out bool ends)
    {
        ends = false;
        if (Environment.GetEnvironmentVariable("RMUT")?.Split(',') is not ["count", var path, .. var last])
            return false;
        File.AppendAllText(path, "x");
        ends = last.Contains(new FileInfo(path).Length.ToString());
        return true;
    }

    public static bool Is(string id) => Environment.GetEnvironmentVariable("RMUT") == id;
}
