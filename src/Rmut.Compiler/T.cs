namespace Rmut.Compiler;

internal static class T
{
    private static readonly string? File = System.Environment.GetEnvironmentVariable("RMUT_T") is { Length: > 0 } f ? f + "." + System.Environment.ProcessId : null;
    public static double Cpu => System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds;
    public static (long Wall, double Cpu) Now => (System.Diagnostics.Stopwatch.GetTimestamp(), Cpu);
    public static void Log(string name, (long Wall, double Cpu) since) =>
        Add(name, System.Diagnostics.Stopwatch.GetElapsedTime(since.Wall).TotalMilliseconds, Cpu - since.Cpu);
    public static void Add(string name, double ms, double cpu)
    {
        if (File is not null)
            System.IO.File.AppendAllText(File, System.FormattableString.Invariant($"{name} {ms:F1} {cpu:F1} {System.GC.GetTotalMemory(false) >> 20} {System.GC.GetGCMemoryInfo().TotalCommittedBytes >> 20} {System.Environment.WorkingSet >> 20} {System.GC.CollectionCount(0)} {System.GC.CollectionCount(2)}\n"));
    }
}
