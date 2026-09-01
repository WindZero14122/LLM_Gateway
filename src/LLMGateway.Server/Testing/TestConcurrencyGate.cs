using System.Collections.Concurrent;

namespace LLMGateway.Server.Testing;

/// <summary>
/// Per-provider test concurrency gate. The configured capacity is tracked
/// separately from the number of currently available permits, so an active
/// lease never causes the gate to be replaced accidentally.
/// </summary>
public sealed class TestConcurrencyGate
{
    private readonly ConcurrentDictionary<string, GateState> _gates = new(StringComparer.OrdinalIgnoreCase);

    public Task<IDisposable> AcquireAsync(string providerId, int concurrency, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        var capacity = concurrency is >= 1 and <= 128 ? concurrency : 4;
        var state = _gates.GetOrAdd(providerId, _ => new GateState(capacity));
        return state.AcquireAsync(capacity, cancellationToken);
    }

    private sealed class GateState
    {
        private readonly object _sync = new();
        private readonly Queue<Waiter> _waiters = new();
        private int _capacity;
        private int _inUse;

        public GateState(int capacity) => _capacity = capacity;

        public Task<IDisposable> AcquireAsync(int requestedCapacity, CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                // Capacity is configuration, not SemaphoreSlim.CurrentCount.
                // Updating it in place avoids creating overlapping gates while
                // previous leases are still active.
                _capacity = requestedCapacity;
                Pump();
                if (_inUse < _capacity && _waiters.Count == 0)
                {
                    _inUse++;
                    return Task.FromResult<IDisposable>(new Releaser(this));
                }

                if (cancellationToken.IsCancellationRequested)
                    return Task.FromCanceled<IDisposable>(cancellationToken);

                var waiter = new Waiter();
                _waiters.Enqueue(waiter);
                waiter.Registration = cancellationToken.Register(static state =>
                {
                    var tuple = ((GateState Gate, Waiter Waiter))state!;
                    tuple.Gate.Cancel(tuple.Waiter);
                }, (this, waiter));
                return waiter.Task;
            }
        }

        private void Cancel(Waiter waiter)
        {
            lock (_sync)
            {
                if (waiter.Completed)
                    return;
                waiter.Cancelled = true;
                waiter.Completed = true;
                waiter.Registration.Dispose();
                waiter.Source.TrySetCanceled();
                Pump();
            }
        }

        private void Release()
        {
            lock (_sync)
            {
                if (_inUse > 0)
                    _inUse--;
                Pump();
            }
        }

        private void Pump()
        {
            while (_inUse < _capacity && _waiters.Count > 0)
            {
                var waiter = _waiters.Dequeue();
                if (waiter.Cancelled || waiter.Completed)
                    continue;

                waiter.Completed = true;
                _inUse++;
                waiter.Registration.Dispose();
                waiter.Source.TrySetResult(new Releaser(this));
            }
        }

        private sealed class Waiter
        {
            public TaskCompletionSource<IDisposable> Source { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationTokenRegistration Registration;
            public bool Cancelled;
            public bool Completed;
            public Task<IDisposable> Task => Source.Task;
        }

        private sealed class Releaser(GateState owner) : IDisposable
        {
            private int _released;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                    owner.Release();
            }
        }
    }
}
