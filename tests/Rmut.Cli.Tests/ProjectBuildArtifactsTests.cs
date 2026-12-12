using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class ProjectBuildArtifactsTests
{
    [Fact]
    public void SeedVerificationRequiresChangedProductionBytesAndTheMatchingTestCopy()
    {
        var root = Directory.CreateTempSubdirectory("rmut-seed-");
        try
        {
            var prod = root.CreateSubdirectory("prod");
            var bin = prod.CreateSubdirectory("bin/Debug/net10.0");
            var test = root.CreateSubdirectory("test/bin/Debug/net10.0");
            var project = Path.Combine(prod.FullName, "Subject.csproj");
            var target = Path.Combine(bin.FullName, "Renamed.dll");
            var testTarget = Path.Combine(test.FullName, "Tests.dll");
            var copy = Path.Combine(test.FullName, "Renamed.dll");
            File.WriteAllText(target, "seed");
            File.Copy(target, copy);
            var assemblies = ProjectBuildArtifacts.SeedAssemblies(project, default);
            var digest = Assert.Single(assemblies).Value;
            Assert.True(assemblies.ContainsKey(target));
            Assert.False(ProjectBuildArtifacts.UpdatedDependency(target, testTarget, digest));
            File.WriteAllText(target, "edit");
            Assert.False(ProjectBuildArtifacts.UpdatedDependency(target, testTarget, digest));
            File.Delete(copy);
            Assert.False(ProjectBuildArtifacts.UpdatedDependency(target, testTarget, digest));
            File.Copy(target, copy);
            Assert.True(ProjectBuildArtifacts.UpdatedDependency(target, testTarget, digest));
            Assert.Throws<OperationCanceledException>(() =>
                ProjectBuildArtifacts.SeedAssemblies(project, new CancellationToken(canceled: true)));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
