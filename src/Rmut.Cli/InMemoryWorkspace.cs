using Rmut.Compiler;

namespace Rmut.Cli;

/// <summary>
/// The directory of the original build, in which one mutant at a time takes the place of the original files. Compiled
/// code can contain the path, so every mutant uses the same one.
/// </summary>
/// <param name="original">A copy of the finished original build.</param>
/// <param name="workspace">Holds the same files as <paramref name="original"/>.</param>
internal sealed class InMemoryWorkspace(InMemoryBuild build, Workspace original, Workspace workspace) : IDisposable
{
    // The files that any mutant has replaced so far, relative to the workspace.
    private readonly HashSet<string> replaced = [.. build.Outputs];
    // A mutant that has to run again is compiled again. Keeping its source takes less room than keeping its build.
    private readonly DirectoryInfo sources = Directory.CreateTempSubdirectory("rmut-mutants-");
    private readonly Dictionary<string, string> sourceOf = new(StringComparer.Ordinal);
    private bool testsRan;
    private string? current;
    private bool disposed;

    public async Task<Reply> BuildAsync(string id, string source, string mutatedSource, CancellationToken cancellation)
    {
        sourceOf[id] = source;
        await File.WriteAllTextAsync(SavedSource(id), mutatedSource, cancellation);
        return await BuildAsync(id, cancellation);
    }

    private async Task<Reply> BuildAsync(string id, CancellationToken cancellation)
    {
        var t = T.Now;
        current = null;
        if (testsRan)
            workspace.RestoreSnapshot(new Workspace(original.Root, cancellation, includeBuildOutputs: true));
        else
        {
            foreach (var file in replaced)
                File.Copy(Path.Combine(original.Root, file), Path.Combine(workspace.Root, file), overwrite: true);
        }
        testsRan = false;

        var source = sourceOf[id];
        replaced.Add(Path.GetRelativePath(workspace.Root, source));
        File.Copy(SavedSource(id), source, overwrite: true);
        T.Log("r.prepare", t); t = T.Now;
        var reply = await build.BuildAsync(source, workspace, cancellation);
        T.Log("r.build", t);
        if (reply.Status == CompileStatus.Emitted)
            current = id;
        return reply;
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
                // The compiler process ended.
                return null;
            }
        }
        var root = id is null ? original.Root : workspace.Root;
        return new WarmMutant([], replaced.ToDictionary(file => file, file => Path.Combine(root, file)));
    }

    private string SavedSource(string id) => Path.Combine(sources.FullName, id + ".cs");

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        sources.Delete(recursive: true);
    }
}
