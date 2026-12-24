namespace Rmut.Cli;

internal sealed class Workspace : IDisposable
{
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", "bin", "obj", "TestResults"
    };

    public bool SkippedLinks { get; private set; }

    public string SourceRoot { get; }
    public string Root { get; }

    public Workspace(string sourceRoot, CancellationToken cancellation, bool includeBuildOutputs = false, string? destination = null)
    {
        SourceRoot = sourceRoot;
        // Restore omits project references when the path goes through a link, as the
        // default temporary directory does on macOS.
        Root = RealPath((destination is null ? Directory.CreateTempSubdirectory("rmut-") : CreatePrivate(destination)).FullName);
        try
        {
            if (Contains(RealPath(SourceRoot), Root))
                throw new IOException("The temporary directory is inside the input workspace.");
            CopyDirectory(SourceRoot, Root, cancellation, includeBuildOutputs);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static DirectoryInfo CreatePrivate(string path)
    {
        if (Path.Exists(path))
            throw new IOException("The private build workspace already exists.");
        return OperatingSystem.IsWindows() ? Directory.CreateDirectory(path)
            : Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void RestoreSnapshot(Workspace snapshot)
    {
        Directory.Delete(Root, recursive: true);
        Directory.Move(snapshot.Root, Root);
    }

    public string Map(string original) => Path.Combine(Root, Path.GetRelativePath(SourceRoot, original));

    public static string FindRoot(string project, string testProject)
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(project)!);
        while (!Contains(directory.FullName, testProject))
            directory = directory.Parent ?? throw new IOException("Projects must share a workspace.");

        var root = directory;
        for (var ancestor = directory; ancestor is not null; ancestor = ancestor.Parent)
        {
            if (File.Exists(Path.Combine(ancestor.FullName, ".git")) ||
                Directory.Exists(Path.Combine(ancestor.FullName, ".git")))
                return ancestor.FullName;

            if (new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props",
                "global.json", "NuGet.Config", "nuget.config", "NuGet.config" }
                .Any(file => File.Exists(Path.Combine(ancestor.FullName, file))))
                root = ancestor;
        }

        if (root.Parent is null)
            throw new IOException("Projects must share a workspace below the filesystem root.");

        return root.FullName;
    }

    public static string RealPath(string path)
    {
        if (OperatingSystem.IsWindows())
            return path;

        var resolved = "/";
        foreach (var name in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = new DirectoryInfo(Path.Combine(resolved, name));
            resolved = next.ResolveLinkTarget(returnFinalTarget: true) is { } target ? RealPath(target.FullName) : next.FullName;
        }
        return resolved;
    }

    public static bool Contains(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private void CopyDirectory(string source, string destination, CancellationToken cancellation, bool includeBuildOutputs)
    {
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            cancellation.ThrowIfCancellationRequested();
            if (entry is DirectoryInfo && !includeBuildOutputs && ExcludedDirectories.Contains(entry.Name))
                continue;
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                SkippedLinks = true;
                continue;
            }

            var target = Path.Combine(destination, entry.Name);
            if (entry is DirectoryInfo)
            {
                Directory.CreateDirectory(target);
                CopyDirectory(entry.FullName, target, cancellation, includeBuildOutputs);
            }
            else if (entry.Name != ".git")
            {
                File.Copy(entry.FullName, target);
            }
        }
    }

    /// <summary>Lists the files, relative to the root, that a copy without build outputs contains.</summary>
    public static IEnumerable<string> SourceFiles(string root)
    {
        var pending = new Stack<DirectoryInfo>([new DirectoryInfo(root)]);
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                if (entry is not DirectoryInfo child)
                {
                    if (entry.Name != ".git")
                        yield return Path.GetRelativePath(root, entry.FullName);
                }
                else if (!ExcludedDirectories.Contains(child.Name))
                {
                    pending.Push(child);
                }
            }
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(Root))
            Directory.Delete(Root, recursive: true);
    }
}
