using System.Xml;
using System.Xml.Linq;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class TrxResultsTests
{
    private const string Summary = "<ResultSummary outcome='Completed'><Counters executed='3' failed='0'/></ResultSummary>";

    [Fact]
    public void CountsOnlyDirectSummariesAcrossReports()
    {
        const string nested = "<ResultSummary outcome='Completed'><Counters executed='99' failed='0'/></ResultSummary>";
        var (result, executed) = Read(0,
            $"<TestRun xmlns='urn:trx'><Results>{nested}</Results>{Summary}<Other/></TestRun>",
            "<TestRun xmlns:t='urn:trx'><t:ResultSummary outcome='Passed'><t:Counters executed='2' failed='0'/></t:ResultSummary></TestRun>");
        Assert.Equal(Outcome.Passed, result.Outcome);
        Assert.Equal(5, executed);
    }

    [Theory]
    [InlineData("<TestRun/>")]
    [InlineData("<TestRun><Results>" + Summary + "</Results></TestRun>")]
    [InlineData("<TestRun>" + Summary + Summary + "</TestRun>")]
    [InlineData("<TestRun>" + Summary + "<Unclosed>")]
    [InlineData("<TestRun>" + Summary + "<Bad></Wrong></TestRun>")]
    [InlineData("<TestRun>" + Summary + "</TestRun><Extra/>")]
    [InlineData("<TestRun><ResultSummary outcome='Passed'/></TestRun>")]
    [InlineData("<TestRun><ResultSummary outcome='Passed'><Counters executed='1' failed='0'/><Counters/></ResultSummary></TestRun>")]
    [InlineData("<TestRun><ResultSummary outcome='Passed'><Counters executed='1' failed='0' timeout='1'/></ResultSummary></TestRun>")]
    public void InvalidReportDoesNotPublishPartialCount(string report)
    {
        var (result, executed) = Read(0, $"<TestRun>{Summary}</TestRun>", report);
        Assert.Equal(Outcome.RunnerError, result.Outcome);
        Assert.Equal(-1, executed);
    }

    [Theory]
    [InlineData("</TestRun>", false)]
    [InlineData("<Broken></TestRun>", true)]
    [InlineData("</TestRun><Extra/>", true)]
    public void DuplicateDiagnosticsMatchDocumentParser(string suffix, bool malformed)
    {
        var report = $"<TestRun>{Summary}{Summary}{suffix}";
        var error = Record.Exception(() => XDocument.Parse(report).Root!.Elements()
            .SingleOrDefault(element => element.Name.LocalName == "ResultSummary"));
        if (malformed)
            Assert.IsType<XmlException>(error);
        else
            Assert.IsType<InvalidOperationException>(error);

        var (result, executed) = Read(0, report);
        Assert.Equal(Outcome.RunnerError, result.Outcome);
        Assert.Equal($"Invalid test results: {error.Message}", result.Details);
        Assert.Equal(-1, executed);
    }

    [Theory]
    [InlineData("Error", " [xUnit.net 00:01] Example [FAIL] ", true)]
    [InlineData("Error", "Adapter crashed", false)]
    [InlineData("Timeout", "[xUnit.net 00:01] Example [FAIL]", false)]
    [InlineData("Aborted", "", false)]
    public void DistinguishesXunitFailuresFromInfrastructureErrors(string outcome, string message, bool testFailure)
    {
        var (result, executed) = Read(1, $"""
            <TestRun xmlns="urn:trx">
              <ResultSummary outcome="Failed">
                <Counters executed="3" failed="1"/>
                <RunInfos><RunInfo outcome="{outcome}"><Text>{message}</Text></RunInfo></RunInfos>
              </ResultSummary>
            </TestRun>
            """);
        Assert.Equal(testFailure ? Outcome.TestFailed : Outcome.RunnerError, result.Outcome);
        Assert.Equal("diagnostics", result.Details);
        Assert.Equal(testFailure ? 3 : -1, executed);
    }

    [Fact]
    public void ExpandsInternalEntitiesInCounters()
    {
        var (result, executed) = Read(0, """
            <!DOCTYPE TestRun [<!ENTITY count "3">]>
            <TestRun><ResultSummary outcome="Passed"><Counters executed="&count;" failed="0"/></ResultSummary></TestRun>
            """);
        Assert.Equal(Outcome.Passed, result.Outcome);
        Assert.Equal(3, executed);
    }

    private static (RunResult Result, int Executed) Read(int exitCode, params string[] reports)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var paths = new string[reports.Length];
            for (var i = 0; i < reports.Length; i++)
            {
                paths[i] = Path.Combine(directory.FullName, $"{i}.trx");
                File.WriteAllText(paths[i], reports[i]);
            }
            var executed = -1;
            var test = new ProcessResult(exitCode, "diagnostics", "");
            var result = EvaluationSession.ReadTestResults(paths, test, ref executed);
            return (result, executed);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
