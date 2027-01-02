using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rmut.TestHost;

public enum WarmOutcome
{
    /// <summary>At least one test ran and none failed.</summary>
    Passed,
    /// <summary>At least one test failed.</summary>
    Failed,
    /// <summary>The run exceeded its time limit and the process was killed.</summary>
    TimedOut,
    /// <summary>The process ended before it reported a result.</summary>
    Crashed,
    /// <summary>The host cannot vouch for a result. Use a fresh process instead.</summary>
    Unknown
}

/// <param name="Unsupported">Whether the whole project should use fresh processes from now on.</param>
/// <param name="Retired">Why the process may not run another mutant, or null when it may.</param>
public sealed record WarmResult(
    WarmOutcome Outcome, int Passed = 0, int Failed = 0, string? Detail = null, string? Retired = null,
    bool Unsupported = false)
{
    /// <summary>
    /// The fully qualified name of each test that ran, once per name. Tests that differ only in their data can share a name.
    /// </summary>
    public IReadOnlyList<string> Tests { get; init; } = [];

    /// <summary>The fully qualified name of the first test that failed, when the framework gave one.</summary>
    public string? FailedTest { get; init; }

    /// <summary>The milliseconds that .NET spent compiling code during the run, on all threads together.</summary>
    public double CompileTime { get; init; }

    /// <summary>The milliseconds of processor time that the run took, on all threads together.</summary>
    public double ProcessorTime { get; init; }
}

/// <param name="Tests">Run only the tests with these fully qualified names. Null runs every test.</param>
/// <param name="StopAtFirstFailure">Report a failure without running the remaining tests.</param>
public sealed record WarmRun(IReadOnlyList<string>? Tests = null, bool StopAtFirstFailure = false);

/// <param name="MinimumThreads">The minimum of the thread pool that the process really has.</param>
internal sealed record HostReady(string? Unsupported, int MinimumThreads);

/// <param name="Files">Files to put into the working copy first. Each path inside the copy names the file with its content.</param>
internal sealed record HostRequest(Dictionary<string, string> Environment, WarmRun Run, Dictionary<string, string> Files);

internal static class Protocol
{
    // Reflection-based caches in the shared JSON options must never see project types, so keep a private instance.
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public static async Task WriteAsync<T>(TextWriter writer, T message, CancellationToken cancellation = default)
    {
        await writer.WriteLineAsync(JsonSerializer.Serialize(message, Json).AsMemory(), cancellation);
        await writer.FlushAsync(cancellation);
    }

    public static async Task<T?> ReadAsync<T>(TextReader reader, CancellationToken cancellation = default) where T : class =>
        await reader.ReadLineAsync(cancellation) is { } line ? JsonSerializer.Deserialize<T>(line, Json) : null;
}
