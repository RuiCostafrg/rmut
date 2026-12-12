using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class TargetPathTests
{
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
