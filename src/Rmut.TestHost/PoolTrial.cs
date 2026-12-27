using System.Diagnostics;

namespace Rmut.TestHost;

/// <summary>TRIAL: writes how many threads the pool has while the tests run, whenever that changes.</summary>
internal static class PoolTrial
{
    private static readonly string? path = Environment.GetEnvironmentVariable("RMUT_POOL");
    private static readonly List<string> lines = [];
    private static readonly Stopwatch clock = Stopwatch.StartNew();

    public static void Start()
    {
        if (path is null)
            return;
        var watcher = new Thread(() =>
        {
            var last = (0, 0L);
            while (true)
            {
                var now = (ThreadPool.ThreadCount, ThreadPool.PendingWorkItemCount);
                if (now != last)
                    Note($"threads {now.ThreadCount} waiting {now.PendingWorkItemCount}");
                last = now;
                Thread.Sleep(10);
            }
        }) { IsBackground = true };
        watcher.Start();
    }

    public static void Note(string text)
    {
        if (path is null)
            return;
        lock (lines)
            lines.Add($"{clock.ElapsedMilliseconds} {text}");
    }

    public static void Write()
    {
        if (path is null)
            return;
        ThreadPool.GetMinThreads(out var minimum, out _);
        lock (lines)
        {
            File.AppendAllLines(path, lines.Append($"{clock.ElapsedMilliseconds} minimum {minimum} processors {Environment.ProcessorCount}"));
            lines.Clear();
        }
    }
}
