using LLMGateway.Server;
using Microsoft.Extensions.Logging.Abstractions;

namespace LLMGateway.Tests;

public sealed class GatewayReloadWatcherTests
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Startup_captures_revision_before_loading_and_drains_a_commit_during_reload()
    {
        long saved = 1;
        int reloads = 0;
        var initialStarted = NewGate();
        var releaseInitial = NewGate();
        var nextStarted = NewGate();
        var releaseNext = NewGate();
        using var watcher = CreateWatcher(_ => Task.FromResult(Interlocked.Read(ref saved)), async token =>
        {
            switch (Interlocked.Increment(ref reloads))
            {
                case 1:
                    initialStarted.TrySetResult();
                    await releaseInitial.Task.WaitAsync(token);
                    break;
                case 2:
                    nextStarted.TrySetResult();
                    await releaseNext.Task.WaitAsync(token);
                    break;
                default:
                    throw new InvalidOperationException("Unexpected redundant reload.");
            }
        });
        using var deadline = new CancellationTokenSource(Timeout);
        var start = watcher.StartAsync(deadline.Token);
        try
        {
            await initialStarted.Task.WaitAsync(deadline.Token);
            Assert.Equal(-1, watcher.AppliedRevision);
            Assert.False(start.IsCompleted);

            Interlocked.Exchange(ref saved, 2);
            releaseInitial.TrySetResult();
            await start.WaitAsync(deadline.Token);
            await nextStarted.Task.WaitAsync(deadline.Token);
            Assert.Equal(1, watcher.AppliedRevision);

            releaseNext.TrySetResult();
            await WaitForRevisionAsync(watcher, 2, deadline.Token);
            Assert.Equal(2, Volatile.Read(ref reloads));
        }
        finally
        {
            releaseInitial.TrySetResult();
            releaseNext.TrySetResult();
            await watcher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Failed_reload_retries_without_advancing_applied_revision()
    {
        long saved = 3;
        int reloads = 0;
        var retryStarted = NewGate();
        var releaseRetry = NewGate();
        using var watcher = CreateWatcher(_ => Task.FromResult(Interlocked.Read(ref saved)), async token =>
        {
            var attempt = Interlocked.Increment(ref reloads);
            if (attempt == 2) throw new IOException("Synthetic runtime load failure.");
            if (attempt != 3) return;
            retryStarted.TrySetResult();
            await releaseRetry.Task.WaitAsync(token);
        });
        using var deadline = new CancellationTokenSource(Timeout);
        await watcher.StartAsync(deadline.Token);
        try
        {
            Assert.Equal(3, watcher.AppliedRevision);
            Interlocked.Exchange(ref saved, 7);
            await retryStarted.Task.WaitAsync(deadline.Token);
            Assert.Equal(3, watcher.AppliedRevision);
            releaseRetry.TrySetResult();
            await WaitForRevisionAsync(watcher, 7, deadline.Token);
            Assert.Equal(3, Volatile.Read(ref reloads));
        }
        finally
        {
            releaseRetry.TrySetResult();
            await watcher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Shutdown_cancels_and_waits_for_an_active_reload_without_acknowledging_it()
    {
        long saved = 10;
        int reloads = 0;
        var reloadStarted = NewGate();
        var cancellationObserved = NewGate();
        var releaseCleanup = NewGate();
        using var watcher = CreateWatcher(_ => Task.FromResult(Interlocked.Read(ref saved)), async token =>
        {
            if (Interlocked.Increment(ref reloads) == 1) return;
            reloadStarted.TrySetResult();
            try
            {
                await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                cancellationObserved.TrySetResult();
                await releaseCleanup.Task;
                throw;
            }
        });
        using var deadline = new CancellationTokenSource(Timeout);
        await watcher.StartAsync(deadline.Token);
        try
        {
            Interlocked.Exchange(ref saved, 11);
            await reloadStarted.Task.WaitAsync(deadline.Token);
            var stop = watcher.StopAsync(deadline.Token);
            await cancellationObserved.Task.WaitAsync(deadline.Token);
            Assert.False(stop.IsCompleted);
            Assert.Equal(10, watcher.AppliedRevision);
            releaseCleanup.TrySetResult();
            await stop.WaitAsync(deadline.Token);
            Assert.Equal(10, watcher.AppliedRevision);
        }
        finally
        {
            releaseCleanup.TrySetResult();
            await watcher.StopAsync(CancellationToken.None);
        }
    }

    private static GatewayReloadWatcher CreateWatcher(
        Func<CancellationToken, Task<long>> readSavedRevision,
        Func<CancellationToken, Task> reload)
        => new(static (initialReload, token) => initialReload(token), readSavedRevision, reload,
            NullLogger<GatewayReloadWatcher>.Instance, PollInterval);

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitForRevisionAsync(
        GatewayReloadWatcher watcher, long revision, CancellationToken cancellationToken)
    {
        while (watcher.AppliedRevision != revision)
            await Task.Delay(PollInterval, cancellationToken);
    }
}
