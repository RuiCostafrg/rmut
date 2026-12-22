using System.Diagnostics;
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
        await using (var host = new WarmTestHost(_ => WorkspaceCopy.Create(output, path), TimeSpan.FromMinutes(1)))
        {
            // An argument such as --test=Namespace.Class.Method selects a test, and --stop ends a run at its first failure.
            var tests = mutants.Where(argument => argument.StartsWith("--test=")).Select(argument => argument["--test=".Length..]).ToArray();
            var run = new WarmRun(tests.Length == 0 ? null : tests, mutants.Contains("--stop"));
            mutants = [.. mutants.Where(argument => !argument.StartsWith("--"))];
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
        Console.Error.WriteLine("Usage: rmut-testhost <test assembly> <environment variable> <mutant id>... [--test=<name>...] [--stop]");
        return 1;
}
