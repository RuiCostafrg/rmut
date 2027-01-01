using System.Diagnostics;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class WorkspaceTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("rmut-copy-").FullName;
    private string Source => Path.Combine(root, "source");
    private string Destination => Path.Combine(root, "destination");

    public WorkspaceTests()
    {
        Directory.CreateDirectory(Source);
        for (var i = 0; i < 64; i++)
            File.WriteAllText(Path.Combine(Source, $"{i}.cs"), $"// {i}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CopiesPrivateFilesAndRespectsExclusions(bool includeBuildOutputs)
    {
        var bin = Directory.CreateDirectory(Path.Combine(Source, "bin"));
        File.WriteAllText(Path.Combine(bin.FullName, "output"), "build");
        File.WriteAllText(Path.Combine(Source, ".git"), "worktree");
        using (var workspace = new Workspace(Source, default, includeBuildOutputs, Destination))
        {
            foreach (var file in Directory.GetFiles(Source, "*.cs"))
            {
                var copy = workspace.Map(file);
                var original = File.ReadAllText(file);
                Assert.Equal(original, File.ReadAllText(copy));
                File.WriteAllText(copy, "changed");
                Assert.Equal(original, File.ReadAllText(file));
            }
            Assert.Equal(includeBuildOutputs, Directory.Exists(workspace.Map(bin.FullName)));
            if (includeBuildOutputs)
                Assert.Equal("build", File.ReadAllText(workspace.Map(Path.Combine(bin.FullName, "output"))));
            Assert.False(File.Exists(Path.Combine(Destination, ".git")));
        }
        Assert.False(Directory.Exists(Destination));
    }

    [Fact]
    public void SkipsFileAndDirectoryLinks()
    {
        var outside = Directory.CreateDirectory(Path.Combine(root, "outside"));
        var fileLink = Path.Combine(Source, "file-link");
        try
        {
            File.CreateSymbolicLink(fileLink, Path.Combine(Source, "0.cs"));
            Directory.CreateSymbolicLink(Path.Combine(Source, "dir-link"), outside.FullName);
        }
        catch (IOException error) when (OperatingSystem.IsWindows() && (error.HResult & 0xffff) == 1314)
        {
            // A junction exercises directory reparse points without the symlink privilege.
            using var junction = Process.Start(new ProcessStartInfo("cmd.exe", @"/d /c mklink /J source\dir-link outside")
            {
                WorkingDirectory = root,
                UseShellExecute = false
            })!;
            junction.WaitForExit();
            Assert.Equal(0, junction.ExitCode);
        }
        using var workspace = new Workspace(Source, default, includeBuildOutputs: true);
        Assert.True(workspace.SkippedLinks);
        if (File.Exists(fileLink))
            Assert.False(Path.Exists(Path.Combine(workspace.Root, "file-link")));
        Assert.False(Path.Exists(Path.Combine(workspace.Root, "dir-link")));
    }

    [Fact]
    public void CopyFailurePreservesIOExceptionAndRemovesPartialWorkspace()
    {
        using var locked = File.Open(Directory.EnumerateFiles(Source).Last(), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.ThrowsAny<IOException>(() => new Workspace(Source, default, destination: Destination));
        Assert.False(Directory.Exists(Destination));
    }

    [Fact]
    public void CancellationPreservesTokenAndRemovesDestination()
    {
        var token = new CancellationToken(canceled: true);
        var error = Assert.Throws<OperationCanceledException>(() => new Workspace(Source, token, destination: Destination));
        Assert.Equal(token, error.CancellationToken);
        Assert.False(Directory.Exists(Destination));
    }

    [Fact]
    public void CancellationDuringParallelCopyWaitsForInFlightFilesBeforeCleanup()
    {
        using var cancellation = new CancellationTokenSource();
        var started = 0;
        var completed = 0;
        void Copy(string source, string target)
        {
            // Eight serial copies precede the first parallel work item.
            if (Interlocked.Increment(ref started) == 9)
                cancellation.Cancel();

            File.Copy(source, target);
            Interlocked.Increment(ref completed);
        }

        var error = Assert.Throws<OperationCanceledException>(() =>
            new Workspace(Source, cancellation.Token, false, Destination, Copy));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.True(started >= 9);
        Assert.Equal(started, completed);
        Assert.False(Directory.Exists(Destination));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
