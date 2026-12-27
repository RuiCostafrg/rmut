using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class ReportWriterTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private string ReportPath => Path.Combine(directory.FullName, "report.json");

    public void Dispose() => directory.Delete(recursive: true);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(10000)]
    public async Task WritesExactlyTheOriginalUtf8Bytes(int count)
    {
        var report = new RunReport(new(Outcome.Passed),
            Enumerable.Range(0, count).Select(i => new MutantResult(i.ToString(), "src/é.cs", i + 1,
                "+", "-", Outcome.Killed, null, i % 2 == 0 ? null : i)).ToArray(),
            new(Outcome.RunnerError, "line one\n\"two\""), new(["src/é.cs"], 3));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        var expected = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(report, options) + Environment.NewLine);

        await ReportWriter.WriteAsync(report, ReportPath, CancellationToken.None);

        Assert.Equal(expected, await File.ReadAllBytesAsync(ReportPath));
        Assert.Single(directory.GetFiles());
    }

    [Fact]
    public async Task FailedPublicationLeavesExistingFileAloneAndRemovesTemporaryFile()
    {
        await File.WriteAllTextAsync(ReportPath, "existing");
        await Assert.ThrowsAsync<IOException>(() =>
            ReportWriter.WriteAsync(new(new(Outcome.Passed), []), ReportPath, CancellationToken.None));

        Assert.Equal("existing", await File.ReadAllTextAsync(ReportPath));
        Assert.Single(directory.GetFiles());
    }

    [Fact]
    public async Task CancellationDuringSerializationLeavesNoFiles()
    {
        using var cancellation = new CancellationTokenSource();
        var report = new RunReport(new(Outcome.Passed), new CancelingResults(cancellation));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ReportWriter.WriteAsync(report, ReportPath, cancellation.Token));

        Assert.Empty(directory.GetFiles());
    }

    private sealed class CancelingResults(CancellationTokenSource cancellation) : IReadOnlyList<MutantResult>
    {
        public int Count => 1;
        public MutantResult this[int index] => new("id", "file.cs", 1, "+", "-", Outcome.Killed, null);

        public IEnumerator<MutantResult> GetEnumerator()
        {
            yield return this[0];
            cancellation.Cancel();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
