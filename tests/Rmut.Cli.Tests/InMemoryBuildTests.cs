using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Rmut.Cli.Tests;

// Every comparison here is with a normal build of the same mutant.
public sealed partial class MutationRunnerTests
{
    private const string Unavailable = "In-memory build unavailable. ";
    private const string NotUsed = "In-memory build not used for ";

    [Fact]
    public async Task MutantsOfThePublicApiKeepTheNormalBuild()
    {
        using var outside = OutsideTheTestBuild();
        // The compiler copies public constants and default values into the test assembly, so an old copy of it would
        // still pass. The third mutant breaks only the build of the test project.
        using var fixture = new Fixture("""
            Assert.Equal(7, Calculator.Limit);
            Assert.Equal(9, Calculator.Echo());
            const uint positive = Calculator.Margin - 2;
            Assert.Equal(6u, positive);
            """, """
            public static class Calculator
            {
                public const int Limit = 4 + 3;
                public static int Echo(int value = 6 + 3) => value;
                public const int Margin = 4 + 4;
            }
            """);
        var log = new List<string>();

        var report = await fixture.RunInMemoryAsync(log.Add);

        Assert.True(report.Baseline.Outcome == Outcome.Passed, report.Baseline.Details);
        Assert.Equal([Outcome.Killed, Outcome.Killed, Outcome.BuildFailed], report.Mutants.Select(mutant => mutant.Outcome));
        Assert.All(report.Mutants, mutant => Assert.Contains($"{NotUsed}{mutant.Id}. The mutant changes the reference assembly.", log));
    }

