namespace Rmut.TestHost;

/// <summary>Copies a directory so that each process works on files no other mutant has touched.</summary>
public static class WorkspaceCopy
{
    public static WarmWorkspace Create(string source, string testAssembly)
    {
        var copy = Directory.CreateTempSubdirectory("rmut-warm-");
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(copy.FullName, Path.GetRelativePath(source, directory)));
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                File.Copy(file, Path.Combine(copy.FullName, Path.GetRelativePath(source, file)));
            return new WarmWorkspace(copy.FullName,
                Path.Combine(copy.FullName, Path.GetRelativePath(source, testAssembly)), new Owner(copy));
        }
        catch
        {
            copy.Delete(recursive: true);
            throw;
        }
    }

    private sealed class Owner(DirectoryInfo directory) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                directory.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A killed process can hold files for a moment on Windows. A leftover copy is harmless.
            }
        }
    }
}
