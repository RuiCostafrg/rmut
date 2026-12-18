using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class CompileResetTests
{
    [Fact]
    public void RestoreValidationReadsPastTheFirstBufferEvenWithUnchangedLengthAndTimestamp()
    {
        using var tree = new Fixture();
        var original = tree.Original.FullName;
        var path = Path.Combine(tree.Copy.Root, "obj", "project.assets.json");
        var data = new byte[256 * 1024 + 1];
        File.WriteAllBytes(path, data);
        var timestamp = File.GetLastWriteTimeUtc(path);
        using var snapshot = new FreshBuildSnapshot(tree.Copy, new Workspace(original, default, true),
            FreshBuildSnapshot.Fingerprint(original, default), tree.Output, tree.Output,
            [new(path, System.Security.Cryptography.SHA256.HashData(data))], []);
        Assert.True(snapshot.DependenciesMatch());
        data[^1] = 1;
        File.WriteAllBytes(path, data);
        File.SetLastWriteTimeUtc(path, timestamp);
        Assert.False(snapshot.DependenciesMatch());
        File.Delete(path);
        Assert.False(snapshot.DependenciesMatch());
    }

    [Fact]
    public void ReadOnlyRequestsRetainOnlyTheSamePlanAndRestoreBeforeWrites()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var tree = new Fixture();
        var original = tree.Original.FullName;
        using var snapshot = new FreshBuildSnapshot(tree.Copy, new Workspace(original, default, true),
            FreshBuildSnapshot.Fingerprint(original, default), tree.Output, tree.Output, [], []);
        const FreshBuildSnapshot.MemoryPlan plan = FreshBuildSnapshot.MemoryPlan.Classification;
        Assert.True(snapshot.Reset(original, default, true, plan));
        Assert.False(snapshot.UsedMemoryPlan);
        snapshot.MarkCompilerComplete(plan);
        Assert.True(snapshot.Reset(original, default, true, plan));
        Assert.True(snapshot.UsedMemoryPlan);
        snapshot.MarkCompilerComplete(plan);
        Assert.True(snapshot.Reset(original, default, true, FreshBuildSnapshot.MemoryPlan.Probe));
        Assert.False(snapshot.UsedMemoryPlan);
        Assert.True(snapshot.UsedVerifiedReset);
        snapshot.MarkCompilerComplete(FreshBuildSnapshot.MemoryPlan.Probe);
        File.WriteAllText(tree.Source, "mutant");
        Assert.True(snapshot.Reset(original, default, true));
        Assert.False(snapshot.UsedMemoryPlan);
        Assert.Equal("source", File.ReadAllText(tree.Source));
        snapshot.MarkCompilerComplete(plan);
        File.WriteAllText(Path.Combine(original, "Code.cs"), "edited");
        Assert.False(snapshot.Reset(original, default, true, plan));
        Assert.False(snapshot.UsedMemoryPlan);
    }

    [Fact]
    public void DirectTestInputsPreventReferenceOnlyReuse()
    {
        var root = Path.GetTempPath();
        HashSet<string> sources = [Path.Combine(root, "Production.cs")];
        var plan = new CompilerReplay.DownstreamCompilation(root, "", "", "", [], ["Tests.cs"]);
        Assert.True(plan.CanReuseFor(sources));
        Assert.False((plan with { Arguments = ["./Production.cs"] }).CanReuseFor(sources));
        Assert.False((plan with { Arguments = ["/additionalfile:Input.txt"] }).CanReuseFor(sources));
    }

    [Fact]
    public void ChangedReferencesRequireExactBytesInTheSameCompilationPlan()
    {
        static CompilerReplay.FreshCompilation Plan() => new("", "", "", [], [], [], null);
        var plan = Plan();
        Assert.False(plan.MatchesVerifiedReference([1, 2]));
        plan.RememberVerifiedReference([1, 2]);
        Assert.True(plan.MatchesVerifiedReference([1, 2]));
        Assert.False(plan.MatchesVerifiedReference([1, 3]));
        Assert.False(plan.MatchesVerifiedReference([1]));
        Assert.False(Plan().MatchesVerifiedReference([1, 2]));
        plan.RememberVerifiedReference([1, 3]);
        Assert.False(plan.MatchesVerifiedReference([1, 2]));
    }

    [Fact]
    public void SwitchedTemplateSurvivesRestoringTheOriginalCompilerWorkspace()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var tree = new Fixture();
        var original = tree.Original.FullName;
        using var snapshot = new FreshBuildSnapshot(tree.Copy, new Workspace(tree.Copy.Root, default, true),
            FreshBuildSnapshot.Fingerprint(original, default), tree.Output, tree.Output, [], []);
        File.WriteAllText(tree.Source, "switched");
        File.WriteAllText(tree.Output, "switched assembly");
        using var template = tree.Copy.ForkBuild(default);
        Assert.True(snapshot.Reset(original, default, compileOnly: true));
        Assert.False(File.Exists(tree.Output));
        Assert.Equal("source", File.ReadAllText(tree.Source));
        var assembly = template.Map(Path.Combine(original, "obj", "Code.dll"));
        Assert.Equal("switched assembly", File.ReadAllText(assembly));
        using var test = new Workspace(template.Root, default, includeBuildOutputs: true);
        File.WriteAllText(test.Map(assembly), "test write");
        Assert.Equal("switched assembly", File.ReadAllText(assembly));
        Assert.Equal("output", File.ReadAllText(Path.Combine(original, "obj", "Code.dll")));
    }

    [Fact]
    public void RestoresMissingOutputsAndSameSizeEditsDespiteOriginalTimestamp()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var tree = new Fixture();
        var edited = tree.Source;
        var written = File.GetLastWriteTimeUtc(edited);
        File.WriteAllText(edited, "mutant");
        File.SetLastWriteTimeUtc(edited, written);
        File.Delete(tree.Output);
        Assert.True(tree.Reset.TryRestore(tree.Copy.Root, default));
        Assert.Equal("source", File.ReadAllText(edited));
        Assert.Equal("output", File.ReadAllText(tree.Output));
        Assert.True(tree.Reset.TryRestore(tree.Copy.Root, default));
    }

    [Fact]
    public void RejectsUnexpectedOutputsAndLinksWithoutWritingThroughThem()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var tree = new Fixture();
        var extra = Path.Combine(tree.Copy.Root, "unexpected");
        File.WriteAllText(extra, "extra");
        Assert.False(tree.Reset.TryRestore(tree.Copy.Root, default));
        File.Delete(extra);
        File.Delete(tree.Source);
        File.CreateSymbolicLink(tree.Source, tree.Output);
        Assert.False(tree.Reset.TryRestore(tree.Copy.Root, default));
        Assert.Equal("output", File.ReadAllText(tree.Output));
        File.Delete(tree.Source);
        Directory.Delete(Path.GetDirectoryName(tree.Output)!, true);
        Directory.CreateSymbolicLink(Path.GetDirectoryName(tree.Output)!, tree.Original.FullName);
        Assert.False(tree.Reset.TryRestore(tree.Copy.Root, default));
        Assert.Equal("source", File.ReadAllText(Path.Combine(tree.Original.FullName, "Code.cs")));
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "link")]
    private static extern int Link(string existing, string target);

    [Fact]
    public void RejectsExternalHardLinksEvenWhenContentsMatch()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var tree = new Fixture();
        File.Delete(tree.Source);
        Assert.Equal(0, Link(Path.Combine(tree.Original.FullName, "Code.cs"), tree.Source));
        Assert.False(tree.Reset.TryRestore(tree.Copy.Root, default));
    }

    [Fact]
    public void OnlyConsecutiveCompilerRequestsCanRetainFiles()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var tree = new Fixture();
        var original = tree.Original.FullName;
        using var snapshot = new FreshBuildSnapshot(tree.Copy, new Workspace(original, default, true),
            FreshBuildSnapshot.Fingerprint(original, default), tree.Output, tree.Output, [], []);
        Assert.True(snapshot.Reset(original, default, compileOnly: true));
        Assert.False(snapshot.UsedVerifiedReset);
        snapshot.MarkCompilerComplete();
        File.WriteAllText(tree.Source, "mutant");
        Assert.True(snapshot.Reset(original, default, compileOnly: true));
        Assert.True(snapshot.UsedVerifiedReset);
        Assert.False(File.Exists(tree.Output));
        Assert.Equal("source", File.ReadAllText(tree.Source));
        snapshot.MarkCompilerComplete();
        Assert.True(snapshot.Reset(original, default));
        Assert.False(snapshot.UsedVerifiedReset);
        Assert.True(snapshot.Reset(original, default, compileOnly: true));
        Assert.False(snapshot.UsedVerifiedReset);
        snapshot.MarkCompilerComplete();
        File.WriteAllText(Path.Combine(tree.Copy.Root, "extra"), "unexpected");
        Assert.True(snapshot.Reset(original, default, compileOnly: true));
        Assert.False(snapshot.UsedVerifiedReset);
        Assert.False(File.Exists(Path.Combine(tree.Copy.Root, "extra")));
        File.WriteAllText(Path.Combine(original, "Code.cs"), "edited");
        Assert.False(snapshot.Reset(original, default, compileOnly: true));
    }

    [Fact]
    public void CancelledRestoreDoesNotWrite()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var tree = new Fixture();
        File.WriteAllText(tree.Source, "mutant");
        Assert.Throws<OperationCanceledException>(() =>
            tree.Reset.TryRestore(tree.Copy.Root, new CancellationToken(true)));
        Assert.Equal("mutant", File.ReadAllText(tree.Source));
    }

    private sealed class Fixture : IDisposable
    {
        public DirectoryInfo Original { get; } = Directory.CreateTempSubdirectory("rmut-reset-");
        public Workspace Copy { get; }
        public CompileReset Reset { get; }
        public string Source => Path.Combine(Copy.Root, "Code.cs");
        public string Output => Path.Combine(Copy.Root, "obj", "Code.dll");

        public Fixture()
        {
            File.WriteAllText(Path.Combine(Original.FullName, "Code.cs"), "source");
            Original.CreateSubdirectory("obj");
            File.WriteAllText(Path.Combine(Original.FullName, "obj", "Code.dll"), "output");
            Copy = new Workspace(Original.FullName, default, includeBuildOutputs: true);
            Reset = new CompileReset(Original.FullName, default);
        }

        public void Dispose()
        {
            Copy.Dispose();
            Original.Delete(true);
        }
    }
}
