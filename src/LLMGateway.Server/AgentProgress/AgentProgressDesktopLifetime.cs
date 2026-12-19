using LLMGateway.Core.AgentProgress;

namespace LLMGateway.Server.AgentProgress;

/// <summary>Owns the optional desktop-only listener, not the proxy host.</summary>
public sealed class AgentProgressDesktopLifetime(
    Func<Task<string?>> readPreference,
    Func<string, Task> writePreference,
    Func<AgentProgressBoard, IAsyncDisposable> startBroker)
{
    public const string SettingKey = "AgentProgress.LocalReportingEnabled";
    private readonly SemaphoreSlim _transitions = new(1, 1);
    private readonly object _state = new();
    private IAsyncDisposable? _broker;
    private long _generation;
    private bool _closing;

    public AgentProgressBoard Board { get; } = new();

    public async Task InitializeAsync()
    {
        await _transitions.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_state)
                if (_closing || _generation != 0 || _broker is not null) return;

            if (!string.Equals(await readPreference().ConfigureAwait(false), "true", StringComparison.Ordinal)) return;
            lock (_state)
                if (!_closing && _generation == 0 && _broker is null) _broker = startBroker(Board);
        }
        finally { _transitions.Release(); }
    }

    public async Task<bool> SetEnabledAsync(bool enabled)
    {
        long generation;
        lock (_state)
        {
            if (_closing) return false;
            generation = ++_generation;
            if (!enabled) Board.SetEnabled(false);
        }

        await _transitions.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_state)
                if (generation != _generation || (_closing && enabled)) return Board.Snapshot().Enabled;

            if (!enabled)
            {
                // Close the listener before touching storage: even if saving fails, it stays off for this run.
                await StopBrokerAsync().ConfigureAwait(false);
                await writePreference("false").ConfigureAwait(false);
                return false;
            }

            // A newer disable can have cleared an existing board before it reaches the transition lock.
            // Recreate that broker rather than merely turning the old board on.
            if (!Board.Snapshot().Enabled) await StopBrokerAsync().ConfigureAwait(false);

            lock (_state)
            {
                if (_closing || generation != _generation) return Board.Snapshot().Enabled;
                _broker ??= startBroker(Board);
            }

            try { await writePreference("true").ConfigureAwait(false); }
            catch
            {
                Board.SetEnabled(false);
                await StopBrokerAsync().ConfigureAwait(false);
                throw;
            }

            return Board.Snapshot().Enabled;
        }
        finally { _transitions.Release(); }
    }

    public async Task ShutdownAsync()
    {
        lock (_state)
        {
            _closing = true;
            Board.SetEnabled(false);
        }

        await _transitions.WaitAsync().ConfigureAwait(false);
        try { await StopBrokerAsync().ConfigureAwait(false); }
        finally { _transitions.Release(); }
    }

    private async Task StopBrokerAsync()
    {
        var broker = _broker;
        _broker = null;
        if (broker is not null) await broker.DisposeAsync().ConfigureAwait(false);
    }
}