    [Fact]
    public async Task MutantsBuiltInMemoryMatchNormalBuilds()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested()); Assert.Equal(0, Calculator.Depth(3));", """
            public static partial class Calculator
            {
                public static int Tested() => 3 + 2;
                public static int Untested() => 3 + 2;
                private const int Invalid = 3 * 0;
                public static bool Small(byte value) => value == 2 + 100;
                public static bool Counted(System.Collections.Generic.IEnumerable<int> items) => System.Linq.Enumerable.Count(items) >= 0;
                public static int Depth(int value) => value is 0 ? 0 : Depth(value - 1);
                [System.Text.RegularExpressions.GeneratedRegex("a+")]
                private static partial System.Text.RegularExpressions.Regex Pattern();
            }
            """);
        // Comparing a byte with a negative number, or an analyzer that fails, is only a warning by default.
        fixture.Replace("prod/Calculator.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><WarningsAsErrors>CS0652;AD0001</WarningsAsErrors><PathMap>$(MSBuildProjectDirectory)=/_/</PathMap></PropertyGroup></Project>
            """);
        // This rule accepts "Count() >= 0" and rejects the mutant "Count() > 0".
        fixture.Add("prod/.editorconfig", "[*.cs]\ndotnet_diagnostic.CA1827.severity = error\n");
        var log = new List<string>();

        var normal = await fixture.RunNativeAsync();
        var report = await fixture.RunInMemoryAsync(log.Add);

        Assert.True(report.Baseline.Outcome == Outcome.Passed, report.Baseline.Details);
        Assert.Equal(normal.Mutants.Select(Identity), report.Mutants.Select(Identity));
        Assert.Equal([Outcome.Killed, Outcome.Survived, Outcome.BuildFailed, Outcome.Survived, Outcome.BuildFailed,
                Outcome.Survived, Outcome.BuildFailed, Outcome.RunnerError],
            report.Mutants.Select(mutant => mutant.Outcome));
        string[] expected = ["In-memory build {0}", "In-memory build {0}", "In-memory build {0}", "In-memory build {0}",
            NotUsed + "{0}. *CS0652*", "In-memory build {0}", NotUsed + "{0}. *CA1827*", "In-memory build {0}"];
        foreach (var (mutant, pattern) in report.Mutants.Zip(expected))
        {
            var regex = "^" + Regex.Escape(string.Format(pattern, mutant.Id)).Replace("\\*", ".*", StringComparison.Ordinal) + "$";
            Assert.Contains(log, line => Regex.IsMatch(line, regex, RegexOptions.Singleline));
        }
        Assert.Single(log, line => line.StartsWith("In-memory build compiled 8 mutants: ", StringComparison.Ordinal));
        fixture.AssertInputsUnchanged();
    }

    [Theory]
    // There is room for one mutant at a time, so every other one goes away first.
    [InlineData(1, 1, 1, 1, 1, 1)]
    // There is room for all. The first compile starts at the second mutant, and the next one adds only what is missing.
    [InlineData(1L << 20, 2, 1)]
    public async Task MutantsThatDoNotFitOnTheDiskTogetherAreCompiledAgain(long room, params int[] compiled)
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", "public static class Calculator { public static int Tested() => 3 + 2; }");
        using var workspace = await fixture.BuildAsync();
        using var original = new Workspace(workspace.Root, default, includeBuildOutputs: true);
        var record = JsonSerializer.Deserialize<BuildRecord>(await File.ReadAllTextAsync(Path.Combine(workspace.Root, "record.result")))!;
        var output = Path.Combine(workspace.Root, "prod", "obj", "Debug", "net10.0");
        var (build, refusal) = await InMemoryBuild.TryStartAsync(record, original, workspace, Path.Combine(output, "Calculator.dll"),
            Path.Combine(output, "refint", "Calculator.dll"), TimeSpan.FromMinutes(1), default);
        Assert.True(build is not null, refusal);
        await using var compiler = build;
        var log = new List<string>();
        using var mutants = new InMemoryWorkspace(compiler, original, workspace, log.Add, room: room);
        var source = Path.Combine(workspace.Root, "prod", "Calculator.cs");
        string[] ids = ["minus", "times", "invalid"];
        foreach (var (id, text) in ids.Zip(["3 - 2", "3 * 2", "3 +"]))
            await mutants.AddAsync(id, source, (await File.ReadAllTextAsync(source)).Replace("3 + 2", text, StringComparison.Ordinal), default);

        var tested = Path.Combine(workspace.Root, "test", "bin", "Debug", "net10.0", "Calculator.dll");
        var built = new Dictionary<string, byte[]>();
        foreach (var id in new[] { "times", "minus", "invalid", "times", "minus" })
        {
            var reply = await mutants.BuildAsync(id, default);
            Assert.False(compiler.CompilerRuns);
            Assert.Equal(id == "invalid" ? Rmut.Compiler.CompileStatus.Rejected : Rmut.Compiler.CompileStatus.Emitted, reply.Status);
            if (id == "invalid")
                continue;
            var content = await File.ReadAllBytesAsync(tested);
            Assert.Equal(built.TryAdd(id, content) ? content : built[id], content);
        }
        Assert.NotEqual(built["minus"], built["times"]);
        Assert.Equal(compiled, log.Where(line => line.StartsWith("In-memory build compiled ", StringComparison.Ordinal)).Select(line => int.Parse(line.Split(' ')[3])));
    }

    public static TheoryData<string, string, string, string> UnsupportedProjects => new()
    {
        { "prod/note.txt", "text", "<ItemGroup><EmbeddedResource Include=\"note.txt\" /></ItemGroup>", "The compiler option /resource is not supported." },
        { "prod/key.snk", "", "<PropertyGroup><SignAssembly>true</SignAssembly><AssemblyOriginatorKeyFile>key.snk</AssemblyOriginatorKeyFile></PropertyGroup>",
            "The compiler option /keyfile is not supported." },
        { "generator/Generator.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="Microsoft.CodeAnalysis.CSharp" Version="5.0.0" /></ItemGroup></Project>
            """, "<ItemGroup><ProjectReference Include=\"../generator/Generator.csproj\" OutputItemType=\"Analyzer\" ReferenceOutputAssembly=\"false\" /></ItemGroup>",
            "The project uses the source generator Generator.dll." },
        { "prod/note.txt", "text", "<Target Name=\"Weave\" AfterTargets=\"CoreCompile\"><Touch Files=\"@(IntermediateAssembly)\" /></Target>",
            "The build runs the step Touch of Calculator.csproj." },
        // Nothing but its name shows that this file has to do with the project.
        { "other/Other.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><AssemblyName>Calculator</AssemblyName></PropertyGroup></Project>",
            "<ItemGroup><ProjectReference Include=\"../other/Other.csproj\" ReferenceOutputAssembly=\"false\" /></ItemGroup>",
            "is not the file that the compiler wrote." }
    };

    [Theory]
    [MemberData(nameof(UnsupportedProjects))]
    public async Task UnsupportedProjectsKeepTheNormalBuild(string file, string content, string project, string reason)
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", "public static class Calculator { public static int Tested() => 3 + 2; }");
        fixture.Add(file, content);
        fixture.Replace("prod/Calculator.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\">{project}</Project>");
        if (file.EndsWith(".snk", StringComparison.Ordinal))
        {
            using var key = new RSACryptoServiceProvider(1024);
            fixture.WriteBytes(file, key.ExportCspBlob(includePrivateParameters: true));
        }
        if (file.StartsWith("generator/", StringComparison.Ordinal))
            fixture.Add("generator/Generator.cs", """
                using Microsoft.CodeAnalysis;
                [Generator(LanguageNames.CSharp)]
                public sealed class Generator : IIncrementalGenerator
                {
                    public void Initialize(IncrementalGeneratorInitializationContext context) { }
                }
                """);
        var log = new List<string>();

        var report = await fixture.RunInMemoryAsync(log.Add);

        Assert.True(report.Baseline.Outcome == Outcome.Passed, report.Baseline.Details);
        Assert.Equal(Outcome.Killed, Assert.Single(report.Mutants).Outcome);
        Assert.EndsWith(reason, Assert.Single(log, line => line.StartsWith(Unavailable, StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.DoesNotContain(log, line => line.StartsWith("In-memory build ready", StringComparison.Ordinal));
    }

    // MSBuild stops the build for this warning, and the compiler never hears of the setting.
    [Theory]
    [InlineData("<PropertyGroup><MSBuildTreatWarningsAsErrors>true</MSBuildTreatWarningsAsErrors></PropertyGroup>", "", "")]
    [InlineData("", "Directory.Build.rsp", "-warnaserror:CS0652")]
    public async Task WarningsThatOnlyMSBuildTreatsAsErrorsKeepTheNormalBuild(string project, string file, string content)
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.True(Calculator.Small(102));",
            "public static class Calculator { public static bool Small(byte value) => value == 2 + 100; }");
        fixture.Replace("prod/Calculator.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\">{project}</Project>");
        if (file.Length != 0)
            fixture.Add(file, content);
        var log = new List<string>();

        var report = await fixture.RunInMemoryAsync(log.Add);

        Assert.True(report.Baseline.Outcome == Outcome.Passed, report.Baseline.Details);
        Assert.Equal([Outcome.Killed, Outcome.BuildFailed], report.Mutants.Select(mutant => mutant.Outcome));
        Assert.Contains("treats warnings as errors", Assert.Single(log, line => line.StartsWith(Unavailable, StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SourcesThatTheBuildUsesTwiceKeepTheNormalBuild()
    {
        using var outside = OutsideTheTestBuild();
        // The mutant changes the file next to the tests too, and only that kills it.
        using var fixture = new Fixture("Assert.Contains(\"3 + 2\", System.IO.File.ReadAllText(System.IO.Path.Combine(System.AppContext.BaseDirectory, \"copy.txt\")));",
            "public static class Calculator { public static int Tested() => 3 + 2; }");
        fixture.Replace("test/Calculator.Tests.csproj", Fixture.TestProject.Replace("</ItemGroup>",
            "<Content Include=\"../prod/Calculator.cs\" Link=\"copy.txt\" CopyToOutputDirectory=\"Always\" /></ItemGroup>", StringComparison.Ordinal));
        var log = new List<string>();

        var report = await fixture.RunInMemoryAsync(log.Add);

        var mutant = Assert.Single(report.Mutants);
        Assert.Equal(Outcome.Killed, mutant.Outcome);
        Assert.Contains($"{NotUsed}{mutant.Id}. The build holds a copy of this file.", log);
    }

    [Fact]
    public async Task TestAssembliesWithAnotherNameAreFound()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());",
            "public static class Calculator { public static int Tested() => 3 + 2; }");
        fixture.Replace("test/Calculator.Tests.csproj", Fixture.TestProject.Replace("<PropertyGroup>",
            "<PropertyGroup><AssemblyName>Renamed</AssemblyName><OutputPath>elsewhere/</OutputPath>", StringComparison.Ordinal));
        var log = new List<string>();

        var report = await fixture.RunInMemoryAsync(log.Add, warm: true);

        Assert.True(report.Baseline.Outcome == Outcome.Passed, report.Baseline.Details);
        var mutant = Assert.Single(report.Mutants);
        Assert.Equal(Outcome.Killed, mutant.Outcome);
        AssertLogged(log, "Test assembly known from the original build.");
        AssertLogged(log, $"Warm execution {mutant.Id}");
    }

    [Fact]
    public void OnlyABuildThatNamesOneTestAssemblyIsTrusted()
    {
        var record = new BuildRecord("", [], [], [], [], new()
        {
            ["one"] = ["/a/Tests.dll"],
            ["none"] = [],
            ["several"] = ["/a/net9.0/Tests.dll", "/a/net10.0/Tests.dll"]
        });

        Assert.Equal("/a/Tests.dll", record.OutputOf("one"));
        Assert.All(["none", "several", "missing"], project => Assert.Null(record.OutputOf(project)));
    }

    [Fact]
    public async Task TestProjectsForSeveralFrameworksUseTheChosenOne()
    {
        using var outside = OutsideTheTestBuild();
        // Only the tests for .NET 10 can kill the mutant.
        using var fixture = new Fixture("""
            #if NET10_0
                    Assert.Equal(5, Calculator.Tested());
            #endif
            """, "public static class Calculator { public static int Tested() => 3 + 2; }");
        fixture.Replace("prod/Calculator.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup></Project>
            """);
        fixture.Replace("test/Calculator.Tests.csproj", Fixture.TestProject.Replace("<PropertyGroup>",
            "<PropertyGroup><TargetFrameworks>net9.0;net10.0</TargetFrameworks>", StringComparison.Ordinal));
        var log = new List<string>();

        var report = await fixture.RunReusedAsync(skipAnalyzers: false, compilerServer: false, log.Add, testFramework: "net10.0");

        Assert.True(report.Baseline.Outcome == Outcome.Passed, report.Baseline.Details);
        var mutant = Assert.Single(report.Mutants);
        Assert.Equal(Outcome.Killed, mutant.Outcome);
        AssertLogged(log, "MSBuild reused baseline build for switched project.");
    }

    [Fact]
    public async Task ProjectsThatCannotBeReproducedAreRefused()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Tested());", "public static class Calculator { public static int Tested() => 3 + 2; }");
        using var workspace = await fixture.BuildAsync();
        var record = JsonSerializer.Deserialize<BuildRecord>(await File.ReadAllTextAsync(Path.Combine(workspace.Root, "record.result")))!;
        var compile = Assert.Single(record.Production);
        var output = Path.Combine(workspace.Root, "prod", "obj", "Debug", "net10.0");
        async Task<string?> StartAsync(BuildRecord changed)
        {
            using var original = new Workspace(workspace.Root, default, includeBuildOutputs: true);
            var (build, refusal) = await InMemoryBuild.TryStartAsync(changed, original, workspace, Path.Combine(output, "Calculator.dll"),
                Path.Combine(output, "refint", "Calculator.dll"), TimeSpan.FromMinutes(1), default);
            if (build is not null)
                await build.DisposeAsync();
            return refusal;
        }

        Assert.Null(await StartAsync(record));
        // A second target framework is a second compile of the project.
        Assert.Contains("compiled the project 2 times", await StartAsync(record with { Production = [compile, compile] }), StringComparison.Ordinal);
        Assert.Contains("step Exec", await StartAsync(record with { Steps = [.. record.Steps, record.Steps[0] with { Task = "Exec" }] }), StringComparison.Ordinal);
        Assert.Contains("step Copy", await StartAsync(record with { Steps = [.. record.Steps,
            record.Steps.First(step => step.Task == "Copy") with { Assembly = Path.Combine(workspace.Root, "Copy.dll") }] }), StringComparison.Ordinal);
        foreach (var (option, reason) in new[]
        {
            ("/target:exe", "not a library"), ("/deterministic-", "not deterministic"), ("/debug:embedded", "symbol file"),
            ("/embed", "/embed"), ("/unknown:1", "/unknown"), ("/optimize+", "differs")
        })
            Assert.Contains(reason, await StartAsync(record with { Production = [compile with { Arguments = [.. compile.Arguments, option] }] }), StringComparison.Ordinal);

        // The runtime ignores bytes after the end of an assembly, so a step could add them and every test would still pass.
        foreach (var assembly in Directory.GetFiles(workspace.Root, "Calculator.dll", SearchOption.AllDirectories)
            .Where(path => !path.Contains("ref", StringComparison.Ordinal)))
            await File.AppendAllTextAsync(assembly, "changed");
        Assert.Contains("assembly compiled in memory differs", await StartAsync(record), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<Project><PropertyGroup><A>$([System.IO.File]::Exists('a.txt'))</A></PropertyGroup></Project>", true)]
    [InlineData("<Project><PropertyGroup><A>$([System.IO.File]::ReadAllText('prod/Calculator.cs'))</A></PropertyGroup></Project>", false)]
    [InlineData("<Project><PropertyGroup><A>$([MSBuild]::GetFileHash('prod/Calculator.cs'))</A></PropertyGroup></Project>", false)]
    [InlineData("<Project><UsingTask TaskName=\"Copy\" TaskFactory=\"RoslynCodeTaskFactory\" AssemblyFile=\"a.dll\" /></Project>", false)]
    public void ProjectsThatReadFilesWhileLoadingAreRefused(string content, bool accepted)
    {
        using var directory = new TemporaryDirectory();
        var root = directory.Directory.FullName;
        File.WriteAllText(Path.Combine(root, "Directory.Build.props"), content);
        var record = new BuildRecord(root, [new CompilerInputs("a.csproj", [], [])], [], [], [], []);

        Assert.Equal(accepted, InMemoryBuildGuard.CheckSteps(record, root) is null);
    }

    [Theory]
    [InlineData("WarningsAsErrors=CS0652;SYSLIB0011|MSBuildWarningsAsErrors=CS0652", "/warnaserror+:CS0652,SYSLIB0011", true)]
    [InlineData("MSBuildWarningsAsErrors=CS0652;CS0168|WarningsAsErrors=CS0652", "/warnaserror+:CS0652", false)]
    [InlineData("TreatWarningsAsErrors=true", "/warnaserror+", true)]
    [InlineData("TreatWarningsAsErrors=false", "/warnaserror-", true)]
    [InlineData("MSBuildTreatWarningsAsErrors=true", "/warnaserror-", false)]
    [InlineData("TreatWarningsAsErrors=true|MSBuildWarningsNotAsErrors=CS0652", "/warnaserror+ /warnaserror-:CS0652", true)]
    [InlineData("TreatWarningsAsErrors=true|MSBuildWarningsNotAsErrors=CS0168", "/warnaserror+ /warnaserror-:CS0652", false)]
    [InlineData("CscToolPath=tools", "", false)]
    [InlineData("Directory.Build.rsp=-nologo\n# -warnaserror", "", true)]
    [InlineData("Directory.Build.rsp=-nologo -warnaserror", "", false)]
    [InlineData("Directory.Build.rsp=/ERR:CS0652", "", false)]
    [InlineData("Directory.Build.rsp=@more.rsp", "", false)]
    public void WarningsThatOnlyMSBuildTreatsAsErrorsAreRefused(string settings, string arguments, bool accepted)
    {
        using var directory = new TemporaryDirectory();
        var root = directory.Directory.FullName;
        var values = settings.Split('|').Select(setting => setting.Split('=', 2)).ToDictionary(setting => setting[0], setting => setting[1]);
        if (values.TryGetValue("Directory.Build.rsp", out var options))
            File.WriteAllText(Path.Combine(root, "Directory.Build.rsp"), options);
        var record = new BuildRecord(root, [new CompilerInputs("a.csproj", arguments.Split(' '), [])], [], [], [values], []);

        Assert.Equal(accepted, InMemoryBuildGuard.CheckSettings(record, root) is null);
        Assert.NotNull(InMemoryBuildGuard.CheckSettings(record with { Settings = [] }, root));
    }

    [Theory]
    [InlineData("../prod/Calculator.cs", true)]
    [InlineData("/resource:../prod/Calculator.cs,Copy", true)]
    [InlineData("/additionalfile:../prod/Calculator.cs", true)]
    [InlineData("/reference:../prod/Calculator.dll", false)]
    public void SourcesOfAnotherCompileAreFound(string argument, bool shared)
    {
        var root = Path.GetTempPath();
        var record = new BuildRecord(root, [], [new CompilerInputs(Path.Combine(root, "test", "Test.csproj"), [argument], [])], [], [], []);

        Assert.Equal(shared, InMemoryBuildGuard.IsSharedSource(record, Path.Combine(root, "prod", "Calculator.cs")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ATestThatNeverEndsIsAResult(bool warm, bool copies)
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("Assert.Equal(5, Calculator.Wait());", """
            public static class Calculator
            {
                public static int Wait()
                {
                    var value = 3 + 2;
                    while (value is not 5)
                        System.Threading.Thread.Sleep(10);
                    return value;
                }
            }
            """);
        var log = new List<string>();

        var report = await fixture.RunInMemoryAsync(log.Add, warm, copies, TimeSpan.FromSeconds(60));

        var lines = string.Join('\n', log);
        Assert.True(report.Baseline.Outcome == Outcome.Passed, report.Baseline.Details);
        var mutant = Assert.Single(report.Mutants);
        Assert.True(mutant.Outcome == Outcome.TimedOut, $"{mutant.Outcome}\n{lines}");
        Assert.True(log.Contains($"In-memory build {mutant.Id}") || log.Contains($"Method copy {mutant.Id}"), lines);
        Assert.False(log.Any(line => line.StartsWith("In-memory build not used", StringComparison.Ordinal)), lines);
    }

    [Fact]
    public void PackagesReceiveTheMutant()
    {
        using var directory = new TemporaryDirectory();
        var root = directory.Directory.FullName;
        byte[] original = [1, 2, 3, 4], mutant = [5, 6];
        var assembly = Path.Combine(root, "a.dll");
        File.WriteAllBytes(assembly, original);
        var package = Path.Combine(root, "a.1.0.0.nupkg");
        using (var archive = ZipFile.Open(package, ZipArchiveMode.Create))
        {
            foreach (var (name, content) in new[] { ("lib/a.dll", original), ("a.nuspec", "text"u8.ToArray()) })
            {
                using var stream = archive.CreateEntry(name).Open();
                stream.Write(content);
            }
        }

        Assert.Equal([package], InMemoryBuildGuard.FindPackages(root, assembly));
        InMemoryBuildGuard.ReplaceInPackage(package, [(original, mutant)]);

        using var changed = ZipFile.OpenRead(package);
        byte[] Read(string name)
        {
            using var stream = changed.GetEntry(name)!.Open();
            using var content = new MemoryStream();
            stream.CopyTo(content);
            return content.ToArray();
        }
        Assert.Equal(["lib/a.dll", "a.nuspec"], changed.Entries.Select(entry => entry.FullName));
        Assert.Equal(mutant, Read("lib/a.dll"));
        Assert.Equal("text"u8.ToArray(), Read("a.nuspec"));
        Assert.Empty(InMemoryBuildGuard.FindPackages(root, assembly));
    }

    // Writes the process, the environment variable and the real minimum of the pool.
    private static string RecordPool(string path) =>
        "System.Threading.ThreadPool.GetMinThreads(out var workers, out _); " +
        $"System.IO.File.AppendAllText({JsonSerializer.Serialize(path)}, $\"{{System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name}}|" +
        $"{{System.Environment.GetEnvironmentVariable(\"{ThreadsVariable}\")}}|{{workers}}\\n\"); ";

    [Fact]
    public async Task AnExtraThreadReachesTheBaselineAndTheWarmProcess()
    {
        using var outside = OutsideTheTestBuild();
        using var runs = new TemporaryDirectory();
        var record = Path.Combine(runs.Directory.FullName, "pool.txt");
        using var fixture = new Fixture(RecordPool(record) + "Assert.Equal(5, Calculator.Tested());");
        var normal = await fixture.RunInMemoryAsync(_ => { }, copies: true);
        Assert.All(File.ReadAllLines(record), line => Assert.EndsWith($"||{Environment.ProcessorCount}", line));
        File.Delete(record);
        var log = new List<string>();

        var report = await fixture.RunInMemoryAsync(log.Add, copies: true, extraThread: true);

        Assert.True(report.Baseline.Outcome == Outcome.Passed, string.Join('\n', log));
        Assert.Equal(normal.Mutants.Select(Identity), report.Mutants.Select(Identity));
        var minimum = Environment.ProcessorCount + 1;
        var lines = File.ReadAllLines(record);
        Assert.Equal($"testhost|{minimum:X}|{minimum}", lines[0]);
        Assert.NotEmpty(lines[1..]);
        Assert.All(lines[1..], line => Assert.Equal($"{WarmHost}||{minimum}", line));
        Assert.Contains($"Test thread pool minimum: {minimum}", log);
        Assert.Equal(new TestThreads("extra", minimum), report.TestThreads);
        Assert.Null(normal.TestThreads);
    }

    [Fact]
    public async Task TestsThatFailWithAnExtraThreadRunWithoutIt()
    {
        using var outside = OutsideTheTestBuild();
        using var runs = new TemporaryDirectory();
        var record = Path.Combine(runs.Directory.FullName, "pool.txt");
        using var fixture = new Fixture(RecordPool(record) + "Assert.Equal(System.Environment.ProcessorCount, workers); Assert.Equal(5, Calculator.Tested());");
        var log = new List<string>();

        var report = await fixture.RunInMemoryAsync(log.Add, copies: true, extraThread: true);

        Assert.True(report.Baseline.Outcome == Outcome.Passed, string.Join('\n', log));
        Assert.Single(log, StartedOver);
        Assert.Equal(new TestThreads("default", Reason: "The baseline did not pass with an extra thread."), report.TestThreads);
        Assert.All(File.ReadAllLines(record)[1..], line => Assert.EndsWith($"||{Environment.ProcessorCount}", line));
    }

    [Theory]
    [InlineData("test.runsettings")]
    [InlineData("test/runtimeconfig.template.json")]
    public async Task AnExtraThreadLeavesTheProjectsOwnThreadPoolAlone(string file)
    {
        using var outside = OutsideTheTestBuild();
        using var runs = new TemporaryDirectory();
        var record = Path.Combine(runs.Directory.FullName, "pool.txt");
        using var fixture = new Fixture(RecordPool(record) + "Assert.Equal(5, Calculator.Tested());", additionalInputs: new Dictionary<string, string>
        {
            [file] = file.EndsWith("json", StringComparison.Ordinal)
                ? "{ \"configProperties\": { \"System.Threading.ThreadPool.MinThreads\": 9 } }"
                : $"<RunSettings><RunConfiguration><EnvironmentVariables><{ThreadsVariable}>9</{ThreadsVariable}></EnvironmentVariables></RunConfiguration></RunSettings>"
        });
        var log = new List<string>();

        var report = await fixture.RunInMemoryAsync(log.Add, copies: true, extraThread: true);

        Assert.True(report.Baseline.Outcome == Outcome.Passed, string.Join('\n', log));
        Assert.Contains(log, line => line.StartsWith("Test thread pool minimum unchanged. ", StringComparison.Ordinal) && line.EndsWith(" configures the thread pool.", StringComparison.Ordinal));
        Assert.Equal("default", report.TestThreads?.Used);
        // The warm process does not read run settings files, so this one only shows that Rmut keeps its hands off.
        var expected = file.EndsWith("json", StringComparison.Ordinal) ? 9 : Environment.ProcessorCount;
        Assert.All(File.ReadAllLines(record), line => Assert.EndsWith($"||{expected}", line));
    }

    private sealed partial class Fixture
    {
        public Task<RunReport> RunInMemoryAsync(Action<string> log, bool warm = false, bool copies = false, TimeSpan? timeout = null,
            bool extraThread = false, bool coverage = false) =>
            NativeRunner.RunAsync(options with { BuildMutantsInMemory = true, WarmTestHost = warm || copies, MethodCopies = copies, Coverage = coverage, ExtraTestThread = extraThread },
                timeout ?? TimeSpan.FromMinutes(2), log, default);

        public void WriteBytes(string relative, byte[] content) => File.WriteAllBytes(Path.Combine(root.FullName, relative), content);

        /// <summary>Builds a copy of the projects, and records the build in the copy.</summary>
        public async Task<Workspace> BuildAsync()
        {
            var workspace = new Workspace(root.FullName, default);
            var request = Path.Combine(workspace.Root, "record");
            await File.WriteAllTextAsync(request, workspace.Map(options.Project));
            var build = await DotnetProcess.RunAsync(workspace.Root, TimeSpan.FromMinutes(2), default, "build", workspace.Map(options.TestProject),
                "--disable-build-servers", "-property:ProvideCommandLineArgs=true", "-verbosity:diagnostic", "-consoleloggerparameters:Verbosity=minimal",
                // Naming the logger's type here would load an MSBuild assembly that only the SDK has.
                $"-logger:Rmut.Cli.{nameof(CompileInputsLogger)},{typeof(InMemoryBuild).Assembly.Location};{request}");
            Assert.True(build.ExitCode == 0, build.Diagnostics);
            return workspace;
        }
    }
}
