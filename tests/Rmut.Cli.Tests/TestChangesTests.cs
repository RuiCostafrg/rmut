using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class TestChangesTests
{
    [Fact]
    public void RequiresAttributedCache()
    {
        string[] basic = ["run", "--project", "app.csproj", "--test-project", "tests.csproj",
            "--since-filter", "test-changes"];
        Assert.False(RunOptions.TryParse(basic, out _));
        string[] cached = [.. basic, "--cache-inputs", "inputs.json", "--outcome-cache", "results"];
        Assert.False(RunOptions.TryParse(cached, out _));
        Assert.True(RunOptions.TryParse([.. cached, "--operators", "all", "--coverage", "attributed",
            "--execution", "switched", "--switched-test-assembly", "test.dll", "--mutate-file", "Code.cs"], out var options));
        Assert.True(options!.OutcomeCache!.TestChanges);
    }

    [Fact]
    public void OnlyPreviouslyUncoveredEditsAreFiltered()
    {
        var mutant = new MutantResult("edit", "Code.cs", 1, "true", "false", Outcome.NoCoverage, "verified");
        var report = new RunReport(new(Outcome.Passed), [mutant]);
        foreach (var prior in new Dictionary<string, Outcome>[] {
            new() { ["other"] = Outcome.NoCoverage }, new() { ["edit"] = Outcome.Passed }, new() })
            Assert.Equal(mutant, OutcomeCache.FilterTestChanges(report, prior).Mutants.Single());
        var baseline = new Dictionary<string, Outcome> { ["edit"] = Outcome.NoCoverage };
        foreach (var result in new[] { Outcome.Survived, Outcome.Killed, Outcome.BuildFailed })
        {
            var changed = report with { Mutants = [mutant with { Outcome = result }] };
            Assert.Equal(result, OutcomeCache.FilterTestChanges(changed, baseline).Mutants.Single().Outcome);
        }
    }

    [Fact]
    public async Task ChangedTestsDoNotReuseOutcomesOrOverwriteRawCoverage()
    {
        var dir = Directory.CreateTempSubdirectory("rmut-since-");
        try
        {
            string FileAt(string relative, string content = "")
            {
                var path = Path.Combine(dir.FullName, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content);
                return path;
            }
            var project = FileAt("input/app/App.csproj");
            var test = FileAt("input/tests/Test.csproj");
            var cases = FileAt("input/tests/Cases.cs");
            var source = FileAt("input/app/Code.cs");
            var manifest = FileAt("manifest.json", """{"complete":true,"externalInputs":[]}""");
            var root = Path.Combine(dir.FullName, "input");
            var output = FileAt("build/App.dll");
            var tests = FileAt("build/Tests.dll");
            var build = Path.GetDirectoryName(output)!;
            FileAt("build/App.csproj");
            var testProject = FileAt("build/Test.csproj");
            var assets = FileAt("build/assets.json", System.Text.Json.JsonSerializer.Serialize(new {
                project = new { restore = new { projectPath = testProject } }, packageFolders = new {},
                libraries = new { App = new { type = "project", path = "App.csproj" } },
                targets = new { net10 = new { App = new { compile = new { dll = new {} }, runtime = new { dll = new {} } } } }
            }));
            foreach (var path in new[] { "host", "shared", "packs", "sdk/10/Sdks" })
                Directory.CreateDirectory(Path.Combine(dir.FullName, path));
            FileAt(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            var attribution = new CacheAttribution(Path.Combine(dir.FullName, "sdk/10/Sdks"), assets, tests);
            async Task<MutantResult> Run(bool hit = false)
            {
                var cache = OutcomeCache.Open(new(Path.Combine(dir.FullName, "cache"), manifest, TestChanges: true),
                    root, project, test, "attributed")!;
                await cache.LoadAsync(root, build, testProject, Path.Combine(build, "App.csproj"), output,
                    tests, TimeSpan.FromSeconds(10), default, attribution);
                Assert.Equal(hit, cache.Find("edit") is not null);
                cache.Remember("edit", new(Outcome.NoCoverage));
                return cache.Save(new(new(Outcome.Passed), [new("edit", "app/Code.cs", 1, "x", "y",
                    Outcome.NoCoverage, "verified")]), default).Mutants.Single();
            }
            Assert.Equal(Outcome.NoCoverage, (await Run()).Outcome);
            File.WriteAllText(cases, "changed");
            var filtered = await Run();
            Assert.Equal(Outcome.Ignored, filtered.Outcome);
            Assert.Equal("Removed by since filter", filtered.Details);
            Assert.Equal(Outcome.NoCoverage, filtered.RawOutcome);
            Assert.Equal("verified", filtered.RawDetails);
            Assert.Equal(Outcome.NoCoverage, (await Run(hit: true)).Outcome);
            File.WriteAllText(source, "production edit");
            File.WriteAllText(cases, "second edit");
            Assert.Equal(Outcome.NoCoverage, (await Run()).Outcome);
            File.WriteAllText(test, "configuration edit");
            Assert.Equal(Outcome.NoCoverage, (await Run()).Outcome);
        }
        finally { dir.Delete(true); }
    }
}
