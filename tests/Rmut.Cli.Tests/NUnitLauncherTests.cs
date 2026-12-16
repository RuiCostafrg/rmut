using System.Xml.Linq;
using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class NUnitLauncherTests
{
    [Fact]
    public void PreparedCopiesAreIsolatedAndConsumedOnlyOnce()
    {
        var root = Directory.CreateTempSubdirectory("rmut-queue-");
        try
        {
            using var queue = new NUnitWorkspaceQueue();
            var output = Directory.CreateDirectory(Path.Combine(root.FullName, "bin"));
            var file = Path.Combine(output.FullName, "input");
            File.WriteAllText(file, "unchanged");
            queue.Prepare(root.FullName, new CancellationToken(true));
            Assert.Null(queue.Take(root.FullName));
            queue.Prepare(root.FullName, default);
            Assert.Null(queue.Take(output.FullName));
            using var active = Assert.IsType<Workspace>(queue.Take(root.FullName));
            Assert.Null(queue.Take(root.FullName));
            File.WriteAllText(active.Map(file), "changed by a test");
            queue.Prepare(root.FullName, default);
            using var next = Assert.IsType<Workspace>(queue.Take(root.FullName));
            Assert.NotEqual(active.Root, next.Root);
            Assert.Equal("unchanged", File.ReadAllText(next.Map(file)));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("Tests.dll")]
    [InlineData("Tests.deps.json")]
    [InlineData("Tests.runtimeconfig.json")]
    [InlineData("nunit.framework.dll")]
    public async Task OriginalControlRequiresUnchangedTestInputs(string changed)
    {
        var root = Directory.CreateTempSubdirectory("rmut-inventory-");
        try
        {
            var target = Path.Combine(root.FullName, "Tests.dll");
            foreach (var name in new[] { "Tests.dll", "Tests.deps.json", "Tests.runtimeconfig.json", "nunit.framework.dll" })
                File.WriteAllText(Path.Combine(root.FullName, name), name);
            var before = await NUnitLauncher.TestFingerprintAsync(target, default);
            Assert.NotNull(before);
            Assert.Equal(before, await NUnitLauncher.TestFingerprintAsync(target, default));
            var path = Path.Combine(root.FullName, changed);
            File.WriteAllText(path, "changed");
            Assert.NotEqual(before, await NUnitLauncher.TestFingerprintAsync(target, default));
            File.Delete(path);
            Assert.Null(await NUnitLauncher.TestFingerprintAsync(target, default));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                NUnitLauncher.TestFingerprintAsync(target, new CancellationToken(true)));
        }
        finally
        {
            root.Delete(true);
        }
    }

    private static readonly ExecutedTest[] Control =
    [
        new(Guid.NewGuid(), "Adds(3,4)", null, "Sample.Math.Adds(3,4)"),
        new(Guid.NewGuid(), "Adds(4,3)", null, "Sample.Math.Adds(4,3)")
    ];

    private const string FailedSuite = """
        <test-suite type="Assembly" result="Failed" site="Child" total="2" passed="1" failed="1">
          <test-case fullname="Sample.Math.Adds(4,3)" result="Passed" />
          <test-case fullname="Sample.Math.Adds(3,4)" result="Failed"><failure><message>wrong sum</message></failure></test-case>
        </test-suite>
        """;

    [Theory]
    [InlineData("<NUnit><NumberOfTestWorkers>0</NumberOfTestWorkers></NUnit>")]
    [InlineData("<TestRunParameters><Parameter name='mode' value='enabled'/></TestRunParameters>")]
    [InlineData("<DataCollectionRunSettings/>")]
    public void RejectsAdapterOverridesEvenWithMatchingTestNames(string section)
    {
        Assert.False(NUnitLauncher.SupportsSettings(XElement.Parse(
            $"<RunSettings><RunConfiguration/>{section}</RunSettings>")));
    }

    [Fact]
    public void RequiresOneUnfilteredControlWithoutEnvironmentOverrides()
    {
        const string marker = "TestRequestSender.StartTestRun: Sending test run with message: ";
        static string Message(string configuration, string? filter = null) => marker + System.Text.Json.JsonSerializer.Serialize(new
        {
            MessageType = "TestExecution.StartWithSources",
            Payload = new
            {
                TestExecutionContext = new { TestCaseFilter = filter },
                RunSettings = $"<RunSettings><RunConfiguration>{configuration}</RunConfiguration></RunSettings>"
            }
        });
        var trace = Path.GetTempFileName();
        try
        {
            var control = Message("<TargetFrameworkVersion>.NETCoreApp,Version=v10.0</TargetFrameworkVersion>");
            Assert.True(NUnitLauncher.SupportsSettings(XElement.Parse(
                $"<RunSettings><RunConfiguration><TargetPlatform>{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}</TargetPlatform></RunConfiguration></RunSettings>")));
            File.WriteAllText(trace, control);
            Assert.True(NUnitLauncher.HasDefaultSettings(trace));
            foreach (var invalid in new[] { "", marker + "{", control + "\n" + control, Message("", "Category=unit"),
                Message("<TargetPlatform>Unknown</TargetPlatform>"),
                Message("<EnvironmentVariables><FLAG>true</FLAG></EnvironmentVariables>") })
            {
                File.WriteAllText(trace, invalid);
                Assert.False(NUnitLauncher.HasDefaultSettings(trace));
            }
        }
        finally
        {
            File.Delete(trace);
        }
    }

    [Fact]
    public void RequiresEveryProjectCaseIncludingParameters()
    {
        var result = NUnitLauncher.Validate(XElement.Parse(FailedSuite), Control);
        Assert.Equal(Outcome.TestFailed, result?.Outcome);
        Assert.Contains("wrong sum", result?.Details);
        Assert.Null(NUnitLauncher.Validate(XElement.Parse(FailedSuite), [Control[0], Control[0]]));
        Assert.Null(NUnitLauncher.Validate(XElement.Parse(FailedSuite), [Control[0]]));
        Assert.Null(NUnitLauncher.Validate(XElement.Parse(FailedSuite), [Control[0], Control[1] with { NUnitName = null }]));
    }

    [Theory]
    [InlineData("Adds(4,3)", "Adds(3,4)")]
    [InlineData("Sample.Math", "Other.Math")]
    [InlineData("Passed", "Skipped")]
    [InlineData("Child", "SetUp")]
    [InlineData("total=\"2\"", "total=\"2\" skipped=\"1\"")]
    [InlineData("failed=\"1\"", "failed=\"0\"")]
    [InlineData("result=\"Failed\"><failure>", "result=\"Failed\" site=\"TearDown\"><failure>")]
    public void RejectsMismatchedOrIncompleteResults(string from, string to)
    {
        Assert.Null(NUnitLauncher.Validate(XElement.Parse(FailedSuite.Replace(from, to)), Control));
    }
}
