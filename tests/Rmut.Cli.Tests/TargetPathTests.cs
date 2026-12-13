using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class TargetPathTests
{
    [Theory]
    [InlineData("Directory.Build.props")]
    [InlineData("Directory.Build.targets")]
    [InlineData("Directory.Build.rsp")]
    public void AncestorConfigurationDisablesDiscoveryInjection(string file)
    {
        var root = Directory.CreateTempSubdirectory("rmut-ancestor-");
        try
        {
            var workspace = root.CreateSubdirectory("nested/workspace");
            File.WriteAllText(Path.Combine(root.FullName, file), "<Project />");
            Assert.True(ProjectDiscovery.HasAncestorConfiguration(workspace.FullName, CancellationToken.None));
            Assert.Throws<OperationCanceledException>(() =>
                ProjectDiscovery.HasAncestorConfiguration(workspace.FullName, new CancellationToken(true)));
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public void CleanCaptureRequiresCompleteAuthoredSourcesAndBothLocalOutputs()
    {
        var root = Directory.CreateTempSubdirectory("rmut-capture-");
        try
        {
            string Touch(string relative)
            {
                var file = Path.Combine(root.FullName, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "");
                return file;
            }
            var project = Touch("prod/Subject.csproj");
            var tests = Touch("test/Tests.csproj");
            var target = Touch("prod/bin/Subject.dll");
            var testTarget = Touch("test/bin/Tests.dll");
            var source = Touch("prod/Subject.cs");
            var generated = Touch("prod/obj/Generated.cs");
            var other = Touch("test/Outside.cs");
            var lines = new[] { target, generated, source };
            Assert.Throws<OperationCanceledException>(() =>
                ProjectDiscovery.Validate(project, tests, lines, testTarget, new CancellationToken(true)));
            var result = ProjectDiscovery.Validate(project, tests, lines, testTarget);
            Assert.NotNull(result);
            Assert.Equal(new[] { source }, result.Value.Sources);
            var alternateSource = Path.ChangeExtension(source, ".CS");
            var alternateTarget = Path.ChangeExtension(testTarget, ".DLL");
            Assert.Equal(OperatingSystem.IsWindows(),
                result.Value.Sources.Contains(alternateSource, ProjectDiscovery.PathComparer));
            Assert.Equal(OperatingSystem.IsWindows(),
                ProjectDiscovery.PathComparer.Equals(result.Value.Test, alternateTarget));
            Assert.Equal(OperatingSystem.IsWindows(), ProjectDiscovery.Validate(project, tests,
                [target, generated, alternateSource], alternateTarget).HasValue);
            Assert.Null(ProjectDiscovery.Validate(project, tests, [.. lines, alternateSource], testTarget));
            Assert.Null(ProjectDiscovery.Validate(project, tests, [.. lines, other], testTarget));
            Assert.Null(ProjectDiscovery.Validate(project, tests, [.. lines, target], testTarget));
            Assert.Null(ProjectDiscovery.Validate(project, tests, lines, target));
            Touch("prod/New.cs");
            Assert.Null(ProjectDiscovery.Validate(project, tests, lines, testTarget));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MissingQueryDirectoryAllowsFallbackButCancellationPropagates()
    {
        var root = Directory.CreateTempSubdirectory("rmut-target-");
        try
        {
            var project = Path.Combine(root.FullName, "Example.csproj");
            File.WriteAllText(project, "<Project />");
            var messages = new List<string>();
            await using var session = new EvaluationSession(new RunOptions(project, project, null),
                TimeSpan.FromSeconds(30), CancellationToken.None, messages.Add);

            // A missing working directory fails at process startup, before MSBuild runs.
            var missing = Path.Combine(root.FullName, "removed", "Tests.csproj");
            Assert.Null(await session.QueryTargetPathAsync(missing, null, CancellationToken.None));
            Assert.Contains(messages, message => message.StartsWith("Optional MSBuild target lookup unavailable"));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                session.QueryTargetPathAsync(missing, null, new CancellationToken(canceled: true)));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
