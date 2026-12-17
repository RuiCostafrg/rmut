using System.Diagnostics;

// Process-wide allocations include parallel analyzer and compiler workers.
sealed class PhaseMetrics
{
    private readonly Dictionary<string, List<(double Ms, long Bytes)>> samples = new();
    private long started, allocated;

    public void Start()
    {
        allocated = GC.GetTotalAllocatedBytes(true);
        started = Stopwatch.GetTimestamp();
    }

    public void Reset() => samples.Clear();

    public void Mark(string phase)
    {
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var bytes = GC.GetTotalAllocatedBytes(true) - allocated;
        if (!samples.TryGetValue(phase, out var rows))
            samples.Add(phase, rows = new());
        rows.Add((elapsed, bytes));
        Start();
    }

    public void Print()
    {
        foreach (var (phase, rows) in samples.OrderByDescending(x => x.Value.Sum(r => r.Ms)))
        {
            var times = rows.Select(r => r.Ms).Order().ToArray();
            double Percentile(double p) => times[(int)Math.Ceiling(p * times.Length) - 1];
            Console.WriteLine(FormattableString.Invariant(
                $"{phase}: {rows.Count} calls, {times.Sum():F1} ms total, {Percentile(.5):F2} ms p50, {Percentile(.95):F2} ms p95, {rows.Sum(r => r.Bytes) / 1048576d:F1} MiB allocated"));
        }
    }
}
