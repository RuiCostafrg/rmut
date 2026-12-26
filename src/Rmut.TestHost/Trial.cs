using System.Diagnostics;
using System.Globalization;

namespace Rmut.TestHost;

/// <summary>TRIAL: writes when each step happened, in seconds since this process started.</summary>
public static class Trial
{
    private static readonly string? Trace = Environment.GetEnvironmentVariable("RMUT_TRIAL_TRACE");
    private static readonly DateTime Started = Process.GetCurrentProcess().StartTime;

    // A file and not a variable, because the run record compares the environment.
    private static readonly string Options = Read();

    public static bool Has(string option) => Options.Split(' ').Contains(option);

    private static string Read()
    {
        var path = Path.Combine(Path.GetTempPath(), "rmut-trial-options");
        return File.Exists(path) ? File.ReadAllText(path).Trim() : "";
    }

    public static double Now => (DateTime.Now - Started).TotalSeconds;

    public static void Mark(string step)
    {
        if (Trace is not null)
            File.AppendAllText(Trace, string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:mm:ss.fff} {Now,7:F3} {step}\n"));
    }
}
