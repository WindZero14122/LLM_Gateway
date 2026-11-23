using LLMGateway.Server.Testing;

namespace LLMGateway.Tests;

public sealed class TestConcurrencyGateTests
{
    [Fact]
    public async Task Bounded_queue_is_fifo_and_cancelled_waiter_frees_queue_space()
    {
        var gate = new TestConcurrencyGate();
        using var running = await gate.AcquireAsync("single", 1, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var cancelled = Assert.IsAssignableFrom<Task<IDisposable>>(gate.TryAcquireAsync("single", 1, 2, cancellation.Token));
        var first = Assert.IsAssignableFrom<Task<IDisposable>>(gate.TryAcquireAsync("single", 1, 2, CancellationToken.None));
        Assert.Null(gate.TryAcquireAsync("single", 1, 2, CancellationToken.None));
        using var independent = await gate.AcquireAsync("other", 1, CancellationToken.None);

        cancellation.Cancel();
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(cancellation.Token, exception.CancellationToken);
        var second = Assert.IsAssignableFrom<Task<IDisposable>>(gate.TryAcquireAsync("single", 1, 2, CancellationToken.None));
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);

        running.Dispose();
        using var firstLease = await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(second.IsCompleted);
        firstLease.Dispose();
        using var secondLease = await second.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Already_cancelled_request_never_acquires_an_idle_provider()
    {
        var gate = new TestConcurrencyGate();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            gate.AcquireAsync("single", 1, new CancellationToken(canceled: true)));
        using var lease = await gate.AcquireAsync("single", 1, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Active_leases_do_not_replace_gate_and_exceed_capacity()
    {
        var gate = new TestConcurrencyGate();
        using var first = await gate.AcquireAsync("provider-1", 2, CancellationToken.None);
        using var second = await gate.AcquireAsync("provider-1", 2, CancellationToken.None);

        var thirdTask = gate.AcquireAsync("provider-1", 2, CancellationToken.None);
        Assert.False(thirdTask.IsCompleted);

        first.Dispose();
        using var third = await thirdTask;
    }
}
