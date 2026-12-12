using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class CompilerClientTests
{
    [Fact]
    public async Task ReopensReplacedWorkspaceAndKeepsDiagnosticsSeparate()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var directory = Directory.CreateTempSubdirectory("rmut-client-test-").FullName;
        try
        {
            var timeout = TimeSpan.FromMinutes(2);
            await using var server = await CompilerServer.TryCreateAsync(directory, timeout, CancellationToken.None);
            Assert.NotNull(server);
            string[] arguments = ["/nologo", "/target:library", "/out:Example.dll", "/nostdlib",
                "/reference:" + typeof(object).Assembly.Location, "Example.cs"];
            foreach (var body in new[] { "return 1;", "", "return 2;" })
            {
                Directory.Delete(directory, recursive: true);
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, "Example.cs"), $"public class Example {{ public int Value() {{ {body} }} }}");
                var result = await server.ClassifyAsync(directory, timeout, CancellationToken.None, arguments,
                    rejectFrameworkTypeConflicts: body.Length == 0);
                Assert.Equal(body.Length == 0 ? 1 : 0, result.ExitCode);
                Assert.Equal(body.Length != 0, File.Exists(Path.Combine(directory, "Example.dll")));
                if (body.Length == 0)
                    Assert.Contains("CS0161", result.Diagnostics);
                else
                    Assert.DoesNotContain("CS0161", result.Diagnostics);
            }
            Assert.Equal(3, server.ClientResponses);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
