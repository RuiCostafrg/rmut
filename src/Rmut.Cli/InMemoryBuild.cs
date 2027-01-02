using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Rmut.Compiler;

namespace Rmut.Cli;

/// <summary>
/// Compiles mutants of one project in a separate process that keeps the project in memory, and puts the results into a
/// copy of the original build. A mutant for which this could differ from a normal build is left to the normal build.
/// The process can stop when it has compiled every mutant, so that it takes no memory while the tests run.
/// </summary>
internal sealed class InMemoryBuild : IAsyncDisposable
{
    private readonly BuildRecord record;
    private readonly OpenRequest project;
    private readonly Workspace original;
    private readonly TimeSpan timeout;
    private readonly DirectoryInfo output = Directory.CreateTempSubdirectory("rmut-compile-");
    private Process? process;
    private Target[] targets = [];
    private string[] packages = [];
    private readonly Dictionary<string, string?> refusedSources = new(StringComparer.Ordinal);

    /// <summary>What the compiler writes for one target framework, and every copy of it in the original build.</summary>
    /// <param name="Symbols">Null when the assembly holds its own symbols.</param>
    private sealed record Target(string Assembly, string? Symbols, string? Reference)
    {
        public string[] Assemblies { get; set; } = [];
        public string[] SymbolFiles { get; set; } = [];
        public IEnumerable<string> Written => new[] { Assembly, Symbols, Reference }.OfType<string>();
    }

    private InMemoryBuild(BuildRecord record, Workspace original, TimeSpan timeout, bool hashDeclarations)
    {
        this.record = record;
        this.original = original;
        this.timeout = timeout;
        var compile = record.Production[0];
        project = new OpenRequest(Path.Combine(record.Sdk, "Roslyn", "bincore"), Path.GetDirectoryName(compile.Project)!, compile.Arguments, hashDeclarations,
            record.Production.Length == 1 ? null : [.. record.Production.Skip(1).Select(other => other.Arguments)]);
    }

    /// <summary>The hash of what the original project declares, or null when it is unknown.</summary>
    public string? Declarations { get; private set; }

    public bool CompilerRuns => process is not null;

    /// <summary>
    /// Starts the compiler, which first compiles the original project. The directory of the original build must hold the
    /// original files. Returns the reason when the project cannot be compiled this way.
    /// </summary>
    public async Task<string?> StartCompilerAsync(CancellationToken cancellation)
    {
        process = StartProcess();
        var reply = await AskAsync<Reply>(process, JsonSerializer.Serialize(project), cancellation);
        Declarations = reply.Declarations;
        return reply.Status == CompileStatus.Emitted ? null : reply.Detail;
    }

    public async Task StopCompilerAsync()
    {
        if (process is not { } running)
            return;
        process = null;
        try
        {
            running.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception && running.HasExited)
        {
        }
        await running.WaitForExitAsync();
        running.Dispose();
    }

    private Process StartProcess()
    {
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
        foreach (var argument in new[] { "exec", "--runtimeconfig", Path.Combine(project.Compiler, "csc.runtimeconfig.json"),
            "--depsfile", dependencies, typeof(OpenRequest).Assembly.Location })
            start.ArgumentList.Add(argument);
        // The compiler asks for the collector that keeps the most memory.
        start.Environment["DOTNET_gcServer"] = "0";
        return Process.Start(start) ?? throw new IOException("Could not start the compiler process.");
    }

    /// <param name="original">A copy of the finished original build.</param>
    /// <param name="workspace">
    /// The directory in which the original was built. It must hold the same files as <paramref name="original"/>.
    /// </param>
    /// <returns>The reason why every mutant needs a normal build, or the build.</returns>
    public static async Task<(InMemoryBuild? Build, string? Refusal)> TryStartAsync(BuildRecord record, Workspace original,
        Workspace workspace, TimeSpan timeout, CancellationToken cancellation,
        bool hashDeclarations = false)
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

