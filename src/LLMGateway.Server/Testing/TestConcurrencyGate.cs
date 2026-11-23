using System.Collections.Concurrent;

namespace LLMGateway.Server.Testing;

/// <summary>
/// Shared, FIFO admission gate for calls to a provider.
/// </summary>
public sealed class TestConcurrencyGate
{
    private readonly ConcurrentDictionary<string, GateState> _gates = new(StringComparer.OrdinalIgnoreCase);

    public Task<IDisposable> AcquireAsync(string providerId, int concurrency, CancellationToken cancellationToken)
        => AcquireCore(providerId, concurrency, int.MaxValue, cancellationToken)!;

    public Task<IDisposable>? TryAcquireAsync(string providerId, int concurrency, int maxQueued, CancellationToken cancellationToken)
        => AcquireCore(providerId, concurrency, maxQueued, cancellationToken);

    private Task<IDisposable>? AcquireCore(string providerId, int concurrency, int maxQueued, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        var capacity = concurrency is >= 1 and <= 128 ? concurrency : 4;
        var state = _gates.GetOrAdd(providerId, _ => new GateState(capacity));
        return state.AcquireAsync(capacity, maxQueued, cancellationToken);
    }

    private sealed class GateState
    {
        private readonly object _sync = new();
        private readonly LinkedList<Waiter> _waiters = new();
        private int _capacity;
        private int _inUse;

        public GateState(int capacity) => _capacity = capacity;

        public Task<IDisposable>? AcquireAsync(int requestedCapacity, int maxQueued, CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                if (cancellationToken.IsCancellationRequested)
                    return Task.FromCanceled<IDisposable>(cancellationToken);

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

                if (_waiters.Count >= maxQueued)
                    return null;

                var waiter = new Waiter(cancellationToken);
                var node = _waiters.AddLast(waiter);
                waiter.Registration = cancellationToken.UnsafeRegister(static state =>
                {
                    var tuple = ((GateState Gate, LinkedListNode<Waiter> Node))state!;
                    tuple.Gate.Cancel(tuple.Node);
                }, (this, node));
                return waiter.Source.Task;
            }
        }

        private void Cancel(LinkedListNode<Waiter> node)
        {
            lock (_sync)
            {
                if (node.List is null)
                    return;
                _waiters.Remove(node);
                node.Value.Registration.Unregister();
                node.Value.Source.TrySetCanceled(node.Value.Token);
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
            while (_inUse < _capacity && _waiters.First is { } first)
            {
                var waiter = first.Value;
                _waiters.RemoveFirst();
                // Never wait for a cancellation callback that may be waiting for _sync.
                waiter.Registration.Unregister();
                if (waiter.Token.IsCancellationRequested)
                {
                    waiter.Source.TrySetCanceled(waiter.Token);
                    continue;
                }

                _inUse++;
                waiter.Source.TrySetResult(new Releaser(this));
            }
        }

        private sealed class Waiter(CancellationToken token)
        {
            public CancellationToken Token { get; } = token;
            public TaskCompletionSource<IDisposable> Source { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationTokenRegistration Registration;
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
