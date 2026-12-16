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

    [Theory]
    [InlineData("tests", false, false)]
    [InlineData("tests", false, true)]
    [InlineData("app/tests", false, false)]
    [InlineData("tests", true, false)]
    public async Task ChangedTestsDoNotReuseOutcomesOrOverwriteRawCoverage(
        string folder, bool sharedSource, bool deferred)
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
            var test = FileAt($"input/{folder}/Test.csproj");
            var cases = FileAt($"input/{folder}/Cases.CS");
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
            foreach (var folderName in new[] { "host", "shared", "packs", "sdk/10/Sdks" })
                Directory.CreateDirectory(Path.Combine(dir.FullName, folderName));
            FileAt(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            var attribution = new CacheAttribution(Path.Combine(dir.FullName, "sdk/10/Sdks"), assets, tests);
            var path = Path.Combine(dir.FullName, "cache");
            async Task<OutcomeCache> Load(bool filter = true, bool overlap = false)
            {
                var cache = OutcomeCache.Open(new(path, manifest, TestChanges: filter),
                    root, project, test, "attributed")!;
                await cache.LoadAsync(root, build, testProject, Path.Combine(build, "App.csproj"), output,
                    tests, TimeSpan.FromSeconds(10), default, attribution,
                    deferredHashTiming: overlap ? (_, _) => { } : null,
                    productionSources: sharedSource ? [Path.Combine(build, "Cases.CS")] : []);
                return cache;
            }
            static MutantResult Finish(OutcomeCache cache, bool hit = false, bool publish = true)
            {
                var cached = cache.Find("edit");
                if (hit)
                    Assert.Equal(Outcome.NoCoverage, cached?.Outcome);
                else
                    Assert.Null(cached);
                var actual = cached ?? new RunResult(Outcome.NoCoverage);
                cache.Remember("edit", actual);
                return cache.Complete(new(new(Outcome.Passed), [new("edit", "app/Code.cs", 1, "x", "y",
                    actual.Outcome, "verified")]), default, publish).Mutants.Single();
            }

            // An unchanged run upgrades a legacy entry without losing the raw hit.
            Assert.Equal(Outcome.NoCoverage, Finish(await Load(filter: false)).Outcome);
            Assert.Equal(Outcome.NoCoverage, Finish(await Load(), hit: true).Outcome);
            File.WriteAllText(cases, "changed");
            var changed = await Load(overlap: deferred);
            if (sharedSource || folder != "tests")
            {
                Assert.Equal(Outcome.NoCoverage, Finish(changed).Outcome);
                return;
            }

            var before = File.ReadAllBytes(path);
            Assert.Equal(Outcome.Ignored, Finish(await Load(), publish: false).Outcome);
            using (new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                Assert.Equal(Outcome.Ignored, Finish(await Load()).Outcome);
            Assert.Equal(before, File.ReadAllBytes(path));
            var filtered = Finish(changed);
            Assert.Equal(Outcome.Ignored, filtered.Outcome);
            Assert.Equal("Removed by since filter", filtered.Details);
            Assert.Equal(Outcome.NoCoverage, filtered.RawOutcome);
            Assert.Equal("verified", filtered.RawDetails);
            Assert.Equal(Outcome.NoCoverage, Finish(await Load(), hit: true).Outcome);
            // The late writer has a valid snapshot but a stale cache generation.
            File.WriteAllText(cases, "older");
            var stale = await Load();
            File.WriteAllText(cases, "newer");
            Assert.Equal(Outcome.Ignored, Finish(await Load()).Outcome);
            var newest = File.ReadAllBytes(path);
            File.WriteAllText(cases, "older");
            Assert.Equal(Outcome.Ignored, Finish(stale).Outcome);
            Assert.Equal(newest, File.ReadAllBytes(path));
            File.WriteAllText(source, "production edit");
            File.WriteAllText(cases, "second edit");
            Assert.Equal(Outcome.NoCoverage, Finish(await Load()).Outcome);
            File.WriteAllText(test, "configuration edit");
            Assert.Equal(Outcome.NoCoverage, Finish(await Load()).Outcome);
        }
        finally { dir.Delete(true); }
    }
}
