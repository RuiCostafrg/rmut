using System.Diagnostics;
using Rmut.Compiler;

namespace Rmut.Cli;

/// <summary>
/// Compiles mutants before any test runs, and lets one at a time take the place of the original files in the directory
/// of the original build. Compiled code can contain the path, so every mutant uses the same one.
/// </summary>
/// <param name="original">A copy of the finished original build.</param>
/// <param name="workspace">Holds the same files as <paramref name="original"/>.</param>
/// <param name="room">Compiled mutants may take about this many bytes on disk. More of them are compiled later.</param>
internal sealed class InMemoryWorkspace(InMemoryBuild build, Workspace original, Workspace workspace, Action<string>? log,
    long room = 256L << 20) : IDisposable
{
    private sealed record Mutant(string Id, string Source)
    {
        public Reply? Reply { get; set; }
    }

    // The files that any mutant has replaced so far, relative to the workspace.
    private readonly HashSet<string> replaced = [.. build.Outputs];
    private readonly DirectoryInfo files = Directory.CreateTempSubdirectory("rmut-mutants-");
    private readonly List<Mutant> mutants = [];
    private readonly Dictionary<string, int> positions = new(StringComparer.Ordinal);
    private bool testsRan;
    private string? current;
    private bool disposed;

    /// <summary>Adds a mutant. Those that are added before the first test are compiled together.</summary>
    public async Task AddAsync(string id, string source, string mutatedSource, CancellationToken cancellation)
    {
        if (!positions.TryAdd(id, mutants.Count))
            return;
        mutants.Add(new Mutant(id, source));
        await File.WriteAllTextAsync(Content(id), mutatedSource, cancellation);
    }

    /// <summary>Puts a mutant into the workspace. The compiler does not run any more when this returns.</summary>
    public async Task<Reply> BuildAsync(string id, CancellationToken cancellation)
    {
        current = null;
        var mutant = mutants[positions[id]];
        if (mutant.Reply is null || (mutant.Reply.Status == CompileStatus.Emitted && !File.Exists(Assembly(id))))
            await CompileAsync(positions[id], cancellation);
        if (mutant.Reply is not { Status: CompileStatus.Emitted })
            return mutant.Reply!;

        RestoreOriginal(cancellation);
        replaced.Add(Path.GetRelativePath(workspace.Root, mutant.Source));
        File.Copy(Content(id), mutant.Source, overwrite: true);
        await build.PlaceAsync(Assembly(id), Symbols(id), workspace, cancellation);
        current = id;
        return mutant.Reply;
    }

    /// <summary>Compiles this mutant and the ones after it, as long as there is room for them.</summary>
    private async Task CompileAsync(int first, CancellationToken cancellation)
    {
        foreach (var file in files.EnumerateFiles().Where(file => file.Extension != ".cs"))
            file.Delete();
        var started = Stopwatch.GetTimestamp();
        var (compiled, used) = (0, 0L);
        try
        {
            if (!build.CompilerRuns)
            {
                RestoreOriginal(cancellation);
                if (await build.StartCompilerAsync(cancellation) is { } reason)
                    throw new IOException(reason);
            }
            foreach (var mutant in mutants.Skip(first).Where(mutant => mutant.Reply is null or { Status: CompileStatus.Emitted }))
            {
                if (used >= room)
                    break;
                // Stays when the compiler process ends, so that no later mutant waits for this one again.
                mutant.Reply = new Reply(CompileStatus.Unsupported, "The compiler process ended.");
                mutant.Reply = await build.CompileAsync(mutant.Source, Content(mutant.Id), Assembly(mutant.Id), Symbols(mutant.Id), cancellation);
                compiled++;
                if (mutant.Reply.Status == CompileStatus.Emitted)
                    used += new FileInfo(Assembly(mutant.Id)).Length + new FileInfo(Symbols(mutant.Id)).Length;
            }
        }
        catch (IOException ex)
        {
            log?.Invoke($"In-memory build interrupted. {ex.Message}");
            mutants[first].Reply ??= new Reply(CompileStatus.Unsupported, ex.Message);
        }
        finally
        {
            await build.StopCompilerAsync();
        }
        log?.Invoke(FormattableString.Invariant(
            $"In-memory build compiled {compiled} mutants: {Stopwatch.GetElapsedTime(started).TotalSeconds:F6} s"));
    }

    private void RestoreOriginal(CancellationToken cancellation)
    {
        if (testsRan)
            workspace.RestoreSnapshot(new Workspace(original.Root, cancellation, includeBuildOutputs: true));
        else
        {
            foreach (var file in replaced)
                File.Copy(Path.Combine(original.Root, file), Path.Combine(workspace.Root, file), overwrite: true);
        }
        testsRan = false;
    }

    /// <summary>Tests that run in the workspace can change any file in it.</summary>
    public void TestsRan() => testsRan = true;

    /// <summary>
    /// The files for a run in another copy of the build. They always include every file that an earlier mutant replaced,
    /// so nothing of that mutant stays there.
    /// </summary>
    public async Task<WarmMutant?> SelectAsync(string? id, CancellationToken cancellation)
    {
        if (id is not null && (id != current || testsRan))
        {
            try
            {
                if (disposed || (await BuildAsync(id, cancellation)).Status != CompileStatus.Emitted)
                    return null;
            }
            catch (IOException)
            {
                return null;
            }
        }
        var root = id is null ? original.Root : workspace.Root;
        return new WarmMutant([], replaced.ToDictionary(file => file, file => Path.Combine(root, file)));
    }

    private string Content(string id) => Path.Combine(files.FullName, id + ".cs");
    private string Assembly(string id) => Path.Combine(files.FullName, id + ".dll");
    private string Symbols(string id) => Path.Combine(files.FullName, id + ".pdb");

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        files.Delete(recursive: true);
    }
}
