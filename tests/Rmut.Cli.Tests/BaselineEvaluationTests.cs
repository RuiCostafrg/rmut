using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class BaselineEvaluationTests
{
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
