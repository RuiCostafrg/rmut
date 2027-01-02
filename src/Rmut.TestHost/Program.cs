using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text.Json;
using Rmut.TestHost;

switch (args)
{
    case ["--serve", var pipeName, var root, var testAssembly, .. var options]:
        // .NET read this when the process started. A process that a test starts must not get it.
        if (options is [WarmTestHost.QuickOption])
            Environment.SetEnvironmentVariable(WarmTestHost.QuickVariable, null);
        await using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await pipe.ConnectAsync(10_000);
            using var reader = new StreamReader(pipe, leaveOpen: true);
            await using var writer = new StreamWriter(pipe, leaveOpen: true);
            await HostLoop.ServeAsync(testAssembly, root, reader, writer);
        }
        // Threads that a mutant left behind must not keep the process alive.
        Environment.Exit(0);
        return 0;

    case [var assembly, var selector, .. { Length: > 0 } mutants] when !assembly.StartsWith('-'):
        var path = Path.GetFullPath(assembly);
        var output = Path.GetDirectoryName(path)!;
        string[] Values(string option) =>
            [.. mutants.Where(argument => argument.StartsWith(option)).Select(argument => argument[option.Length..])];
        var tests = Values("--test=");
        var run = new WarmRun(tests.Length == 0 ? null : tests, mutants.Contains("--stop"));
        var timeout = TimeSpan.FromSeconds(Values("--timeout=") is [var seconds, ..] ? double.Parse(seconds, CultureInfo.InvariantCulture) : 60);
        var workers = Values("--workers=") is [var count, ..] ? int.Parse(count, CultureInfo.InvariantCulture) : 1;
        mutants = [.. mutants.Where(argument => !argument.StartsWith("--"))];
        await using (var pool = new WarmTestHostPool(workers, _ => WorkspaceCopy.Create(output, path), timeout))
        {
            var total = Stopwatch.StartNew();
            var runs = mutants.Select(async mutant =>
            {
                var result = await pool.RunAsync(new Dictionary<string, string> { [selector] = mutant }, run);
                return $"{mutant} {JsonSerializer.Serialize(result with { Tests = [] }, Protocol.Json)}";
            }).ToArray();
            var last = TimeSpan.Zero;
            try
            {
                foreach (var finished in runs)
                {
                    var line = await finished;
                    Console.WriteLine($"+{(total.Elapsed - last).TotalMilliseconds:F0} ms {line}");
                    last = total.Elapsed;
                }
            }
            finally
            {
                // One failed run must not stop the processes of the others.
                await Task.WhenAll(runs).ContinueWith(_ => { }, TaskScheduler.Default);
            }
            Console.WriteLine($"{pool.Starts} process(es) for {mutants.Length} mutant(s) in {total.ElapsedMilliseconds} ms");
        }
        return 0;

    default:
        Console.Error.WriteLine("Usage: rmut-testhost <test assembly> <environment variable> <mutant id>... [--test=<name>...] [--stop] [--timeout=<seconds>] [--workers=<count>]");
        return 1;
}
