using System.Text.Json.Serialization;

namespace Rmut.Cli;

internal enum Outcome
{
    Passed, TestFailed, Killed, Survived, Ignored, BuildFailed, TimedOut, RunnerError, NoCoverage
}

internal sealed record RunResult(Outcome Outcome, string? Details = null);
/// <param name="Reused">Whether the outcome is the one of the last run, because this mutant was not built again.</param>
internal sealed record MutantResult(
    string Id, string Path, int Line, string Original, string Replacement, Outcome Outcome, string? Details,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Offset = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Reused = false);
/// <summary>The thread pool setting that every test process of the run had, when an extra thread was asked for.</summary>
/// <param name="Used">Either "extra" or "default".</param>
/// <param name="Reason">Why the extra thread was not used.</param>
internal sealed record TestThreads(string Used,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Minimum = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null);
/// <param name="IgnoredVariables">The environment variables that did not count as inputs, because the manifest names them.</param>
internal sealed record RunReport(
    RunResult Baseline, IReadOnlyList<MutantResult> Mutants,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RunResult? Error = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PartialRun? Partial = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TestThreads? TestThreads = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? IgnoredVariables = null);
