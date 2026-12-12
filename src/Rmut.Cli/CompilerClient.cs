using System.Diagnostics;
using System.Runtime.Loader;
using System.Text.Json;

namespace Rmut.Cli;

// Reuse the SDK command-line client only. Each request still invokes csc with
// the complete captured arguments against a newly restored source tree.
internal sealed class CompilerClient : IDisposable
{
    private readonly Process process;

    internal CompilerClient(string compiler, string pipe)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(compiler)!,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in new[] { "exec", typeof(CompilerClient).Assembly.Location, "compiler-client", compiler, pipe })
            start.ArgumentList.Add(arg);
        process = Process.Start(start) ?? throw new IOException("Cannot start the SDK compiler client.");
        _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
    }

    private sealed record Request(string Directory, string[] Arguments);

    internal async Task<ProcessResult> CompileAsync(string directory, string[] arguments, CancellationToken token)
    {
        var request = JsonSerializer.Serialize(new Request(directory, arguments));
        await process.StandardInput.WriteLineAsync(request.AsMemory(), token);
        var response = await process.StandardOutput.ReadLineAsync(token) ?? throw new EndOfStreamException();
        return JsonSerializer.Deserialize<ProcessResult>(response) ?? throw new InvalidDataException();
    }

    internal static int Run(string compiler, string pipe)
    {
        var home = Path.GetDirectoryName(compiler)!;
        // The SDK client locates VBCSCompiler relative to the application base.
        AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", home + Path.DirectorySeparatorChar);
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var path = Path.Combine(home, name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };
        var main = AssemblyLoadContext.Default.LoadFromAssemblyPath(compiler).EntryPoint!;
        using var responses = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        while (Console.ReadLine() is { } line)
        {
            var request = JsonSerializer.Deserialize<Request>(line)!;
            using var output = new StringWriter();
            using var error = new StringWriter();
            Console.SetOut(output);
            Console.SetError(error);
            // Snapshot restoration replaces the directory inode between requests.
            Directory.SetCurrentDirectory(request.Directory);
            string[] arguments = [$"/shared:{pipe}", "/noconfig", .. request.Arguments];
            var exit = (int)main.Invoke(null, [arguments])!;
            Directory.SetCurrentDirectory(home);
            responses.WriteLine(JsonSerializer.Serialize(new ProcessResult(exit, output.ToString(), error.ToString())));
        }
        return 0;
    }

    public void Dispose()
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) when (process.HasExited) { }
        finally
        {
            process.WaitForExit();
            process.Dispose();
        }
    }
}
