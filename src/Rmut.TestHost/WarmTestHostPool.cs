using System.Collections.Concurrent;

namespace Rmut.TestHost;

/// <summary>
/// Runs several mutants at once, each in a warm process of its own. One process cannot run two mutants together,
/// because the environment variable that selects a mutant belongs to the whole process.
/// </summary>
/// <param name="workers">The most processes that may run at the same time.</param>
public sealed class WarmTestHostPool(
    int workers, Func<CancellationToken, WarmWorkspace> createWorkspace, TimeSpan timeout) : IAsyncDisposable
{
    private readonly SemaphoreSlim free = new(workers, workers);
    // The last host to finish is taken first, so a pool with little work starts few processes.
    private readonly ConcurrentStack<WarmTestHost> idle = [];
    private readonly ConcurrentBag<WarmTestHost> all = [];

    /// <summary>The number of processes started so far.</summary>
    public int Starts => all.Sum(host => host.Starts);

    /// <summary>Why this project cannot use a warm process, once that is known.</summary>
    public string? Unsupported { get; private set; }

    /// <inheritdoc cref="WarmTestHost.RunAsync"/>
    public async Task<WarmResult> RunAsync(
        IReadOnlyDictionary<string, string> environment, WarmRun? run = null, CancellationToken cancellation = default)
    {
        await free.WaitAsync(cancellation);
        try
        {
            if (Unsupported is { } reason)
                return new WarmResult(WarmOutcome.Unknown, Detail: reason);
            if (!idle.TryPop(out var host))
                all.Add(host = new WarmTestHost(createWorkspace, timeout));
            try
            {
                return await host.RunAsync(environment, run, cancellation);
            }
            finally
            {
                Unsupported ??= host.Unsupported;
                idle.Push(host);
            }
        }
        finally
        {
            free.Release();
        }
    }

    /// <summary>Stops every process. Call this after all runs have ended.</summary>
    public async ValueTask DisposeAsync()
    {
        foreach (var host in all)
            await host.DisposeAsync();
        free.Dispose();
    }
}
