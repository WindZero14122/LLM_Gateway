using LLMGateway.Infrastructure.Usage;

namespace LLMGateway.Tests;

public sealed class UsagePageQuerySchedulerTests
{
    [Fact]
    public async Task Run_latest_cancels_the_previous_request_of_the_same_kind()
    {
        var scheduler = new UsagePageQueryScheduler();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = scheduler.RunLatestAsync(UsagePageQueryKind.Overview, async cancellationToken =>
        {
            firstStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 1;
        });
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = scheduler.RunLatestAsync(UsagePageQueryKind.Overview, _ => Task.FromResult(2));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(2, await second.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Scheduler_allows_only_one_query_to_run_and_discards_cancelled_pending_work()
    {
        var scheduler = new UsagePageQueryScheduler();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var maximumActive = 0;

        async Task<int> TrackWorkAsync(int value, CancellationToken cancellationToken)
        {
            var current = Interlocked.Increment(ref active);
            UpdateMaximum(ref maximumActive, current);
            try
            {
                if (value == 1)
                {
                    firstStarted.SetResult();
                    await releaseFirst.Task.WaitAsync(cancellationToken);
                }

                return value;
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }

        var first = scheduler.RunLatestAsync(
            UsagePageQueryKind.Overview,
            token => TrackWorkAsync(1, token));
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stalePending = scheduler.RunLatestAsync(
            UsagePageQueryKind.Heatmap,
            token => TrackWorkAsync(2, token));
        var latestPending = scheduler.RunLatestAsync(
            UsagePageQueryKind.Heatmap,
            token => TrackWorkAsync(3, token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stalePending);
        releaseFirst.SetResult();
        Assert.Equal(1, await first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(3, await latestPending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, maximumActive);
    }

    [Fact]
    public async Task Cancel_all_cancels_the_active_work()
    {
        var scheduler = new UsagePageQueryScheduler();
        var workStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = scheduler.RunLatestAsync(UsagePageQueryKind.Search, async cancellationToken =>
        {
            workStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return true;
        });
        await workStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        scheduler.CancelAll();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
    }

    private static void UpdateMaximum(ref int maximum, int value)
    {
        var current = Volatile.Read(ref maximum);
        while (value > current)
        {
            var observed = Interlocked.CompareExchange(ref maximum, value, current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }
}
