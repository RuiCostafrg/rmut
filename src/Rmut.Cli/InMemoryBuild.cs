using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Rmut.Compiler;

namespace Rmut.Cli;

/// <summary>
/// Compiles mutants of one project in a separate process that keeps the project in memory, and puts the result into a
/// copy of the original build. A mutant for which this could differ from a normal build is left to the normal build.
/// </summary>
internal sealed class InMemoryBuild : IAsyncDisposable
{
    private readonly BuildRecord record;
    private readonly Workspace original;
    private readonly TimeSpan timeout;
    private readonly DirectoryInfo output = Directory.CreateTempSubdirectory("rmut-compile-");
    private readonly Process process;
    private byte[] assembly = [], symbols = [];
    private string[] assemblies = [], symbolFiles = [], packages = [];
    private readonly Dictionary<string, string?> refusedSources = new(StringComparer.Ordinal);

    private InMemoryBuild(BuildRecord record, Workspace original, TimeSpan timeout)
    {
        this.record = record;
        this.original = original;
        this.timeout = timeout;
        var compiler = Path.Combine(record.Sdk, "Roslyn", "bincore");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        };
        // The symbol file names the runtime that ran the compiler, so this has to be the same one.
        // Without a list of dependencies, .NET would load the older compiler that Rmut itself uses from the same directory.
        var dependencies = Path.Combine(output.FullName, "dependencies.json");
        File.WriteAllText(dependencies, """
            { "runtimeTarget": { "name": ".NETCoreApp,Version=v10.0" }, "targets": { ".NETCoreApp,Version=v10.0": {} }, "libraries": {} }
            """);
        foreach (var argument in new[] { "exec", "--runtimeconfig", Path.Combine(compiler, "csc.runtimeconfig.json"),
            "--depsfile", dependencies, typeof(OpenRequest).Assembly.Location })
            start.ArgumentList.Add(argument);
        // The compiler asks for the collector that keeps the most memory.
        start.Environment["DOTNET_gcServer"] = "0";
        foreach (var pair in (Environment.GetEnvironmentVariable("RMUT_COMPILER_ENV") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            start.Environment[pair.Split('=')[0]] = pair.Split('=')[1];
        process = Process.Start(start) ?? throw new IOException("Could not start the compiler process.");
    }

    /// <param name="original">A copy of the finished original build.</param>
    /// <param name="workspace">
    /// The directory in which the original was built. It must hold the same files as <paramref name="original"/>.
    /// </param>
    /// <returns>The reason why every mutant needs a normal build, or the build.</returns>
    public static async Task<(InMemoryBuild? Build, string? Refusal)> TryStartAsync(BuildRecord record, Workspace original,
        Workspace workspace, string assembly, string? reference, TimeSpan timeout, CancellationToken cancellation)
    {
        if (original.SkippedLinks)
            return (null, "The original build contains links.");
        InMemoryBuild? build = null;
        try
        {
            if (InMemoryBuildGuard.CheckSteps(record, workspace.Root) is { } step)
                return (null, step);
            if (InMemoryBuildGuard.CheckSettings(record, workspace.Root) is { } setting)
                return (null, setting);

            string Original(string path) => original.Map(path);
            var symbols = Path.ChangeExtension(assembly, ".pdb");
            if (reference is null || !File.Exists(Original(symbols)))
                return (null, "The project writes no reference assembly or no separate symbol file.");
            if (InMemoryBuildGuard.FindCopies(original.Root, Original(assembly), Original(reference), out var assemblies) is { } changed)
                return (null, changed);
            if (InMemoryBuildGuard.FindCopies(original.Root, Original(symbols), null, out var symbolFiles) is { } changedSymbols)
                return (null, changedSymbols);

            build = new InMemoryBuild(record, original, timeout)
            {
                assembly = await File.ReadAllBytesAsync(Original(assembly), cancellation),
                symbols = await File.ReadAllBytesAsync(Original(symbols), cancellation),
                assemblies = assemblies,
                symbolFiles = symbolFiles,
                packages = InMemoryBuildGuard.FindPackages(original.Root, Original(assembly), Original(symbols))
            };
            var compile = record.Production[0];
            var reply = await build.AskAsync(new OpenRequest(Path.Combine(record.Sdk, "Roslyn", "bincore"),
                Path.GetDirectoryName(compile.Project)!, compile.Arguments), cancellation);
            if (reply.Status != CompileStatus.Emitted)
                return (null, reply.Detail);
            var started = build;
            build = null;
            return (started, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidDataException or ArgumentException)
        {
            return (null, ex.Message);
        }
        finally
        {
            if (build is not null)
                await build.DisposeAsync();
        }
    }

    /// <summary>The files that a mutant replaces besides its source, relative to the workspace.</summary>
    public IEnumerable<string> Outputs =>
        assemblies.Concat(symbolFiles).Concat(packages).Select(path => Path.GetRelativePath(original.Root, path));

    /// <summary>
    /// Compiles the workspace after one source file changed, and replaces every copy of the original output in it.
    /// </summary>
    public async Task<Reply> BuildAsync(string source, Workspace workspace, CancellationToken cancellation)
    {
        if (!refusedSources.TryGetValue(source, out var refusal))
            refusedSources[source] = refusal = CheckSource(source, original.Map(source));
        if (refusal is not null)
            return new Reply(CompileStatus.Unsupported, refusal);

        var newAssembly = Path.Combine(output.FullName, "mutant.dll");
        var newSymbols = Path.Combine(output.FullName, "mutant.pdb");
        var reply = await AskAsync(new CompileRequest(source, newAssembly, newSymbols), cancellation);
        if (reply.Status != CompileStatus.Emitted)
            return reply;

        string Target(string path) => Path.Combine(workspace.Root, Path.GetRelativePath(original.Root, path));
        foreach (var file in assemblies)
            File.Copy(newAssembly, Target(file), overwrite: true);
        foreach (var file in symbolFiles)
            File.Copy(newSymbols, Target(file), overwrite: true);
        if (packages.Length != 0)
        {
            (byte[], byte[])[] files = [(assembly, await File.ReadAllBytesAsync(newAssembly, cancellation)),
                (symbols, await File.ReadAllBytesAsync(newSymbols, cancellation))];
            foreach (var package in packages)
                InMemoryBuildGuard.ReplaceInPackage(Target(package), files);
        }
        return reply;
    }

    private string? CheckSource(string source, string copy)
    {
        if (InMemoryBuildGuard.IsSharedSource(record, source))
            return "Another compile of the build also reads this file.";
        // A build can also place the source itself next to the tests.
        InMemoryBuildGuard.FindCopies(original.Root, copy, copy, out var copies);
        return copies.Length > 1 ? "The build holds a copy of this file." : null;
    }

    private async Task<Reply> AskAsync(object request, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), deadline.Token);
            await process.StandardInput.FlushAsync(deadline.Token);
            return await process.StandardOutput.ReadLineAsync(deadline.Token) is { } line &&
                JsonSerializer.Deserialize<Reply>(line) is { } reply ? reply : throw new IOException("The compiler process ended.");
        }
        catch (JsonException ex)
        {
            throw new IOException("The compiler process gave no valid answer.", ex);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new IOException("The compiler process timed out.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception && process.HasExited)
        {
        }
        await process.WaitForExitAsync();
        process.Dispose();
        output.Delete(recursive: true);
    }
}
