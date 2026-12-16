namespace Rmut.Cli;

// One serial test process is running while its successor's private files
// are copied from the untouched template. Never copy from a running test.
internal sealed class NUnitWorkspaceQueue : IDisposable
{
    private Workspace? next;

    public void Prepare(string root, CancellationToken cancellation)
    {
        if (next is not null || cancellation.IsCancellationRequested)
            return;
        try
        {
            next = new Workspace(root, cancellation, includeBuildOutputs: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            // Always await the active host. The next request can copy on demand.
        }
    }

    public Workspace? Take(string root)
    {
        if (next is null || next.SourceRoot != root)
            return null;
        var ready = next;
        next = null;
        return ready;
    }

    public void Dispose()
    {
        next?.Dispose();
        next = null;
    }
}
