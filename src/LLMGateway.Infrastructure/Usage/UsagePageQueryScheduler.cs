namespace LLMGateway.Infrastructure.Usage;

public enum UsagePageQueryKind
{
    Overview,
    Heatmap,
    Race,
    Search,
    GroupSort
}

/// <summary>Runs synchronous-backed SQLite work away from the UI thread with bounded concurrency.</summary>
public sealed class UsagePageQueryScheduler
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _executionGate = new(1, 1);
    private readonly Dictionary<UsagePageQueryKind, CancellationTokenSource> _latest = [];

    public Task<T> RunLatestAsync<T>(
        UsagePageQueryKind kind,
        Func<CancellationToken, Task<T>> work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        var current = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationTokenSource? previous;
        lock (_sync)
        {
            _latest.TryGetValue(kind, out previous);
            _latest[kind] = current;
        }

        CancelSafely(previous);
        return RunCoreAsync(kind, current, work);
    }

    public void Cancel(UsagePageQueryKind kind)
    {
        CancellationTokenSource? current;
        lock (_sync)
        {
            _latest.TryGetValue(kind, out current);
        }

        CancelSafely(current);
    }

    public void CancelAll()
    {
        CancellationTokenSource[] current;
        lock (_sync)
        {
            current = _latest.Values.Distinct().ToArray();
        }

        foreach (var cancellation in current)
        {
            CancelSafely(cancellation);
        }
    }

    private async Task<T> RunCoreAsync<T>(
        UsagePageQueryKind kind,
        CancellationTokenSource cancellation,
        Func<CancellationToken, Task<T>> work)
    {
        var entered = false;
        try
        {
            await _executionGate.WaitAsync(cancellation.Token).ConfigureAwait(false);
            entered = true;
            cancellation.Token.ThrowIfCancellationRequested();
            return await Task.Run(() => work(cancellation.Token), cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            if (entered)
            {
                _executionGate.Release();
            }

            lock (_sync)
            {
                if (_latest.TryGetValue(kind, out var current) && ReferenceEquals(current, cancellation))
                {
                    _latest.Remove(kind);
                }
            }

            cancellation.Dispose();
        }
    }

    private static void CancelSafely(CancellationTokenSource? cancellation)
    {
        if (cancellation is null)
        {
            return;
        }

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Completion may dispose a source after it was read under _sync.
        }
    }
}