            var targets = record.Production.Select(compile => ReadTarget(compile, original)).ToArray();
            var written = targets.SelectMany(target => target.Written).ToArray();
            if (written.FirstOrDefault(file => !File.Exists(file)) is { } missing)
                return (null, $"The compiler did not write {Path.GetFileName(missing)}.");
            foreach (var target in targets)
            {
                if (InMemoryBuildGuard.FindCopies(original.Root, target.Assembly, written, out var assemblies) is { } changed)
                    return (null, changed);
                target.Assemblies = assemblies;
                if (target.Symbols is null)
                    continue;
                if (InMemoryBuildGuard.FindCopies(original.Root, target.Symbols, written, out var symbolFiles) is { } changedSymbols)
                    return (null, changedSymbols);
                target.SymbolFiles = symbolFiles;
            }
            if (targets.SelectMany(target => target.Assemblies.Concat(target.SymbolFiles)).FirstOrDefault(file => InMemoryBuildGuard.IsRead(
                    record.Others, Path.Combine(workspace.Root, Path.GetRelativePath(original.Root, file)))) is { } stored)
                return (null, $"Another project stores the content of {Path.GetFileName(stored)}.");

            build = new InMemoryBuild(record, original, timeout, hashDeclarations)
            {
                targets = targets,
                packages = InMemoryBuildGuard.FindPackages(original.Root, [.. targets.SelectMany(target =>
                    target.Written.Where(file => file != target.Reference))])
            };
            if (await build.StartCompilerAsync(cancellation) is { } unsupported)
                return (null, unsupported);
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

    private static Target ReadTarget(CompilerInputs compile, Workspace original)
    {
        var arguments = CSharpCommandLineParser.Default.Parse(compile.Arguments, Path.GetDirectoryName(compile.Project)!, null);
        var assembly = Path.Combine(arguments.OutputDirectory, arguments.OutputFileName ?? "");
        var embedded = !arguments.EmitPdb || arguments.EmitOptions.DebugInformationFormat == DebugInformationFormat.Embedded;
        return new Target(original.Map(assembly), embedded ? null : original.Map(arguments.PdbPath ?? Path.ChangeExtension(assembly, ".pdb")),
            arguments.OutputRefFilePath is { } reference ? original.Map(reference) : null);
    }

    /// <summary>The files that a mutant replaces besides its source, relative to the workspace.</summary>
    public IEnumerable<string> Outputs =>
        targets.SelectMany(target => target.Assemblies.Concat(target.SymbolFiles)).Concat(packages).Select(path => Path.GetRelativePath(original.Root, path));

    /// <summary>Compiles the project with other content in one source file, and writes the assembly and its symbols.</summary>
    public async Task<Reply> CompileAsync(string source, string content, string newAssembly, string newSymbols, CancellationToken cancellation)
    {
        if (CheckSource(source) is { } refusal)
            return new Reply(CompileStatus.Unsupported, refusal);

        return await AskAsync<Reply>(process ?? throw new IOException("The compiler process does not run."),
            JsonSerializer.Serialize(new CompileRequest(source, content, newAssembly, newSymbols)), cancellation);
    }

