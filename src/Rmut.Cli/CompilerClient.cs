using System.Diagnostics;
using System.Runtime.Loader;
using System.Text.Json;

namespace Rmut.Cli;

// Reuse the SDK command-line client only. Each request still invokes csc with
// the complete captured arguments against a newly restored source tree.
internal sealed class CompilerClient : IDisposable
{
    private readonly Process process;
    private readonly Task<string> standardError;

    internal CompilerClient(string compiler, string pipe, bool localHost = false)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(compiler)!,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in new[] { "exec", typeof(CompilerClient).Assembly.Location, localHost ? "local-compiler-client" : "compiler-client", compiler, pipe })
            start.ArgumentList.Add(arg);
        if (localHost && DisableTieredPgo(key => start.Environment.TryGetValue(key, out var value) ? value : null))
            start.Environment["DOTNET_TieredPGO"] = "0";
        if (localHost && EvaluationSession.PrivateHeapMiB("classification",
                key => start.Environment.TryGetValue(key, out var value) ? value : null) is { } limit)
            start.Environment["DOTNET_GCHeapHardLimit"] = $"0x{limit << 20:X}";
        process = Process.Start(start) ?? throw new IOException("Cannot start the SDK compiler client.");
        standardError = DrainErrorAsync(process.StandardError);
    }

    internal static bool DisableTieredPgo(Func<string, string?> read) =>
        read("RMUT_MEMORY_EDITS") == "1" &&
        read("DOTNET_TieredPGO") is null && read("COMPlus_TieredPGO") is null;

    // Drain continuously to avoid blocking the child, but retain only the
    // beginning of the diagnostic (exception type and message).
    private static async Task<string> DrainErrorAsync(StreamReader reader)
    {
        const int limit = 4096;
        var buffer = new char[1024];
        var message = new System.Text.StringBuilder();
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory())) > 0)
                message.Append(buffer, 0, Math.Min(read, limit - message.Length));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        return message.ToString().Trim();
    }

    internal async Task<string> StopAfterFailureAsync()
    {
        try
        {
            Stop();
            // An inherited pipe must not hold up the fallback indefinitely.
            return await standardError.WaitAsync(TimeSpan.FromSeconds(1));
        }
        catch (TimeoutException)
        {
            return "";
        }
        finally
        {
            process.Dispose();
        }
    }

    internal sealed record Edit(string Path, string Content, bool WriteOutputs = false, bool CheckEmptyBody = false);
    // This stream is serial. A null argument list refers only to the last
    // acknowledged edit in this child, never to a cached compile result.
    private string[]? previousArguments;
    private string? previousDirectory;
    private byte[]? previousReference;
    internal int RepeatedReferences { get; private set; }
    internal long ReferenceBytesSaved { get; private set; }
    internal int RepeatedPlans { get; private set; }
    private sealed record Request(string Directory, string[]? Arguments, bool Audit = false, bool Emit = false, Edit? Edit = null, bool AllowRepeat = false);

    internal async Task<ProcessResult> CompileAsync(string directory, string[] arguments, CancellationToken token, bool audit = false, bool emit = false, Edit? edit = null)
    {
        var repeat = edit is not null && previousDirectory == directory &&
            previousArguments is not null && previousArguments.AsSpan().SequenceEqual(arguments);
        var request = JsonSerializer.Serialize(new Request(directory, repeat ? null : arguments, audit, emit, edit,
            AllowRepeat: edit is { WriteOutputs: false } && previousReference is not null));
        await process.StandardInput.WriteLineAsync(request.AsMemory(), token);
        var response = await process.StandardOutput.ReadLineAsync(token) ?? throw new EndOfStreamException();
        var result = JsonSerializer.Deserialize<ProcessResult>(response) ?? throw new InvalidDataException();
        if (result.RepeatReference)
        {
            if (previousReference is null || edit is not { WriteOutputs: false } ||
                !result.IncrementalEmission || result.ExitCode != 0 || result.InMemoryReference is not null)
                throw new InvalidDataException("Unexpected repeated compiler reference.");
            RepeatedReferences++;
            ReferenceBytesSaved += previousReference.Length;
            result = result with { RepeatReference = false, InMemoryReference = [.. previousReference] };
        }
        else if (result.InMemoryReference is { Length: > 0 } bytes)
            previousReference = [.. bytes];
        if (repeat) RepeatedPlans++;
        else if (edit is not null)
        {
            previousArguments = [.. arguments];
            previousDirectory = directory;
        }
        return result;
    }

    internal static int Run(string compiler, string pipe, bool localHost = false)
    {
        var home = Path.GetDirectoryName(compiler)!;
        // The SDK client locates VBCSCompiler relative to the application base.
        AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", home + Path.DirectorySeparatorChar);
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var path = Path.Combine(home, name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };
        var local = localHost ? new LocalCompilerHost(home) : null;
        var main = local is null ? AssemblyLoadContext.Default.LoadFromAssemblyPath(compiler).EntryPoint! : null;
        using var responses = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        byte[]? lastReference = null;
        string[]? lastPlan = null;
        string? lastDirectory = null;
        while (Console.ReadLine() is { } line)
        {
            var request = JsonSerializer.Deserialize<Request>(line)!;
            if (request.Arguments is null)
            {
                if (request.Edit is null || lastPlan is null || lastDirectory != request.Directory)
                    throw new InvalidDataException("No matching compiler plan.");
                request = request with { Arguments = lastPlan };
            }
            else if (request.Edit is not null)
            {
                lastPlan = request.Arguments;
                lastDirectory = request.Directory;
            }
            using var output = new StringWriter();
            using var error = new StringWriter();
            Console.SetOut(output);
            Console.SetError(error);
            // Snapshot restoration replaces the directory inode between requests.
            Directory.SetCurrentDirectory(request.Directory);
            ProcessResult result;
            if (local is not null)
                result = local.Compile(request.Directory, request.Arguments, request.Audit, request.Emit, request.Edit);
            else if (request.Edit is not null)
                throw new InvalidDataException("A source edit requires an incremental compiler.");
            else
            {
                string[] arguments = [$"/shared:{pipe}", "/noconfig", .. request.Arguments];
                var exit = (int)main!.Invoke(null, [arguments])!;
                result = new ProcessResult(exit, output.ToString(), error.ToString());
            }
            if (local is not null && (request.Edit is not null || Environment.GetEnvironmentVariable("RMUT_MEMORY_EDITS") == "1"))
            {
                // Latest process totals also include startup and any prior downstream requests.
                var pgo = Environment.GetEnvironmentVariable("DOTNET_TieredPGO") ??
                    Environment.GetEnvironmentVariable("COMPlus_TieredPGO");
                var gc = GC.GetGCMemoryInfo();
                result = result with { Counters = new CompilerCounters(
                    Environment.CpuUsage.TotalTime.TotalMilliseconds,
                    System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds, GC.GetTotalAllocatedBytes(),
                    GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
                    pgo == "0" ? "disabled" : "inherited", GC.GetTotalPauseDuration().TotalMilliseconds,
                    gc.TotalCommittedBytes, gc.TotalAvailableMemoryBytes,
                    System.Runtime.JitInfo.GetCompiledMethodCount(), System.Runtime.JitInfo.GetCompiledILBytes()) };
            }
            // Only compress the response after independent emission and a full
            // byte comparison. Errors and downstream disk writes carry no image.
            if (result.InMemoryReference is { Length: > 0 } image)
            {
                if (request.AllowRepeat && image.AsSpan().SequenceEqual(lastReference))
                    result = result with { RepeatReference = true, InMemoryReference = null };
                else
                    lastReference = image;
            }
            Directory.SetCurrentDirectory(home);
            responses.WriteLine(JsonSerializer.Serialize(result));
        }
        return 0;
    }

    private void Stop()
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
        }
    }

    public void Dispose()
    {
        try { Stop(); }
        finally { process.Dispose(); }
    }
}
