using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text.Json;
using Rmut.TestHost;

switch (args)
{
    case ["--serve", var pipeName, var root, var testAssembly]:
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
        mutants = [.. mutants.Where(argument => !argument.StartsWith("--"))];
        await using (var host = new WarmTestHost(_ => WorkspaceCopy.Create(output, path), timeout))
        {
            foreach (var mutant in mutants)
            {
                var clock = Stopwatch.StartNew();
                var result = await host.RunAsync(new Dictionary<string, string> { [selector] = mutant }, run);
                Console.WriteLine($"{mutant} {clock.ElapsedMilliseconds} ms {JsonSerializer.Serialize(result with { Tests = [] }, Protocol.Json)}");
            }
            Console.WriteLine($"{host.Starts} process(es) for {mutants.Length} mutant(s)");
        }
        return 0;

    default:
        Console.Error.WriteLine("Usage: rmut-testhost <test assembly> <environment variable> <mutant id>... [--test=<name>...] [--stop] [--timeout=<seconds>]");
        return 1;
}