    /// <summary>Compiles one assembly with a copy of each method that a mutant changes.</summary>
    public async Task<CopiesReply> CompileCopiesAsync(IReadOnlyList<MutantSource> mutants, string selector, string newAssembly,
        string newSymbols, bool coverage, CancellationToken cancellation)
    {
        var refused = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var mutant in mutants)
        {
            if (CheckSource(mutant.Source) is { } refusal)
                refused.Add(mutant.Id, refusal);
        }
        var request = new CopiesRequest([.. mutants.Where(mutant => !refused.ContainsKey(mutant.Id))], selector, newAssembly, newSymbols, coverage);
        var reply = await AskAsync<CopiesReply>(process ?? throw new IOException("The compiler process does not run."),
            CopiesRequest.Prefix + JsonSerializer.Serialize(request), cancellation);
        if (reply.Refusal is null)
        {
            for (var i = 0; i < packages.Length; i++)
                File.Copy(packages[i], PackageOf(newAssembly, i), overwrite: true);
            await FillPackagesAsync(packages.Select((_, i) => PackageOf(newAssembly, i)), newAssembly, newSymbols, cancellation);
        }
        return reply with { Refused = new(reply.Refused.Concat(refused), StringComparer.Ordinal) };
    }

    private static string PackageOf(string newAssembly, int index) => $"{newAssembly}.{index}.nupkg";

    private async Task FillPackagesAsync(IEnumerable<string> copies, string newAssembly, string newSymbols, CancellationToken cancellation)
    {
        if (packages.Length == 0)
            return;
        var files = new List<(byte[], byte[])>();
        for (var i = 0; i < targets.Length; i++)
        {
            files.Add((await File.ReadAllBytesAsync(targets[i].Assembly, cancellation),
                await File.ReadAllBytesAsync(CompileRequest.ForTarget(newAssembly, i), cancellation)));
            if (targets[i].Symbols is { } symbols)
                files.Add((await File.ReadAllBytesAsync(symbols, cancellation),
                    await File.ReadAllBytesAsync(CompileRequest.ForTarget(newSymbols, i), cancellation)));
        }
        foreach (var package in copies)
            InMemoryBuildGuard.ReplaceInPackage(package, files);
    }

    /// <summary>
    /// The file of the assembly with the method copies that belongs at a place in the build, or null when the place does
    /// not hold compiled output.
    /// </summary>
    public string? OutputFor(string relative, string newAssembly, string newSymbols)
    {
        var path = Path.Combine(original.Root, relative);
        for (var i = 0; i < targets.Length; i++)
        {
            if (targets[i].Assemblies.Contains(path))
                return CompileRequest.ForTarget(newAssembly, i);
            if (targets[i].SymbolFiles.Contains(path))
                return CompileRequest.ForTarget(newSymbols, i);
        }
        return Array.IndexOf(packages, path) is >= 0 and var package ? PackageOf(newAssembly, package) : null;
    }

    /// <summary>Replaces every copy of the original output in the workspace.</summary>
    public async Task PlaceAsync(string newAssembly, string newSymbols, Workspace workspace, CancellationToken cancellation)
    {
        string Target(string path) => Path.Combine(workspace.Root, Path.GetRelativePath(original.Root, path));
        foreach (var file in targets.SelectMany(target => target.Assemblies.Concat(target.SymbolFiles)))
            File.Copy(OutputFor(Path.GetRelativePath(original.Root, file), newAssembly, newSymbols)!, Target(file), overwrite: true);
        await FillPackagesAsync(packages.Select(Target), newAssembly, newSymbols, cancellation);
    }

    private string? CheckSource(string source)
    {
        if (!refusedSources.TryGetValue(source, out var refusal))
            refusedSources[source] = refusal = CheckSource(source, original.Map(source));
        return refusal;
    }

    private string? CheckSource(string source, string copy)
    {
        if (InMemoryBuildGuard.IsSharedSource(record, source))
            return "Another compile of the build also reads this file.";
        // A build can also place the source itself next to the tests.
        InMemoryBuildGuard.FindCopies(original.Root, copy, [copy], out var copies);
        return copies.Length > 1 ? "The build holds a copy of this file." : null;
    }

    private async Task<T> AskAsync<T>(Process process, string request, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        try
        {
            await process.StandardInput.WriteLineAsync(request.AsMemory(), deadline.Token);
            await process.StandardInput.FlushAsync(deadline.Token);
            return await process.StandardOutput.ReadLineAsync(deadline.Token) is { } line &&
                JsonSerializer.Deserialize<T>(line) is { } reply ? reply : throw new IOException("The compiler process ended.");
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
        await StopCompilerAsync();
        output.Delete(recursive: true);
    }
}
