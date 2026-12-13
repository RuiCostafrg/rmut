using System.Text;
using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class AttributedBuildTests
{
    [Fact]
    public void ReuseWithAssemblyRequiresAttributionAndExcludesExternalSeeds()
    {
        string[] basic = ["run", "--project", "P.csproj", "--test-project", "T.csproj",
            "--execution", "switched", "--switched-project-build", "reuse-baseline",
            "--switched-test-assembly", "bin/Tests.dll", "--operators", "all", "--mutate-file", "Code.cs"];
        Assert.False(RunOptions.TryParse(basic, out _));
        string[] attributed = [.. basic, "--coverage", "attributed"];
        Assert.True(RunOptions.TryParse(attributed, out var options));
        Assert.True(options.ReuseProjectBuild && options.AttributeCoverage);
        Assert.False(RunOptions.TryParse([.. attributed, "--project-build-artifacts", "seed",
            "--outcome-cache", "outcomes.bin", "--cache-inputs", "cache-inputs.json"], out _));
    }

    [Fact]
    public async Task ReuseRequiresCurrentSelectorMatchingDependencyAndStableTestReference()
    {
        var root = Directory.CreateTempSubdirectory("rmut-attribution-");
        try
        {
            var production = Path.Combine(root.FullName, "Subject.dll");
            var project = Path.Combine(root.FullName, "Tests.csproj");
            var bin = root.CreateSubdirectory("bin/Debug/net10.0");
            var obj = root.CreateSubdirectory("obj/Debug/net10.0");
            var copy = Path.Combine(bin.FullName, "Subject.dll");
            var tests = Path.Combine(bin.FullName, "Tests.dll");
            File.WriteAllText(tests, "tests");
            Assert.Null(await AttributedCoverage.TestBuild.CaptureAsync(project, tests, default));
            var intermediate = Path.Combine(obj.FullName, "Tests.dll");
            var reference = Path.Combine(obj.CreateSubdirectory("ref").FullName, "Tests.dll");
            File.Copy(tests, intermediate);
            File.WriteAllText(reference, "api");
            var build = await AttributedCoverage.TestBuild.CaptureAsync(project, tests, default);
            Assert.NotNull(build);
            Task<bool> Verify() => build.VerifyAsync(production, "selector", default);
            Assert.False(await Verify());
            File.WriteAllBytes(production, Encoding.Unicode.GetBytes("stale"));
            File.Copy(production, copy);
            Assert.False(await Verify());
            File.WriteAllBytes(production, Encoding.Unicode.GetBytes("selector"));
            Assert.False(await Verify());
            File.Copy(production, copy, true);
            Assert.True(await Verify());
            File.WriteAllText(tests, "different");
            Assert.False(await Verify());
            File.Copy(tests, intermediate, true);
            Assert.True(await Verify());
            File.WriteAllText(reference, "different api");
            Assert.False(await Verify());
            File.WriteAllText(reference, "api");
            File.Delete(copy);
            Assert.False(await Verify());
        }
        finally
        {
            root.Delete(true);
        }
    }
}
