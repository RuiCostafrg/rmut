using Xunit;

namespace Rmut.Cli.Tests;

// One of these tests changes an environment variable, so they share the class that runs one test at a time.
public sealed partial class MutationRunnerTests
{
    private const string OtherSource = "public static class Other { public static int Sum(int left, int right) => left + right; }\n";

    [Fact]
    public void OnlyAnOrdinalMatchCountsAsChangedInAPartialRun()
    {
        const string path = "src/Café.cs";
        Assert.False(EvaluationSession.IsUnchanged(null, path));
        Assert.True(EvaluationSession.IsUnchanged([], path));
        Assert.False(EvaluationSession.IsUnchanged([path], path));
        Assert.True(EvaluationSession.IsUnchanged([path], "src/café.cs"));
        Assert.True(EvaluationSession.IsUnchanged([path], "src/Cafe\u0301.cs"));

        var changed = Enumerable.Range(0, 1000).Select(i => $"src/File{i:D4}.cs")
            .Append(path).Append("src/東京.cs").Order(StringComparer.Ordinal).ToArray();
        foreach (var candidate in changed.Append("src/File0500.CS").Append("src/大阪.cs"))
            Assert.Equal(!changed.Contains(candidate), EvaluationSession.IsUnchanged(changed, candidate));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyFilesThatChangedSinceTheLastRunAreTested(bool switched)
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());");
        using var storage = new TemporaryDirectory();
        fixture.Add("prod/Other.cs", OtherSource);
        List<string> firstLog = [], editLog = [];

        var first = await fixture.RunRecordedAsync(storage.Directory, firstLog.Add, switched, copies: !switched);
        Assert.True(first.Baseline.Outcome == Outcome.Passed, string.Join('\n', firstLog));
        Assert.Null(first.Partial);
        AssertLogged(firstLog, "Testing every file: there is no usable record of an earlier run.");
        Assert.DoesNotContain(first.Mutants, mutant => mutant.Outcome == Outcome.Ignored);

        fixture.Replace("prod/Calculator.cs", Source + "\npublic static class Added { public static int Value() => 4 - 3; }\n");
        var edited = await fixture.RunRecordedAsync(storage.Directory, editLog.Add, switched, copies: !switched);
        Assert.Equal(first.Mutants.Where(mutant => mutant.Path == "prod/Calculator.cs").Select(Identity),
            edited.Mutants.Where(mutant => mutant.Path == "prod/Calculator.cs").Take(first.Mutants.Count(mutant => mutant.Path == "prod/Calculator.cs")).Select(Identity));
        Assert.Contains(edited.Mutants, mutant => mutant is { Original: "-", Outcome: Outcome.Survived });
        Assert.Equal(switched, editLog.Exists(line => line.StartsWith("Switched execution ", StringComparison.Ordinal)));
        var untested = edited.Mutants.Where(mutant => mutant.Path == "prod/Other.cs").ToArray();
        Assert.NotEmpty(untested);
        Assert.All(untested, mutant => Assert.Equal((Outcome.Ignored, "This file did not change since the last run."), (mutant.Outcome, mutant.Details)));
        if (!switched)
            Assert.All(edited.Mutants.Except(untested), mutant =>
                Assert.True(editLog.Contains($"Method copy {mutant.Id}") || editLog.Contains($"In-memory build {mutant.Id}"), string.Join('\n', editLog)));
        Assert.Equal(["prod/Calculator.cs"], edited.Partial?.ChangedFiles);
        Assert.Equal(untested.Length, edited.Partial?.UntestedMutants);
        AssertLogged(editLog, $"Partial run: {untested.Length} mutants in unchanged files were not tested.");

