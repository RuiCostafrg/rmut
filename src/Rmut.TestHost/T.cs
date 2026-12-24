namespace Rmut.TestHost;

internal static class T
{
    private static readonly string? File = System.Environment.GetEnvironmentVariable("RMUT_T") is { Length: > 0 } f ? f + "." + System.Environment.ProcessId : null;
    public static long Now => System.Diagnostics.Stopwatch.GetTimestamp();
    public static void Log(string name, long since)
    {
        if (File is not null)
            System.IO.File.AppendAllText(File, System.FormattableString.Invariant($"{name} {System.Diagnostics.Stopwatch.GetElapsedTime(since).TotalMilliseconds:F1} {System.GC.GetTotalMemory(false) >> 20} {System.GC.GetGCMemoryInfo().TotalCommittedBytes >> 20} {System.Environment.WorkingSet >> 20} {System.GC.CollectionCount(0)} {System.GC.CollectionCount(2)}\n"));
    }
}
