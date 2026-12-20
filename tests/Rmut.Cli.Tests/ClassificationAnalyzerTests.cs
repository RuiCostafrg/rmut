using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class ClassificationAnalyzerTests
{
    [Fact]
    public async Task PrivateBaselineRejectsMissingDuplicateOrUnverifiedOmissions()
    {
        var root = Directory.CreateTempSubdirectory("rmut-private-analyzer-");
        try
        {
            var project = Path.Combine(root.FullName, "App.csproj");
            File.WriteAllText(project, "<Project />");
            using var capture = CompilerReplay.CaptureFreshBuild(project,
                Path.Combine(root.FullName, "Tests.csproj"), trimWarnings: true);
            var plan = capture.CaptureArguments.Single(arg => arg.StartsWith("-p:RmutCapturePath=")).Split('=', 2)[1];
            var binary = Path.Combine(root.FullName, "SonarAnalyzer.CSharp.dll");
            File.WriteAllText(binary, "different binary");
            File.WriteAllLines(plan, ["/warnaserror-"]);
            await using var server = new CompilerServer(Path.Combine(root.FullName, "sdk", "Roslyn", "bincore", "VBCSCompiler.dll"));
            Assert.False(capture.VerifyWarningPlans(server));
            File.WriteAllLines(plan + ".omitted", [binary, binary]);
            Assert.False(capture.VerifyWarningPlans(server));
            File.WriteAllLines(plan + ".omitted", [binary]);
            Assert.False(capture.VerifyWarningPlans(server));
            Assert.Equal(new[] { "/warnaserror-" }, File.ReadAllLines(plan));
        }
        finally
        {
            root.Delete(true);
        }
    }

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
            // An unknown analyzer beside the verified candidate must retain the entire plan.
            foreach (var name in new[] { "xunit.analyzers.dll", "xunit.analyzers.fixes.dll" })
            {
                File.WriteAllText(Path.Combine(root.FullName, name), "different binary");
                string[] expanded = ["/analyzer:" + name, .. args];
                Assert.Same(expanded, ClassificationAnalyzers.SelectDownstream(root.FullName, expanded, IsSdk));
            }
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
