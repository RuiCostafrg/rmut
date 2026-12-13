using System.Text.Json.Serialization;

namespace Rmut.Cli;

internal enum Outcome
{
    Passed, TestFailed, Killed, Survived, Ignored, BuildFailed, TimedOut, RunnerError, NoCoverage
}

internal sealed record RunResult(Outcome Outcome, string? Details = null);
internal sealed record MutantResult(
    string Id, string Path, int Line, string Original, string Replacement, Outcome Outcome, string? Details, int? Offset = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Outcome? RawOutcome = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RawDetails = null);
internal sealed record RunReport(
    RunResult Baseline, IReadOnlyList<MutantResult> Mutants,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RunResult? Error = null);
