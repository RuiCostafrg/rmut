using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class CachePrefixTests
{
    [Fact]
    public async Task ChangedWorkspaceRejectsWithoutPublishingAndMatchingPrefixStillChecksSdk()
    {
        var temp = Directory.CreateTempSubdirectory("rmut-prefix-");
        try
        {
            string FileAt(string relative, string data = "")
            {
                var path = Path.Combine(temp.FullName, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, data);
                return path;
            }
            var root = temp.CreateSubdirectory("input").FullName;
            var project = FileAt("input/Subject.csproj");
            var tests = FileAt("input/Tests.csproj");
            var source = FileAt("input/Subject.cs", "original");
            var manifest = FileAt("manifest.json", """{"complete":true,"externalInputs":[]}""");
            var cachePath = Path.Combine(temp.FullName, "cache");
            var dotnet = FileAt(OperatingSystem.IsWindows() ? "sdk/dotnet.exe" : "sdk/dotnet");
            foreach (var name in new[] { "host", "shared", "packs" }) temp.CreateSubdirectory("sdk/" + name);
            var sdk = temp.CreateSubdirectory("sdk/sdk/10/Sdks").FullName;
            var nested = FileAt("sdk/sdk/10/Sdks/Example/targets/build.targets", "original");
            FileAt("sdk/sdk/10/Compiler.dll", "compiler");
            FileAt("sdk/sdk/10/z/ü.cs", "unicode");
            var assets = FileAt("input/obj/assets.json", """
                {"project":{"restore":{"projectPath":"Tests.csproj"}},"packageFolders":{},
                 "libraries":{"Subject":{"type":"project","path":"Subject.csproj"}},
                 "targets":{"net10.0":{"Subject":{"compile":{"a":{}},"runtime":{"a":{}}}}}}
                """.Replace("\"Tests.csproj\"", System.Text.Json.JsonSerializer.Serialize(tests)));
            var target = FileAt("input/bin/Tests.dll");
            var production = FileAt("input/bin/Subject.dll");
            var evaluation = new CompilerReplay.Evaluation(new("", "", "", "", []), sdk, assets, target, production);
            async Task<OutcomeCache> Load(params string[] changes)
            {
                var cache = OutcomeCache.Open(new(cachePath, manifest), root, project, tests, "trial")!;
                using var snapshot = new Workspace(root, default);
                await cache.LoadAsync(snapshot.Root, root, tests, project, target, TimeSpan.FromSeconds(5),
                    default, evaluation, rejectChangedInputs: true, auditChanges: changes.ToHashSet());
                return cache;
            }

            var clone = evaluation with { Discovery = evaluation.Discovery with { Sources = new string[0] } };
            Assert.True(EvaluationSession.SameEvaluation(evaluation, clone));
            Assert.False(EvaluationSession.SameEvaluation(evaluation, clone with { Test = production }));
            Assert.False(EvaluationSession.SameEvaluation(evaluation, clone with
                { Discovery = clone.Discovery with { Sources = ["new.cs"] } }));

            var seed = await Load();
            var report = new RunReport(new(Outcome.Passed), []);
            seed.ProjectInventory = new string('A', 64);
            var selected = new SourceFile("Subject.cs", "original", true);
            var unselected = new SourceFile("Other.cs", "same", false);
            seed.MessageShape(selected, "shape");
            seed.RememberCompilation("successful");
            seed.RememberCompilation("project repair");
            const string errors = "/tmp/example/Other.cs(1,2): error CS0161: return [/tmp/a.csproj]\n" +
                "/tmp/example/Other.cs(1,2): error CS0177: out";
            seed.RememberRejection("bad", unselected, new(Outcome.BuildFailed, errors));
            seed.RememberRejection("foreign", selected, new(Outcome.BuildFailed, errors));
            seed.RememberRejection("timeout", unselected, new(Outcome.TimedOut, errors));
            seed.Remember("edit", new(Outcome.Passed));
            seed.Save(report, default);
            var bytes = File.ReadAllBytes(cachePath);
            Assert.Equal(Outcome.Passed, (await Load()).Find("edit")?.Outcome);
            File.WriteAllText(source, "edited");
            var audit = await Load("Subject.cs");
            Assert.True(audit.AuditInputsMatched);
            Assert.False(audit.IndependentLoad().AuditInputsMatched);
            Assert.False(audit.InputsVerified);
            Assert.Null(audit.Find("edit"));
            Assert.Null(audit.ReuseCompilation(unselected, "successful", true, false, true));
            audit.MessageShape(selected, "wrong");
            Assert.Null(audit.ReuseCompilation(unselected, "successful", true, false, true));
            audit.MessageShape(selected, "shape");
            Assert.Null(audit.ReuseCompilation(selected, "successful", true, false, true));
            Assert.Null(audit.ReuseCompilation(unselected, "successful", false, false, true));
            Assert.Null(audit.ReuseCompilation(unselected, "successful", true, true, true));
            Assert.Null(audit.ReuseCompilation(unselected, "successful", true, true, true, true));
            Assert.Null(audit.ReuseCompilation(unselected, "repair", true, true, true));
            Assert.Null(audit.ReuseCompilation(selected, "repair", true, true, true, true));
            Assert.Null(audit.ReuseCompilation(unselected, "repair", false, true, true, true));
            Assert.Null(audit.ReuseCompilation(unselected, "repair", true, false, true, true));
            Assert.Equal(Outcome.Passed, audit.ReuseCompilation(unselected, "repair", true, true, true, true)?.Outcome);
            Assert.Null(audit.ReuseCompilation(unselected, "missing", true, false, true));
            Assert.Equal(Outcome.Passed, audit.ReuseCompilation(unselected, "successful", true, false, true)?.Outcome);
            foreach (var key in new[] { "foreign", "timeout" })
                Assert.Null(audit.ReuseCompilation(unselected, key, true, false, true));
            Assert.Null(audit.ReuseCompilation(unselected, "bad", true, false, false));
            Assert.Null(audit.ReuseCompilation(unselected, "bad", true, true, true));
            var rejection = audit.ReuseCompilation(unselected, "bad", true, false, true);
            Assert.NotNull(rejection);
            Assert.Equal(Outcome.BuildFailed, rejection.Outcome);
            Assert.Equal("CS0161,CS0177", NativeRunner.BuildEvidence(rejection, false));
            Assert.DoesNotContain("/tmp", rejection.Details!);
            Assert.True(audit.ReusedOutcomesStillValid(default, parallelDependencies: false));
            var passes = audit.ParallelDependencyPasses;
            Assert.True(audit.ReusedOutcomesStillValid(default, parallelDependencies: true));
            Assert.Equal(passes + 1, audit.ParallelDependencyPasses);
            File.WriteAllText(nested, "modified");
            Assert.False(audit.ReusedOutcomesStillValid(default, parallelDependencies: true));
            File.WriteAllText(nested, "original");
            Assert.True(audit.ReusedOutcomesStillValid(default, parallelDependencies: true));
            File.WriteAllText(dotnet, "other SDK");
            Assert.False(audit.ReusedOutcomesStillValid(default, parallelDependencies: true));
            File.Delete(dotnet);
            Assert.False(audit.ReusedOutcomesStillValid(default, parallelDependencies: true));
            File.WriteAllText(dotnet, "");
            Assert.True(audit.ReusedOutcomesStillValid(default, parallelDependencies: true));
            File.WriteAllText(source, "second edit");
            Assert.False(audit.ReusedOutcomesStillValid(default));
            File.WriteAllText(source, "edited");
            Assert.False((await Load("Other.cs")).AuditInputsMatched);
            File.WriteAllText(tests, "other change");
            Assert.False((await Load("Subject.cs")).AuditInputsMatched);
            File.WriteAllText(tests, "");
            File.WriteAllText(dotnet, "changed SDK");
            Assert.False((await Load("Subject.cs")).AuditInputsMatched);
            File.WriteAllText(source, "original");
            Assert.False(audit.ReusedOutcomesStillValid(default));
            var dependency = await Load();
            Assert.True(dependency.SnapshotInvalidated);
            Assert.False(dependency.RejectedBeforeDependencies);
            Assert.Null(dependency.Find("edit"));
            File.Delete(dotnet);
            File.WriteAllText(source, "changed");
            var changed = await Load();
            Assert.Equal(seed.ProjectInventory, changed.SeedInventory);
            Assert.True(changed.RejectedBeforeDependencies);
            Assert.False(changed.InputsVerified);
            Assert.Null(changed.Find("edit"));
            changed.Remember("edit", new(Outcome.TestFailed));
            changed.Save(report, default);
            Assert.Equal(bytes, File.ReadAllBytes(cachePath));
        }
        finally
        {
            temp.Delete(true);
        }
    }
}
