using System.Runtime.CompilerServices;
using System.Threading;

namespace LLMGateway.App;

internal sealed class DialogSerialGateCoordinator
{
    private static readonly object DefaultKey = new();

    private readonly ConditionalWeakTable<object, GateState> _gates = new();
    private readonly AsyncLocal<HeldGate?> _heldGates = new();
    private readonly Action<InvalidOperationException>? _onReentrantCall;

    internal DialogSerialGateCoordinator(Action<InvalidOperationException>? onReentrantCall = null)
    {
        _onReentrantCall = onReentrantCall;
    }

    internal bool HasActive(object? key)
        => _gates.TryGetValue(key ?? DefaultKey, out var gate) && gate.HasActive;

    internal async Task<TResult> RunAsync<TResult>(
        object? key,
        Func<Task<TResult>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        var resolvedKey = key ?? DefaultKey;
        for (var heldGate = _heldGates.Value; heldGate is not null; heldGate = heldGate.Parent)
        {
            if (heldGate.IsActive && ReferenceEquals(heldGate.Key, resolvedKey))
            {
                var exception = new InvalidOperationException(
                    "A dialog cannot be shown recursively on the same XamlRoot in the current asynchronous flow.");
                _onReentrantCall?.Invoke(exception);
                throw exception;
            }
        }

        var gate = _gates.GetValue(resolvedKey, static _ => new GateState());
        await gate.Semaphore.WaitAsync(cancellationToken);

        var previousOwner = _heldGates.Value;
        HeldGate? currentOwner = null;
        gate.Enter();
        try
        {
            currentOwner = new HeldGate(resolvedKey, previousOwner);
            _heldGates.Value = currentOwner;
            return await operation();
        }
        finally
        {
            if (currentOwner is not null)
            {
                currentOwner.Deactivate();
                _heldGates.Value = previousOwner;
            }

            gate.Exit();
            gate.Semaphore.Release();
        }
    }

    private sealed class GateState
    {
        private int _activeCount;

        internal SemaphoreSlim Semaphore { get; } = new(1, 1);
        internal bool HasActive => Volatile.Read(ref _activeCount) > 0;
        internal void Enter() => Interlocked.Increment(ref _activeCount);
        internal void Exit() => Interlocked.Decrement(ref _activeCount);
    }

    private sealed class HeldGate(object key, HeldGate? parent)
    {
        private int _isActive = 1;

        internal object Key { get; } = key;
        internal HeldGate? Parent { get; } = parent;
        internal bool IsActive => Volatile.Read(ref _isActive) != 0;

        internal void Deactivate() => Interlocked.Exchange(ref _isActive, 0);
    }
}
