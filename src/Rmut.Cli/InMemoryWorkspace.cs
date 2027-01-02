using System.Diagnostics;
using Rmut.Compiler;

namespace Rmut.Cli;

/// <summary>
/// Compiles mutants before any test runs, and lets one at a time take the place of the original files in the directory
/// of the original build. Compiled code can contain the path, so every mutant uses the same one.
/// </summary>
/// <param name="original">A copy of the finished original build.</param>
/// <param name="workspace">Holds the same files as <paramref name="original"/>.</param>
/// <param name="selector">The environment variable that selects a method copy, or null to compile every mutant on its own.</param>
/// <param name="coverage">Whether to find the mutants whose code no test reaches.</param>
/// <param name="room">Compiled mutants may take about this many bytes on disk. More of them are compiled later.</param>
internal sealed class InMemoryWorkspace(InMemoryBuild build, Workspace original, Workspace workspace, Action<string>? log,
    string? selector = null, bool coverage = false, long room = 256L << 20) : IDisposable
{
    private sealed record Mutant(string Id, string Source)
    {
        public Reply? Reply { get; set; }
        /// <summary>Whether the assembly with the method copies holds this mutant.</summary>
        public bool HasCopy { get; set; }
        /// <summary>Whether it will probably use up the stack, so that it must not run in the warm process.</summary>
        public bool CallsItself { get; set; }
        /// <summary>The place in the original code that has to run before this mutant can matter.</summary>
        public int? Place { get; set; }
    }

    // The files that any mutant has replaced so far, relative to the workspace.
    private readonly HashSet<string> replaced = [.. build.Outputs];
    private readonly DirectoryInfo files = Directory.CreateTempSubdirectory("rmut-mutants-");
    private readonly List<Mutant> mutants = [];
    private readonly Dictionary<string, int> positions = new(StringComparer.Ordinal);
    private bool compiledOnce;
    private bool useCopies;
    private bool testsRan;
    private string? current;
    // The places that the original code reached while it ran the whole suite. Null until that is known for certain.
    private HashSet<int>? reached;
    private bool coverageRead;
    private bool disposed;

    /// <summary>Adds a mutant. Those that are added before the first test are compiled together.</summary>
    public async Task AddAsync(string id, string source, string mutatedSource, CancellationToken cancellation)
    {
        if (!positions.TryAdd(id, mutants.Count))
            return;
        mutants.Add(new Mutant(id, source));
        await File.WriteAllTextAsync(Content(id), mutatedSource, cancellation);
    }

    /// <summary>Whether the tests can run this mutant in the assembly with the method copies.</summary>
    public async Task<bool> HasCopyAsync(string id, CancellationToken cancellation)
    {
        if (selector is not null && !compiledOnce)
            await CompileAsync(positions[id], cancellation);
        return useCopies && mutants[positions[id]].HasCopy;
    }

    /// <summary>
    /// Reads what the original code recorded during the full suite. The caller must know that this run passed. Without a
    /// record, every mutant is tested.
    /// </summary>
    public void ReadCoverage()
    {
        if (!coverage || !useCopies || coverageRead)
            return;
        coverageRead = true;
        var records = Directory.Exists(Hits) ? Directory.GetFiles(Hits) : [];
        if (records.Length == 0)
        {
            log?.Invoke("Coverage unavailable. The tests recorded nothing.");
            return;
        }
        reached = ReadPlaces(records.Select(File.ReadAllText), [.. mutants.Select(mutant => mutant.Place).OfType<int>()]);
        if (reached is null)
        {
            log?.Invoke("Coverage unavailable. The record is damaged.");
            return;
        }
        log?.Invoke($"Coverage ready. No test reaches {mutants.Count(mutant => IsUncovered(mutant.Id))} of {mutants.Count} mutants.");
    }

    /// <summary>The numbers in these records, or null when one of them is damaged or incomplete.</summary>
    /// <param name="known">Every number that the assembly can write.</param>
    internal static HashSet<int>? ReadPlaces(IEnumerable<string> records, HashSet<int> known)
    {
        var places = new HashSet<int>();
        foreach (var record in records)
        {
            // The end of the last line shows that its number is complete.
            var lines = record.Split('\n');
            if (lines[^1].Length != 0)
                return null;
            foreach (var line in lines.SkipLast(1))
            {
                if (!int.TryParse(line, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var place) || !known.Contains(place))
                    return null;
                places.Add(place);
            }
        }
        return places;
    }

    public int Count => mutants.Count;

    /// <summary>True only when the whole suite never reached the code that this mutant changes.</summary>
    public bool IsUncovered(string id) => useCopies && reached is not null &&
        mutants[positions[id]] is { HasCopy: true, Place: { } place } && !reached.Contains(place);

    /// <summary>
    /// Whether the mutant makes a method call itself where the original does not. Most of these end the test process, and the
    /// kills of a warm process that ends have to be repeated.
    /// </summary>
    public bool CallsItself(string id) => mutants[positions[id]].CallsItself;

    /// <summary>Compiles this mutant on its own from now on.</summary>
    public void DropCopy(string id) => mutants[positions[id]].HasCopy = false;

    public void DropCopies() => useCopies = false;

    /// <summary>Puts a mutant into the workspace. The compiler does not run any more when this returns.</summary>
    public async Task<Reply> BuildAsync(string id, CancellationToken cancellation)
    {
        current = null;
        var mutant = mutants[positions[id]];
        if (mutant.Reply is null || (mutant.Reply.Status == CompileStatus.Emitted && !IsReady(mutant)))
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

    private bool IsReady(Mutant mutant) => mutant.Reply is { Status: CompileStatus.Emitted } && File.Exists(Assembly(mutant.Id));

    /// <summary>
    /// Compiles this mutant and the ones after it that are not ready, as long as there is room for them. The others stay
    /// when there is room, because a later repetition can need them while the warm test process also takes memory.
    /// </summary>
    private async Task CompileAsync(int first, CancellationToken cancellation)
    {
        // The directory below this one holds the method copies.
        var results = files.EnumerateFiles().Where(file => file.Extension != ".cs").ToArray();
        var started = Stopwatch.GetTimestamp();
        var (compiled, used) = (0, results.Sum(file => file.Length));
        if (used >= room)
        {
            foreach (var file in results)
                file.Delete();
            used = 0;
        }
        try
        {
            if (!build.CompilerRuns)
            {
                RestoreOriginal(cancellation);
                if (await build.StartCompilerAsync(cancellation) is { } reason)
                    throw new IOException(reason);
            }
            if (selector is not null && !compiledOnce)
                await CompileCopiesAsync(selector, cancellation);
            foreach (var mutant in mutants.Skip(first).Where(mutant => !(useCopies && mutant.HasCopy && !mutant.CallsItself) && !IsReady(mutant) &&
                mutant.Reply is null or { Status: CompileStatus.Emitted }))
            {
                if (used >= room)
                    break;
                // Stays when the compiler process ends, so that no later mutant waits for this one again.
                mutant.Reply = new Reply(CompileStatus.Unsupported, "The compiler process ended.");
                mutant.Reply = await build.CompileAsync(mutant.Source, Content(mutant.Id), Assembly(mutant.Id), Symbols(mutant.Id), cancellation);
                compiled++;
                if (mutant.Reply.Status == CompileStatus.Emitted)
                    used += files.EnumerateFiles(mutant.Id + ".*").Where(file => file.Extension != ".cs").Sum(file => file.Length);
            }
        }
        catch (IOException ex)
        {
            log?.Invoke($"In-memory build interrupted. {ex.Message}");
            if (!(useCopies && mutants[first].HasCopy))
                mutants[first].Reply ??= new Reply(CompileStatus.Unsupported, ex.Message);
        }
        finally
        {
            compiledOnce = true;
            await build.StopCompilerAsync();
        }
        log?.Invoke(FormattableString.Invariant(
            $"In-memory build compiled {compiled} mutants: {Stopwatch.GetElapsedTime(started).TotalSeconds:F6} s"));
    }

    private async Task CompileCopiesAsync(string variable, CancellationToken cancellation)
    {
        var started = Stopwatch.GetTimestamp();
        Directory.CreateDirectory(Path.GetDirectoryName(CopiesAssembly)!);
        var reply = await build.CompileCopiesAsync([.. mutants.Select(mutant => new MutantSource(mutant.Id, mutant.Source, Content(mutant.Id)))],
            variable, CopiesAssembly, CopiesSymbols, coverage, cancellation);
        useCopies = reply.Refusal is null;
        if (!useCopies)
        {
            log?.Invoke($"Method copies unavailable. {reply.Refusal}");
            return;
        }
        var selfCalling = reply.SelfCalling?.ToHashSet(StringComparer.Ordinal) ?? [];
        foreach (var mutant in mutants)
        {
            mutant.CallsItself = selfCalling.Contains(mutant.Id);
            mutant.HasCopy = !reply.Refused.TryGetValue(mutant.Id, out var reason);
            mutant.Place = reply.Places?.TryGetValue(mutant.Id, out var place) == true ? place : null;
            if (reason is not null)
                log?.Invoke($"No method copy for {mutant.Id}. {reason}");
        }
        log?.Invoke(FormattableString.Invariant(
            $"Method copies ready for {mutants.Count - reply.Refused.Count} of {mutants.Count} mutants: {Stopwatch.GetElapsedTime(started).TotalSeconds:F6} s"));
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
    /// so nothing of that mutant stays there. With method copies, the original code is their assembly with no mutant selected.
    /// </summary>
    public async Task<WarmMutant?> SelectAsync(string? id, CancellationToken cancellation)
    {
        if (useCopies && !disposed && (id is null || mutants[positions[id]].HasCopy))
            return new WarmMutant(id is not null ? new() { [selector!] = id } : coverage && !coverageRead ? Recording() : [], replaced.ToDictionary(file => file,
                file => build.OutputFor(file, CopiesAssembly, CopiesSymbols) ?? Path.Combine(original.Root, file)));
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

    private Dictionary<string, string> Recording()
    {
        Directory.CreateDirectory(Hits);
        return new() { [selector + CopiesRequest.HitsSuffix] = Hits };
    }

    private string Hits => Path.Combine(files.FullName, "hits");
    private string Content(string id) => Path.Combine(files.FullName, id + ".cs");
    private string Assembly(string id) => Path.Combine(files.FullName, id + ".dll");
    private string Symbols(string id) => Path.Combine(files.FullName, id + ".pdb");

    private string CopiesAssembly => Path.Combine(files.FullName, "copies", "copies.dll");
    private string CopiesSymbols => Path.Combine(files.FullName, "copies", "copies.pdb");

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        files.Delete(recursive: true);
    }
}