        if (switched)
            return;
        // The partial run is now the last run, and nothing changed since.
        var unchanged = await fixture.RunRecordedAsync(storage.Directory, _ => { }, copies: true);
        Assert.Equal([], unchanged.Partial?.ChangedFiles);
        Assert.Equal(edited.Mutants.Count, unchanged.Partial?.UntestedMutants);
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task AChangedFileThatTheTestsAlsoCompileTestsEveryFile()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", additionalInputs: new Dictionary<string, string>
        {
            ["prod/Other.cs"] = OtherSource.Replace("public static class", "internal static class", StringComparison.Ordinal),
            ["test/Calculator.Tests.csproj"] = Fixture.TestProject.Replace("<ItemGroup>", "<ItemGroup><Compile Include=\"../prod/Other.cs\" />", StringComparison.Ordinal)
        });
        using var storage = new TemporaryDirectory();
        var log = new List<string>();

        var first = await fixture.RunRecordedAsync(storage.Directory, log.Add);
        Assert.True(first.Baseline.Outcome == Outcome.Passed, string.Join('\n', log));
        fixture.Replace("prod/Other.cs", fixture.Read("prod/Other.cs") + "// Edited\n");
        var edited = await fixture.RunRecordedAsync(storage.Directory, log.Add);

        Assert.Null(edited.Partial);
        Assert.Equal(first.Mutants.Select(Identity), edited.Mutants.Select(Identity));
        AssertLogged(log, "Testing every file: prod/Other.cs changed, and it is not a source file of only the mutated project.");
    }

    [Fact]
    public async Task AFailedBaselineKeepsTheLastRecord()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(99, Calculator.Tested());");
        using var storage = new TemporaryDirectory();

        var report = await fixture.RunRecordedAsync(storage.Directory, _ => { });

        Assert.Equal(Outcome.TestFailed, report.Baseline.Outcome);
        Assert.Empty(Directory.GetFiles(Path.Combine(storage.Directory.FullName, "record")));
    }

    [Fact]
    public async Task EveryChangeOutsideTheProductionSourcesTestsEveryFile()
    {
        using var outside = OutsideTheTestBuild();
        using var storage = new TemporaryDirectory();
        var input = Directory.CreateDirectory(Path.Combine(storage.Directory.FullName, "input")).FullName;
        var external = Path.Combine(storage.Directory.FullName, "external.txt");
        var manifest = Path.Combine(storage.Directory.FullName, "inputs.json");
        File.WriteAllText(manifest, """{ "complete": true, "externalInputs": ["external.txt"] }""");
        File.WriteAllText(external, "1");
        Write("A.cs", "1");
        Write("B.cs", "1");
        Write("Tests.cs", "1");
        Write("Tests.csproj", "1");
        // The build adds this file, so it is not an input.
        var build = Directory.CreateDirectory(Path.Combine(storage.Directory.FullName, "build")).FullName;
        File.WriteAllText(Path.Combine(build, "project.assets.json"), """{ "packageFolders": {}, "libraries": {} }""");

        Assert.Null(await FindAsync(save: true));
        Assert.Equal([], await FindAsync());
        Write("B.cs", "2");
        Assert.Equal(["B.cs"], await FindAsync());
        Write("C.cs", "1");
        Assert.Equal(["B.cs", "C.cs"], await FindAsync(save: true, sources: ["A.cs", "B.cs", "C.cs"]));
        Assert.Equal([], await FindAsync(sources: ["A.cs", "B.cs", "C.cs"]));

        // The project can name a file with other casing than the disk.
        Write("A.cs", "2");
        Assert.Null(await FindAsync(sources: ["a.cs", "B.cs", "C.cs"]));
        Write("A.cs", "1");

        await ExpectEveryFileAsync(() => Write("Tests.cs", "2"), () => Write("Tests.cs", "1"));
        await ExpectEveryFileAsync(() => Write("Tests.csproj", "2"), () => Write("Tests.csproj", "1"));
        await ExpectEveryFileAsync(() => Write("global.json", "{}"), () => File.Delete(Path.Combine(input, "global.json")));
        await ExpectEveryFileAsync(() => File.Delete(Path.Combine(input, "A.cs")), () => Write("A.cs", "1"));
        await ExpectEveryFileAsync(() => File.WriteAllText(external, "2"), () => File.WriteAllText(external, "1"));
        using (new Variables(("RMUT_RECORD_TEST", "1")))
            Assert.Null(await FindAsync());
        Assert.Null(await FindAsync(configuration: "other"));

        // The last run wrote its report into the workspace. A new run needs another name or the file deleted.
        Assert.NotNull(await FindAsync(save: true, sources: ["A.cs", "B.cs", "C.cs"], report: "first.json"));
        Write("first.json", "{}");
        Assert.Equal([], await FindAsync(sources: ["A.cs", "B.cs", "C.cs"], report: "second.json"));
        await ExpectEveryFileAsync(() => Write("other.json", "{}"), () => File.Delete(Path.Combine(input, "other.json")));
        File.Delete(Path.Combine(input, "first.json"));
        Assert.Equal([], await FindAsync(sources: ["A.cs", "B.cs", "C.cs"], report: "first.json"));

        await ExpectEveryFileAsync(() => File.WriteAllText(manifest, """{ "complete": false, "externalInputs": [] }"""),
            () => File.WriteAllText(manifest, """{ "complete": true, "externalInputs": ["external.txt"] }"""));
        File.WriteAllText(Path.Combine(storage.Directory.FullName, "record", "run.json"), "{");
        Assert.Null(await FindAsync());

        void Write(string name, string content) => File.WriteAllText(Path.Combine(input, name), content);

        async Task ExpectEveryFileAsync(Action change, Action undo)
        {
            change();
            Assert.Null(await FindAsync());
            undo();
            Assert.Equal([], await FindAsync(sources: ["A.cs", "B.cs", "C.cs"]));
        }

        async Task<IReadOnlyList<string>?> FindAsync(bool save = false, string configuration = "", string[]? sources = null, string? report = null)
        {
            using var inputs = new Workspace(input, default);
            var record = RunRecord.Open(Path.Combine(storage.Directory.FullName, "record"), manifest, input, configuration,
                report is null ? null : Path.Combine(input, report), null);
            var changed = await record.FindChangedSourcesAsync(inputs, build, Path.Combine(build, "Tests.csproj"),
                sources ?? ["A.cs", "B.cs"], _ => true, TimeSpan.FromMinutes(1), default);
            if (save)
                record.Save();
            return changed;
        }
    }

    private sealed partial class Fixture
    {
        public Task<RunReport> RunRecordedAsync(DirectoryInfo storage, Action<string> log, bool switched = false, bool copies = false)
        {
            var manifest = Path.Combine(storage.FullName, "inputs.json");
            File.WriteAllText(manifest, """{ "complete": true, "externalInputs": [] }""");
            return NativeRunner.RunAsync(options with
            {
                RunRecord = new(Path.Combine(storage.FullName, "record"), manifest),
                Switched = switched, ReuseProjectBuild = switched,
                BuildMutantsInMemory = copies, WarmTestHost = copies, MethodCopies = copies
            }, TimeSpan.FromMinutes(2), log, default);
        }
    }
}
