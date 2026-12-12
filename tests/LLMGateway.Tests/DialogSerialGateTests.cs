using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class DialogSerialGateTests
{
    [Fact]
    public async Task SameKeyRunsOnlyOneOperationAtATime()
    {
        var coordinator = new DialogSerialGateCoordinator();
        var key = new object();
        var firstStarted = NewSignal();
        var secondStarted = NewSignal();
        var releaseFirst = NewSignal();

        var first = coordinator.RunAsync(key, async () =>
        {
            firstStarted.SetResult(true);
            await releaseFirst.Task;
            return 1;
        });

        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = coordinator.RunAsync(key, () =>
            {
                secondStarted.SetResult(true);
                return Task.FromResult(2);
            });

            Assert.False(secondStarted.Task.IsCompleted);
            releaseFirst.SetResult(true);
            Assert.Equal(new[] { 1, 2 }, await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(secondStarted.Task.IsCompletedSuccessfully);
        }
        finally
        {
            releaseFirst.TrySetResult(true);
        }
    }

    [Fact]
    public async Task DifferentKeysRunConcurrently()
    {
        var coordinator = new DialogSerialGateCoordinator();
        var firstStarted = NewSignal();
        var secondStarted = NewSignal();
        var release = NewSignal();

        var first = coordinator.RunAsync(new object(), async () =>
        {
            firstStarted.SetResult(true);
            await release.Task;
            return 1;
        });
        var second = coordinator.RunAsync(new object(), async () =>
        {
            secondStarted.SetResult(true);
            await release.Task;
            return 2;
        });

        try
        {
            await Task.WhenAll(firstStarted.Task, secondStarted.Task).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.TrySetResult(true);
        }

        Assert.Equal(new[] { 1, 2 }, await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task NullKeysShareDefaultGate()
    {
        var coordinator = new DialogSerialGateCoordinator();
        var firstStarted = NewSignal();
        var secondStarted = NewSignal();
        var releaseFirst = NewSignal();

        var first = coordinator.RunAsync<object?>(null, async () =>
        {
            firstStarted.SetResult(true);
            await releaseFirst.Task;
            return null;
        });

        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = coordinator.RunAsync<object?>(null, () =>
            {
                secondStarted.SetResult(true);
                return Task.FromResult<object?>(null);
            });

            Assert.False(secondStarted.Task.IsCompleted);
            releaseFirst.SetResult(true);
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(secondStarted.Task.IsCompletedSuccessfully);
        }
        finally
        {
            releaseFirst.TrySetResult(true);
        }
    }

    [Fact]
    public async Task OperationExceptionReleasesGate()
    {
        var coordinator = new DialogSerialGateCoordinator();
        var key = new object();

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAsync<int>(
            key,
            () => Task.FromException<int>(new InvalidOperationException("expected"))));

        var result = await coordinator.RunAsync(key, () => Task.FromResult(42)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(42, result);
    }

    [Fact]
    public async Task CancellationDuringOperationReleasesGate()
    {
        var coordinator = new DialogSerialGateCoordinator();
        var key = new object();
        using var cancellation = new CancellationTokenSource();
        var operationStarted = NewSignal();

        var canceledOperation = coordinator.RunAsync<int>(key, async () =>
        {
            operationStarted.SetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation.Token);
            return 1;
        }, cancellation.Token);

        await operationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledOperation);

        var result = await coordinator.RunAsync(key, () => Task.FromResult(42)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(42, result);
    }

    [Fact]
    public async Task ReentrantSameKeyFailsBeforeWaitingAndReportsFailure()
    {
        InvalidOperationException? loggedException = null;
        var coordinator = new DialogSerialGateCoordinator(exception => loggedException = exception);
        var key = new object();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.RunAsync<int>(key, async () => await coordinator.RunAsync(key, () => Task.FromResult(1)))
                .WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Same(failure, loggedException);
        Assert.Contains("same XamlRoot", failure.Message, StringComparison.Ordinal);

        var result = await coordinator.RunAsync(key, () => Task.FromResult(42)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(42, result);
    }

    [Fact]
    public async Task HasActiveTracksActiveOperationPerKeyAndClearsAfterCompletionOrFailure()
    {
        var coordinator = new DialogSerialGateCoordinator();
        var keyA = new object();
        var keyB = new object();
        var started = NewSignal();
        var release = NewSignal();

        Assert.False(coordinator.HasActive(keyA));
        Assert.False(coordinator.HasActive(keyB));

        var running = coordinator.RunAsync(keyA, async () =>
        {
            started.SetResult(true);
            await release.Task;
            return 1;
        });

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(coordinator.HasActive(keyA));
        Assert.False(coordinator.HasActive(keyB));

        release.SetResult(true);
        Assert.Equal(1, await running.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(coordinator.HasActive(keyA));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.RunAsync<int>(keyA, () => Task.FromException<int>(new InvalidOperationException("boom"))));
        Assert.False(coordinator.HasActive(keyA));

        using var cts = new CancellationTokenSource();
        var cancelStarted = NewSignal();
        var canceled = coordinator.RunAsync<int>(keyA, async () =>
        {
            cancelStarted.SetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cts.Token);
            return 2;
        }, cts.Token);

        await cancelStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(coordinator.HasActive(keyA));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        Assert.False(coordinator.HasActive(keyA));
    }

    private static TaskCompletionSource<bool> NewSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
