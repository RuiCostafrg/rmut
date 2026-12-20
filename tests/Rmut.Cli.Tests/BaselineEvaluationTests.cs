using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class BaselineEvaluationTests
{
    [Fact]
    public void BuildProfileExcludesNestedTargetsAndProjectMessages()
    {
        var rows = EvaluationSession.BaselineTasks("""
            Target Performance Summary:
              2000 ms  Csc  2 calls
            Task Performance Summary:
              5000 ms  MSBuild  12 calls
               314 ms  RestoreTask  1 calls
              1000 ms  Csc  2 calls
                99 ms  Copy  0 calls

              9999 ms  Csc  2 calls
            """);
        Assert.Equal(["Baseline task RestoreTask: 1 calls, 314 ms.", "Baseline task Csc: 2 calls, 1000 ms."], rows);
    }

    [Fact]
    public async Task SwitchedReplayPublishesOnlyWhenTheProductionReferenceIsUnchanged()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("rmut-switched-replay-");
        try
        {
            var timeout = TimeSpan.FromMinutes(2);
            await using var server = await CompilerServer.TryCreateAsync(root.FullName, timeout, default);
            Assert.NotNull(server);
            string PathFor(string name) => Path.Combine(root.FullName, name);
            string[] arguments = ["/nologo", "/target:library", "/out:Example.dll", "/refout:Api.dll",
                "/deterministic+", "/debug:portable", "/nostdlib", "/reference:" + typeof(object).Assembly.Location,
                "Example.cs"];
            void Write(string member) => File.WriteAllText(PathFor("Example.cs"), $"public class Example {{ {member} }}");
            Write("public int Value() => 1;");
            var build = await server.ReplayAsync(root.FullName, timeout, default, arguments);
            Assert.Equal(0, build.ExitCode);
            var baseline = File.ReadAllBytes(PathFor("Api.dll"));
            var original = File.ReadAllBytes(PathFor("Example.dll"));
            Task<string?> Replay() => CompilerReplay.ReplayProductionAsync(server, root.FullName, arguments,
                PathFor("Example.dll"), PathFor("Api.dll"), baseline, PathFor("Production.dll"),
                PathFor("TestCopy.dll"), timeout, default);

            Write("public int Value() => 2;");
            Assert.Null(await Replay());
            var switched = File.ReadAllBytes(PathFor("Example.dll"));
            Assert.NotEqual(original, switched);
            foreach (var name in new[] { "Production", "TestCopy" })
            {
                Assert.Equal(switched, File.ReadAllBytes(PathFor(name + ".dll")));
                Assert.Equal(File.ReadAllBytes(PathFor("Example.pdb")), File.ReadAllBytes(PathFor(name + ".pdb")));
            }
            foreach (var invalid in new[] { "public long Value() => 3;", "public int Value() {}" })
            {
                Write(invalid);
                Assert.NotNull(await Replay());
                Assert.Equal(switched, File.ReadAllBytes(PathFor("TestCopy.dll")));
                Assert.Equal(switched, File.ReadAllBytes(PathFor("Production.dll")));
            }
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public void CaptureRequiresMatchingSdkAssetsAndProjectOutputs()
    {
        var root = Directory.CreateTempSubdirectory("rmut-evaluation-");
        try
        {
            string Create(string name)
            {
                var path = Path.Combine(root.FullName, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "");
                return path;
            }

            var project = Create("source/Subject.csproj");
            var tests = Create("tests/Suite.csproj");
            var sdk = root.CreateSubdirectory("sdk").FullName;
            var sdks = Directory.CreateDirectory(Path.Combine(sdk, "Sdks")).FullName;
            var assets = Create("tests/obj/project.assets.json");
            var target = Create("tests/bin/net10.0/Suite.dll");
            var output = Create("source/bin/net10.0/Subject.dll");
            var discovery = new CompilerReplay.Discovery("Subject.dll", sdk, "", "", []);
            CompilerReplay.Evaluation? Read(string[] values, params string[] outputs) =>
                CompilerReplay.Evaluation.Validate(discovery, project, tests, values, outputs);

            string[] properties = [sdks, assets, target];
            Assert.Equal(output, Read(properties, output)?.Production);
            Assert.Null(Read(properties, output, output));
            Assert.Null(Read(properties, Create("source/bin/net10.0/Other.dll")));
            Assert.Null(Read(properties, Create("tests/bin/net10.0/Subject.dll")));
            Assert.Null(Read([sdk, assets, target], output));
            Assert.Null(Read([sdks, Create("source/obj/project.assets.json"), target], output));
            Assert.Null(Read([sdks, assets, output], output));
            Assert.Null(Read([sdks, assets], output));
            File.Delete(target);
            Assert.Null(Read(properties, output));
        }
        finally
        {
            root.Delete(true);
        }
    }
}
