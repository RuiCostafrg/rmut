using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class ClassificationAnalyzerTests
{
    [Fact]
    public void OnlyVerifiedWarningAnalyzerCanBeOmitted()
    {
        var root = Directory.CreateTempSubdirectory("rmut-analyzers-");
        try
        {
            var config = Path.Combine(root.FullName, ".editorconfig");
            File.WriteAllText(config, "[*.cs]\ndotnet_diagnostic.S3993.severity = warning");
            const string sonar = "/analyzer:SonarAnalyzer.CSharp.dll";
            const string sdk = "/analyzer:Generator.dll";
            string[] args = [sdk, sonar, "/analyzerconfig:.editorconfig", "/warnaserror-", "/warnaserror+:NU1605,SYSLIB0011"];
            bool IsSdk(string path) => Path.GetFileName(path) == "Generator.dll";
            string[] Select(string[] input) => ClassificationAnalyzers.Select(root.FullName, input, IsSdk, _ => true);
            Assert.Equal(args.Where(a => a != sonar), Select(args));
            File.WriteAllText(Path.Combine(root.FullName, "SonarAnalyzer.CSharp.dll"), "different binary");
            Assert.Same(args, ClassificationAnalyzers.Select(root.FullName, args, IsSdk));
            foreach (var extra in new[] { "/warnaserror", "-warnaserror+", "/warnaserror+:S3993",
                "/ruleset:x", "@options.rsp", "/analyzer:Other.dll", "/a:Other.dll", sonar,
                "/additionalfile:settings", "/analyzerconfig:missing" })
            {
                string[] expanded = [.. args, extra];
                Assert.Same(expanded, Select(expanded));
            }
            File.WriteAllText(config, "[*.cs]\ndotnet_diagnostic.S3993.severity = ERROR");
            Assert.Same(args, Select(args));
        }
        finally
        {
            root.Delete(true);
        }
    }
}
