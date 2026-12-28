using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Rmut.Compiler;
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheBuildOfTheLastRunIsReusedOnlyWhenItIsIntact(bool skipAnalyzers)
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());");
        using var storage = new TemporaryDirectory();
        fixture.Add("prod/Other.cs", OtherSource);
        fixture.Add("prod/.editorconfig", "[*.cs]\ndotnet_diagnostic.CA1827.severity = error\n");
        var build = Path.Combine(storage.Directory.FullName, "record", "rmut-last-build");
        const string Reused = "The build of the last run was reused. 1 source files changed.";
        const string AnalyzersOff = "Original build: code analyzers off, one MSBuild node.";

        var (first, log) = await RunAsync();
        Assert.Contains("Not reusing the last build: there is no usable build of an earlier run.", log);
        Assert.Equal(skipAnalyzers, log.Contains(AnalyzersOff));
        Assert.True(Directory.Exists(build), string.Join('\n', log));

        // Only a build of the edited file contains the added mutant.
        fixture.Replace("prod/Calculator.cs", Source + "\npublic static class Added { public static int Value() => 4 - 3; }\n");
        var (edited, editLog) = await RunAsync();
        Assert.Contains(Reused, editLog);
        Assert.Equal(skipAnalyzers, editLog.Contains(AnalyzersOff));
        Assert.Equal(["prod/Calculator.cs"], edited.Partial?.ChangedFiles);
        Assert.Contains(edited.Mutants, mutant => mutant is { Original: "-", Outcome: Outcome.Survived });
        Assert.Equal(first.Mutants.Where(mutant => mutant.Path == "prod/Calculator.cs").Select(Identity),
            edited.Mutants.Where(mutant => mutant.Path == "prod/Calculator.cs" && mutant.Original != "-").Select(Identity));

        if (!skipAnalyzers)
            await ExpectFullBuildsAsync();

        // An analyzer rejects this edit.
        fixture.Replace("prod/Other.cs", OtherSource + "public static class Counted { public static bool Any(System.Collections.Generic.IEnumerable<int> items) => System.Linq.Enumerable.Count(items) > 0; }\n");
        var (rejected, rejectedLog) = await RunAsync();
        Assert.True((skipAnalyzers ? Outcome.Passed : Outcome.BuildFailed) == rejected.Baseline.Outcome, string.Join('\n', rejectedLog));
        Assert.Equal(skipAnalyzers, rejectedLog.Contains(Reused));

        async Task ExpectFullBuildsAsync()
        {
            // The hash does not cover the times. MSBuild then skips the changed file.
            var later = DateTime.UtcNow.AddHours(1);
            foreach (var file in Directory.EnumerateFiles(build, "*", SearchOption.AllDirectories))
                File.SetLastWriteTimeUtc(file, later);
            await ExpectFullBuildAsync("// 1", "The build did not record one compile of the production project.");

            File.AppendAllText(Directory.EnumerateFiles(build, "Calculator.dll", SearchOption.AllDirectories).First(), "damaged");
            await ExpectFullBuildAsync("// 2", "the kept build is missing or changed.");
        }

        async Task ExpectFullBuildAsync(string comment, string reason)
        {
            fixture.Replace("prod/Calculator.cs", fixture.Read("prod/Calculator.cs") + comment + "\n");
            var (report, lines) = await RunAsync();
            Assert.True(lines.Contains($"Not reusing the last build: {reason}"), string.Join('\n', lines));
            Assert.DoesNotContain(Reused, lines);
            Assert.Equal(edited.Mutants.Select(Identity), report.Mutants.Select(Identity));
            Assert.Equal(["prod/Calculator.cs"], report.Partial?.ChangedFiles);
        }

        async Task<(RunReport, List<string>)> RunAsync()
        {
            var lines = new List<string>();
            return (await fixture.RunRecordedAsync(storage.Directory, lines.Add, copies: true, reuseBuild: true, skipAnalyzers: skipAnalyzers), lines);
        }
    }

    [Fact]
    public async Task BuildFailuresAreReusedUntilTheDeclarationsChange()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());");
        using var storage = new TemporaryDirectory();
        const string Edited = "global using System.Text;\npublic static class Edited { public static int Value() => 4 - 3; }\n";
        fixture.Add("prod/Edited.cs", Edited);

        var (first, log) = await RunAsync();
        var failures = first.Mutants.Where(mutant => mutant is { Path: "prod/Calculator.cs", Outcome: Outcome.BuildFailed }).ToArray();
        Assert.True(failures.Length != 0, string.Join('\n', log));
        Assert.DoesNotContain(first.Mutants, mutant => mutant.Reused);

        // Twice, because the second run reads what the first partial run recorded.
        foreach (var body in new[] { "5 - 3", "6 - 3" })
        {
            fixture.Replace("prod/Edited.cs", Edited.Replace("4 - 3", body, StringComparison.Ordinal));
            var (edited, _) = await RunAsync();
            Assert.Equal(failures.Select(mutant => mutant with { Reused = true }), edited.Mutants.Where(mutant => mutant.Outcome == Outcome.BuildFailed));
            Assert.All(edited.Mutants.Where(mutant => mutant is { Path: "prod/Calculator.cs", Reused: false }), mutant => Assert.Equal(Outcome.Ignored, mutant.Outcome));
            Assert.Contains(edited.Mutants, mutant => mutant is { Path: "prod/Edited.cs", Outcome: Outcome.Survived });
        }

        fixture.Replace("prod/Edited.cs", Edited.Replace("global using System.Text;", "", StringComparison.Ordinal));
        var (changed, changedLog) = await RunAsync();
        Assert.Contains("Not reusing build failures: The edit changed what the project declares.", changedLog);
        Assert.All(changed.Mutants.Where(mutant => mutant.Path == "prod/Calculator.cs"), mutant => Assert.Equal(Outcome.Ignored, mutant.Outcome));
        Assert.Equal(["prod/Edited.cs"], changed.Partial?.ChangedFiles);

        async Task<(RunReport, List<string>)> RunAsync()
        {
            var lines = new List<string>();
            return (await fixture.RunRecordedAsync(storage.Directory, lines.Add, copies: true, reuseFailures: true), lines);
        }
    }

    [Theory]
    [InlineData("return 1;", "return 2 + Local(); int Local() => 3;", true)]
    [InlineData("=> 4;", "=> 5;", true)]
    [InlineData("// comment", "// another", true)]
    [InlineData("global using System.Text;", "", false)]
    [InlineData("global using System.Text;", "global using System.Text; global using System.IO;", false)]
    [InlineData("Limit = 1", "Limit = 2", false)]
    [InlineData("private int Hidden(int value)", "private int Hidden(long value)", false)]
    [InlineData("private int Hidden(int value)", "private int Hidden(int other)", false)]
    [InlineData("AssemblyTitle(\"a\")", "AssemblyTitle(\"b\")", false)]
    [InlineData("partial void Unused(int value);", "partial void Unused(long value);", false)]
    [InlineData("string? Name", "string Name", false)]
    [InlineData("public partial class C", "public sealed partial class C", false)]
    public void OnlyMethodBodiesKeepTheDeclarations(string original, string edit, bool same)
    {
        const string Source = """
            global using System.Text;
            [assembly: System.Reflection.AssemblyTitle("a")]
            // comment
            public partial class C
            {
                private const int Limit = 1;
                public string? Name = "";
                public int Property => 4;
                private int Hidden(int value) { return 1; }
                partial void Unused(int value);
            }
            """;
        Assert.Contains(original, Source, StringComparison.Ordinal);
        var before = Hash(Source);
        Assert.NotNull(before);

        var after = Hash(Source.Replace(original, edit, StringComparison.Ordinal));

        Assert.NotNull(after);
        Assert.Equal(same, before == after);
        Assert.Null(Hash(Source + "class C {"));

        static string? Hash(string source)
        {
            var tree = CSharpSyntaxTree.ParseText(source);
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Where(path => Path.GetFileName(path) is "System.Private.CoreLib.dll" or "System.Runtime.dll")
                .Select(path => MetadataReference.CreateFromFile(path));
            var compilation = CSharpCompilation.Create("a", [tree], references, new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary, deterministic: true, nullableContextOptions: NullableContextOptions.Enable));
            return Declarations.Hash([tree], compilation);
        }
    }

    [Fact]
    public async Task TheLastBuildIsComparedBeforeTheBuildDirectoryIsFilled()
    {
        using var outside = OutsideTheTestBuild();
        using var storage = new TemporaryDirectory();
        string Create(string name) => Directory.CreateDirectory(Path.Combine(storage.Directory.FullName, name)).FullName;
        var (input, build, directory) = (Create("input"), Create("build"), Path.Combine(storage.Directory.FullName, "record"));
        var manifest = Path.Combine(storage.Directory.FullName, "inputs.json");
        File.WriteAllText(manifest, """{ "complete": true, "externalInputs": [] }""");
        File.WriteAllText(Path.Combine(build, "project.assets.json"), """{ "packageFolders": {}, "libraries": {} }""");
        foreach (var file in new[] { "A.cs", "Tests.cs", "Tests.csproj" })
            File.WriteAllText(Path.Combine(input, file), "1");

        using (var record = Open())
        {
            Assert.Null(await FindAsync(record));
            // Another run may not use the same build directory at the same time.
            using (var other = Open())
                Assert.Null(other.BuildRoot);
            using var inputs = new Workspace(input, default);
            await record.FindChangedSourcesAsync(inputs, build, Path.Combine(input, "Tests.csproj"), ["A.cs"], _ => true, TimeSpan.FromMinutes(1), default);
            record.Save(new LastBuild(build, ["A.cs"], new BuildRecord("", [], [], [], [], [])));
        }

        using (var record = Open())
        {
            // Nothing is there yet. The comparison must not need it.
            Assert.False(Path.Exists(record.BuildRoot));
            Assert.Equal([], (await FindAsync(record))?.Changed);
            File.WriteAllText(Path.Combine(input, "A.cs"), "2");
            Assert.Equal(["A.cs"], (await FindAsync(record))?.Changed);
            File.WriteAllText(Path.Combine(input, "Tests.cs"), "2");
            Assert.Null(await FindAsync(record));
            File.WriteAllText(Path.Combine(input, "Tests.cs"), "1");
            Assert.NotNull(await FindAsync(record));
            var extra = Path.Combine(directory, "rmut-last-build", "extra");
            File.WriteAllText(extra, "");
            Assert.Null(await FindAsync(record));
            File.Delete(extra);
            Assert.NotNull(await FindAsync(record));
            Directory.Delete(Path.Combine(directory, "rmut-last-build"), recursive: true);
            Assert.Null(await FindAsync(record));
        }

        RunRecord Open() => RunRecord.Open(directory, manifest, input, "", null, null, keepBuild: true);

        async Task<(LastBuild Build, IReadOnlyList<string> Changed)?> FindAsync(RunRecord record)
        {
            using var inputs = new Workspace(input, default);
            return await record.FindLastBuildAsync(inputs, inputs.Map(Path.Combine(input, "Tests.csproj")), TimeSpan.FromMinutes(1), default);
        }
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{ "environment": "production", "files": null }""")]
    [InlineData("[1, 2]")]
    public async Task AFileThatIsNoRunRecordIsNotReplacedByOne(string content)
    {
        using var outside = OutsideTheTestBuild();
        using var storage = new TemporaryDirectory();
        string Create(string name) => Directory.CreateDirectory(Path.Combine(storage.Directory.FullName, name)).FullName;
        var (input, build, directory) = (Create("input"), Create("output"), Create("record"));
        var (path, manifest) = (Path.Combine(directory, "run.json"), Path.Combine(storage.Directory.FullName, "inputs.json"));
        File.WriteAllText(manifest, """{ "complete": true, "externalInputs": [] }""");
        File.WriteAllText(Path.Combine(build, "project.assets.json"), """{ "packageFolders": {}, "libraries": {} }""");
        File.WriteAllText(Path.Combine(input, "Tests.csproj"), "1");
        File.WriteAllText(path, content);

        Assert.Contains($"The run record was not saved: {path} is in the way, and it is not a run record.", await SaveAsync());
        Assert.Equal(content, File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFileSystemEntries(directory));

        // Rmut replaces its own record.
        File.Delete(path);
        Assert.DoesNotContain(await SaveAsync(), line => line.Contains("not saved", StringComparison.Ordinal));
        var record = File.ReadAllText(path);
        File.WriteAllText(Path.Combine(input, "Tests.csproj"), "2");
        Assert.DoesNotContain(await SaveAsync(), line => line.Contains("not saved", StringComparison.Ordinal));
        Assert.NotEqual(record, File.ReadAllText(path));

        async Task<List<string>> SaveAsync()
        {
            var lines = new List<string>();
            using var opened = RunRecord.Open(directory, manifest, input, "", null, lines.Add);
            using var inputs = new Workspace(input, default);
            await opened.FindChangedSourcesAsync(inputs, build, Path.Combine(input, "Tests.csproj"), [], _ => true, TimeSpan.FromMinutes(1), default);
            opened.Save();
            return lines;
        }
    }

    [Theory]
    [InlineData("rmut-last-build")]
    [InlineData("rmut-last-build-new")]
    public async Task ADirectoryThatRmutDidNotWriteIsNotReplacedByTheLastBuild(string name)
    {
        using var outside = OutsideTheTestBuild();
        using var storage = new TemporaryDirectory();
        string Create(params string[] names) => Directory.CreateDirectory(Path.Combine([storage.Directory.FullName, .. names])).FullName;
        var (input, build, taken) = (Create("input"), Create("output"), Create("record", name));
        // A name as common as "build" can be the user's too.
        var (foreign, other) = (Path.Combine(taken, "mine.txt"), Path.Combine(Create("record", "build"), "mine.txt"));
        var kept = Path.Combine(storage.Directory.FullName, "record", "rmut-last-build");
        var manifest = Path.Combine(storage.Directory.FullName, "inputs.json");
        File.WriteAllText(manifest, """{ "complete": true, "externalInputs": [] }""");
        File.WriteAllText(Path.Combine(build, "project.assets.json"), """{ "packageFolders": {}, "libraries": {} }""");
        foreach (var file in new[] { Path.Combine(input, "A.cs"), Path.Combine(input, "Tests.csproj"), foreign, other })
            File.WriteAllText(file, "1");

        var log = await SaveAsync();
        Assert.Contains($"The original build is not kept. {taken} is in the way, and Rmut did not write it.", log);
        Assert.Equal("1", File.ReadAllText(foreign));
        // The inputs are recorded all the same.
        log = await SaveAsync();
        Assert.DoesNotContain(log, line => line.StartsWith("Testing every file: ", StringComparison.Ordinal));
        Assert.Equal("1", File.ReadAllText(foreign));

        Directory.Delete(taken, recursive: true);
        Assert.Empty(await SaveAsync());
        Assert.True(File.Exists(Path.Combine(kept, "project.assets.json")));

        // A run stopped after it had deleted the old build, and before it could save a record.
        Directory.Move(kept, kept + "-new");
        File.Delete(Path.Combine(storage.Directory.FullName, "record", "run.json"));
        Assert.DoesNotContain(await SaveAsync(), line => line.Contains("in the way", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(kept, "project.assets.json")));
        Assert.False(Path.Exists(kept + "-new"));
        Assert.Equal("1", File.ReadAllText(other));

        async Task<List<string>> SaveAsync()
        {
            var lines = new List<string>();
            using var record = RunRecord.Open(Path.Combine(storage.Directory.FullName, "record"), manifest, input, "", null, lines.Add, keepBuild: true);
            using var inputs = new Workspace(input, default);
            await record.FindChangedSourcesAsync(inputs, build, Path.Combine(input, "Tests.csproj"), ["A.cs"], _ => true, TimeSpan.FromMinutes(1), default);
            record.Save(new LastBuild(build, ["A.cs"], new BuildRecord("", [], [], [], [], [])));
            return lines;
        }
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
    public void OnlyTheNamedVariablesAreLeftOut()
    {
        const string name = "Rmut-test-ignored";
        using var variable = new EnvironmentVariable(name, "1");
        var all = CacheInputs.Parse("""{ "complete": true, "externalInputs": ["data"] }""")!;
        var some = CacheInputs.Parse($$"""{ "complete": true, "externalInputs": ["data"], "ignoredVariables": ["{{name}}", "{{name}}", "{{name}}-other"] }""")!;
        Assert.Equal(["data"], some.ExternalInputs);
        Assert.Equal([name, $"{name}-other"], some.IgnoredVariables);
        Assert.Empty(all.IgnoredVariables);
        Assert.Equal(all.Variables().Where(item => item.Name != name), some.Variables());
        Assert.Contains((name, "1"), all.Variables());
        // Other casing is another variable, except on Windows.
        var cased = CacheInputs.Parse($$"""{ "complete": true, "externalInputs": [], "ignoredVariables": ["{{name.ToLowerInvariant()}}"] }""")!;
        Assert.Equal(!OperatingSystem.IsWindows(), cased.Variables().Contains((name, "1")));
        Assert.Null(CacheInputs.Parse("""{ "complete": false, "externalInputs": [] }"""));
        Assert.Null(CacheInputs.Parse("""{ "complete": true }"""));
        Assert.Null(CacheInputs.Parse("""{ "complete": true, "externalInputs": [""] }"""));
    }

    [Fact]
    public async Task OnlyAnIgnoredVariableMayChangeInAPartialRun()
    {
        const string Ignored = "Environment variables that do not count as inputs, because the manifest names them: Test-run, Test-unset.";
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());");
        using var storage = new TemporaryDirectory();
        using var one = new EnvironmentVariable("Test-run", "first-value");
        using var two = new EnvironmentVariable("Test-counted", null);

        var (first, log) = await RunAsync();
        Assert.True(first.Baseline.Outcome == Outcome.Passed, string.Join('\n', log));
        Assert.Contains(Ignored, log);
        Assert.Equal(["Test-run", "Test-unset"], first.IgnoredVariables);

        using (new EnvironmentVariable("Test-run", "second-value"))
        {
            var (partial, lines) = await RunAsync();
            Assert.True(partial.Partial is { ChangedFiles.Count: 0 }, string.Join('\n', lines));
            // A partial run says it too.
            Assert.Contains(Ignored, lines);
            Assert.Equal(["Test-run", "Test-unset"], partial.IgnoredVariables);
            Assert.DoesNotContain(lines, line => line.Contains("second-value", StringComparison.Ordinal));
            Assert.DoesNotContain("Test-run", File.ReadAllText(Path.Combine(storage.Directory.FullName, "record", "run.json")));

            using (new EnvironmentVariable("Test-counted", "1"))
            {
                (partial, lines) = await RunAsync();
                Assert.Null(partial.Partial);
                Assert.Contains("Testing every file: the environment variables changed (new: Test-counted).", lines);
            }
        }

        // Another list is another manifest, so an earlier result does not count.
        var (changed, _) = await RunAsync("");
        Assert.Null(changed.Partial);
        Assert.Null(changed.IgnoredVariables);

        async Task<(RunReport Report, List<string> Log)> RunAsync(string ignored = "\"Test-run\", \"Test-unset\"")
        {
            var lines = new List<string>();
            return (await fixture.RunRecordedAsync(storage.Directory, lines.Add, ignored: ignored), lines);
        }
    }

    [Fact]
    public async Task TheLogNamesTheChangedVariablesWithoutTheirValues()
    {
        using var outside = OutsideTheTestBuild();
        using var storage = new TemporaryDirectory();
        string Create(string name) => Directory.CreateDirectory(Path.Combine(storage.Directory.FullName, name)).FullName;
        var (input, build, directory) = (Create("input"), Create("output"), Create("record"));
        var manifest = Path.Combine(storage.Directory.FullName, "inputs.json");
        File.WriteAllText(manifest, """{ "complete": true, "externalInputs": [] }""");
        File.WriteAllText(Path.Combine(build, "project.assets.json"), """{ "packageFolders": {}, "libraries": {} }""");
        File.WriteAllText(Path.Combine(input, "Tests.csproj"), "1");
        using var one = new EnvironmentVariable("RMUT_TEST_ONE", "first-secret");
        using var two = new EnvironmentVariable("RMUT_TEST_TWO", null);

        await CompareAsync(save: true);
        var record = File.ReadAllText(Path.Combine(directory, "run.json"));
        Assert.Contains("RMUT_TEST_ONE", record);
        Assert.DoesNotContain("first-secret", record);
        Assert.DoesNotContain(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("first-secret"u8)), record, StringComparison.OrdinalIgnoreCase);

        Assert.Empty(await CompareAsync());
        Assert.Equal(["Testing every file: the options, the SDK, a package or an external input changed."], await CompareAsync(configuration: "other"));
        using (new EnvironmentVariable("RMUT_TEST_ONE", "second-secret"))
            Assert.Equal(["Testing every file: the value of at least one environment variable changed."], await CompareAsync());
        using (new EnvironmentVariable("RMUT_TEST_TWO", "third-secret"))
        {
            Assert.Equal(["Testing every file: the environment variables changed (new: RMUT_TEST_TWO)."], await CompareAsync());
            using (new EnvironmentVariable("RMUT_TEST_ONE", null))
                Assert.Equal(["Testing every file: the environment variables changed (new: RMUT_TEST_TWO; missing: RMUT_TEST_ONE)."], await CompareAsync());
        }

        async Task<List<string>> CompareAsync(bool save = false, string configuration = "")
        {
            var lines = new List<string>();
            using var opened = RunRecord.Open(directory, manifest, input, configuration, null, lines.Add);
            using var inputs = new Workspace(input, default);
            await opened.FindChangedSourcesAsync(inputs, build, Path.Combine(input, "Tests.csproj"), [], _ => true, TimeSpan.FromMinutes(1), default);
            if (save)
                opened.Save();
            return lines;
        }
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

    [Fact]
    public async Task TheRecordNamesTheThreadsThatTheTestsReallyUsed()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture($"Assert.Null(System.Environment.GetEnvironmentVariable(\"{ThreadsVariable}\")); Assert.Equal(5, Calculator.Tested());");
        using var storage = new TemporaryDirectory();
        const string Changed = "Testing every file: the tests of the last run had another thread pool.";

        // The baseline fails with the extra thread, so this run and its record use the default.
        var (first, log) = await RunAsync(extraThread: true);
        Assert.True(first.Baseline.Outcome == Outcome.Passed, string.Join('\n', log));
        Assert.Equal("default", first.TestThreads?.Used);

        fixture.Replace("prod/Calculator.cs", Source + "// 1\n");
        Assert.Equal(["prod/Calculator.cs"], (await RunAsync(extraThread: false)).Report.Partial?.ChangedFiles);

        // Tests that accept the extra thread use it, and then the default is another setting.
        fixture.Replace("test/CalculatorTests.cs", fixture.Read("test/CalculatorTests.cs").Replace("Assert.Null(", "System.GC.KeepAlive("));
        var (extra, _) = await RunAsync(extraThread: true);
        Assert.Equal("extra", extra.TestThreads?.Used);
        var (normal, lines) = await RunAsync(extraThread: false);
        Assert.Null(normal.Partial);
        Assert.Contains(Changed, lines);

        async Task<(RunReport Report, List<string> Log)> RunAsync(bool extraThread)
        {
            var lines = new List<string>();
            return (await fixture.RunRecordedAsync(storage.Directory, lines.Add, copies: true, extraThread: extraThread), lines);
        }
    }

    private sealed partial class Fixture
    {
        public Task<RunReport> RunRecordedAsync(DirectoryInfo storage, Action<string> log, bool switched = false, bool copies = false,
            bool reuseBuild = false, bool skipAnalyzers = false, bool reuseFailures = false, bool extraThread = false, string ignored = "")
        {
            var manifest = Path.Combine(storage.FullName, "inputs.json");
            File.WriteAllText(manifest, $$"""{ "complete": true, "externalInputs": [], "ignoredVariables": [{{ignored}}] }""");
            return NativeRunner.RunAsync(options with
            {
                RunRecord = new(Path.Combine(storage.FullName, "record"), manifest, ReuseBuild: reuseBuild, ReuseFailures: reuseFailures), SkipOriginalAnalyzers = skipAnalyzers, ExtraTestThread = extraThread,
                Switched = switched, ReuseProjectBuild = switched,
                BuildMutantsInMemory = copies, WarmTestHost = copies, MethodCopies = copies
            }, TimeSpan.FromMinutes(2), log, default);
        }
    }
}
