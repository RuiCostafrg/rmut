using System.Text.Json.Serialization;

namespace Rmut.Cli;

internal enum Outcome
{
    Passed, TestFailed, Killed, Survived, Ignored, BuildFailed, TimedOut, RunnerError
}

internal sealed record RunResult(Outcome Outcome, string? Details = null);
/// <param name="Reused">Whether the outcome is the one of the last run, because this mutant was not built again.</param>
internal sealed record MutantResult(
    string Id, string Path, int Line, string Original, string Replacement, Outcome Outcome, string? Details,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Offset = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Reused = false);
internal sealed record RunReport(
    RunResult Baseline, IReadOnlyList<MutantResult> Mutants,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RunResult? Error = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PartialRun? Partial = null);
