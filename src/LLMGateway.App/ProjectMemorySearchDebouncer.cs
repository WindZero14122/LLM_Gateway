namespace LLMGateway.App;

internal sealed class ProjectMemorySearchDebouncer
{
    private readonly object _sync = new();
    private readonly TimeSpan _delay;
    private CancellationTokenSource? _pending;
    private int _version;

    public ProjectMemorySearchDebouncer(TimeSpan? delay = null)
    {
        _delay = delay ?? TimeSpan.FromMilliseconds(300);
        if (_delay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delay));
    }

    public int CurrentVersion
    {
        get
        {
            lock (_sync)
                return _version;
        }
    }

    public bool IsCurrent(int version)
    {
        lock (_sync)
            return version == _version;
    }

    public async Task DebounceAsync(
        string query,
        Func<string, int, CancellationToken, Task> searchAsync)
    {
        ArgumentNullException.ThrowIfNull(searchAsync);

        var current = new CancellationTokenSource();
        CancellationTokenSource? previous;
        int version;
        try
        {
            lock (_sync)
            {
                version = ++_version;
                previous = _pending;
                _pending = current;
            }

            Cancel(previous);
            await Task.Delay(_delay, current.Token);
            if (IsCurrent(version))
                await searchAsync(query, version, current.Token);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_pending, current))
                    _pending = null;
            }
            current.Dispose();
        }
    }

    public void Cancel()
    {
        CancellationTokenSource? pending;
        lock (_sync)
        {
            _version++;
            pending = _pending;
            _pending = null;
        }
        Cancel(pending);
    }

    private static void Cancel(CancellationTokenSource? cancellationTokenSource)
    {
        try
        {
            cancellationTokenSource?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
