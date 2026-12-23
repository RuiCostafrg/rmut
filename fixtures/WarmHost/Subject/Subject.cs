using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace WarmFixture;

/// <summary>
/// Stands in for instrumented production code. The RMUT variable selects a mutant, as Rmut's switched build does.
/// Most mutants here also damage the process in one specific way.
/// </summary>
public static class Subject
{
    private const string LeakedFile = "leaked.txt";
    private static int loads;
    private static readonly string? Contamination = FindContamination();

    // An explicit static constructor makes the check run before any member can do damage.
    static Subject()
    {
    }

    private static bool Mutant(string id) => Environment.GetEnvironmentVariable("RMUT") == id;

    public static int Add(int left, int right)
    {
        // Static state must start clean, and so must everything the process shares.
        if (Interlocked.Increment(ref loads) != 1)
            throw new InvalidOperationException("Static state leaked.");
        if (Contamination is not null)
            throw new InvalidOperationException(Contamination);
        return Mutant("add") || Mutant("all") ? left - right : left + right;
    }

    public static bool Same(int left, int right) => Mutant("same") || Mutant("all") ? left != right : left == right;

    // No test covers this result, so the mutant survives.
    public static int Unasserted(int left, int right) => Mutant("unasserted") ? left - right : left * right;

    public static void Touch()
    {
        switch (Environment.GetEnvironmentVariable("RMUT"))
        {
            case "environment":
                Environment.SetEnvironmentVariable("WARM_LEAK", "1");
                Environment.SetEnvironmentVariable("PATH", null);
                break;
            case "directory":
                Environment.CurrentDirectory = Path.GetTempPath();
                break;
            case "culture":
                CultureInfo.DefaultThreadCurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                break;
            case "console":
                Console.SetOut(new Marked());
                break;
            case "native-output":
                using (var output = Console.OpenStandardOutput())
                    output.Write("{\"outcome\":\"failed\"}\n"u8);
                break;
            case "thread-pool":
                ThreadPool.SetMinThreads(97, 97);
                break;
            case "trace":
                Trace.Listeners.Clear();
                break;
            case "file":
                File.WriteAllText(LeakedFile, "leaked");
                break;
            case "thread":
                new Thread(() => { while (true) Tick(); }) { IsBackground = true }.Start();
                break;
            case "timer":
                AppDomain.CurrentDomain.ProcessExit += (_, _) => Tick();
                break;
            case "late-crash":
                new Thread(() => { Thread.Sleep(30); throw new InvalidOperationException("late"); }).Start();
                break;
            case "type-cache":
                // .NET keeps what it learns about this type in a cache of its own.
                TypeDescriptor.GetProperties(typeof(Described))[0].GetValue(new Described());
                break;
            case "dynamic":
                // So does the part of .NET that runs dynamic calls.
                dynamic described = new Described();
                described.Name = "dynamic";
                break;
            case "native":
                try
                {
                    NativeCode.Call();
                }
                catch (DllNotFoundException)
                {
                }
                break;
            case "load-from":
                // Reflection hides this call from the scan for unsafe calls.
                typeof(Assembly).GetMethod("LoadFrom", [typeof(string)])!.Invoke(null, [typeof(Subject).Assembly.Location]);
                break;
            case "all":
                throw new InvalidOperationException("Every test fails.");
            case "overflow":
                Recurse(0);
                break;
            case "fail-fast":
                Environment.FailFast("mutant");
                break;
            case "exit":
                Environment.Exit(0);
                break;
            case "hang":
                Thread.Sleep(Timeout.Infinite);
                break;
            case "spin":
                while (true) { }
        }
    }

    private static string? FindContamination()
    {
        ThreadPool.GetMinThreads(out var threads, out _);
        return Environment.GetEnvironmentVariable("WARM_LEAK") is not null ? "Environment leaked."
            : Environment.GetEnvironmentVariable("PATH") is null ? "PATH was lost."
            : File.Exists(Path.Combine(AppContext.BaseDirectory, LeakedFile)) ? "A file leaked."
            // Look for a file here instead of comparing paths, which can differ through a symbolic link.
            : !File.Exists("Subject.dll") ? "The directory leaked."
            : CultureInfo.CurrentCulture.Name == "fr-FR" ? "The culture leaked."
            : threads == 97 ? "The thread pool leaked."
            : Trace.Listeners.Count == 0 ? "The trace listeners leaked."
            : Console.Out.ToString() == Marked.Name ? "The console leaked."
            : null;
    }

    private static void Tick() => Thread.Sleep(1);

    [MethodImpl(MethodImplOptions.NoOptimization)]
    private static int Recurse(int depth) => Recurse(depth + 1) + 1;

    private sealed class Described
    {
        [Description("described")]
        public string Name { get; set; } = "name";
    }

    private sealed class Marked : StringWriter
    {
        public const string Name = "marked";
        public override string ToString() => Name;
    }
}
