using System.Threading.Channels;
using LLMGateway.Server.ProgressChecks;

namespace LLMGateway.Tests;

public sealed class ProgressCheckControllerTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Stop_before_first_tick_does_not_call_the_adapter()
    {
        var clock = new StepClock();
        var controller = new ProgressCheckController(clock);
        var attempts = 0;
        Assert.True(controller.TryArm(Interval, (_, _) =>
        {
            Interlocked.Increment(ref attempts);
            return Task.CompletedTask;
        }));
        var scheduled = await clock.NextTimerAsync(Interval);

        Assert.Equal(ProgressCheckState.Stopped, await controller.StopAsync());
        Assert.Equal(ProgressCheckState.Stopped, await controller.StopAsync());
        scheduled.Fire();
        Assert.Equal(0, Volatile.Read(ref attempts));
    }

    [Fact]
    public async Task Stop_revokes_a_queued_UI_tick_even_if_it_executes_after_rearming()
    {
        var clock = new StepClock();
        var controller = new ProgressCheckController(clock);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var begins = 0;

        Assert.True(controller.TryArm(Interval, async (lease, _) =>
        {
            entered.SetResult();
            await dispatch.Task;
            result.SetResult(await lease.TryBeginAsync(_ =>
            {
                Interlocked.Increment(ref begins);
                return Task.CompletedTask;
            }));
        }));
        Assert.True((await clock.NextTimerAsync(Interval)).Fire());
        await entered.Task.WaitAsync(Deadline);

        Assert.Equal(ProgressCheckState.Stopped, await controller.StopAsync());
        Assert.True(controller.TryArm(Interval, (_, _) => Task.CompletedTask));
        dispatch.SetResult();
        Assert.False(await result.Task.WaitAsync(Deadline));
        Assert.Equal(0, Volatile.Read(ref begins));
        Assert.Equal(ProgressCheckState.Stopped, await controller.StopAsync());
    }

    [Fact]
    public async Task Stop_waits_for_a_committed_operation_then_prevents_a_second_send()
    {
        var clock = new StepClock();
        var controller = new ProgressCheckController(clock);
        var entered = new TaskCompletionSource<ProgressCheckLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var actualAction = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? message = null;
        Assert.True(controller.TryArm(Interval, (lease, _) => lease.TryBeginAsync(text =>
        {
            message = text;
            entered.SetResult(lease);
            return actualAction.Task;
        })));
        Assert.True((await clock.NextTimerAsync(Interval)).Fire());
        var lease = await entered.Task.WaitAsync(Deadline);
        Assert.Equal("\u68C0\u67E5\u8FDB\u5EA6", message);

        var stopping = controller.StopAsync();
        Assert.False(stopping.IsCompleted);
        Assert.Equal(ProgressCheckState.Stopping, controller.State);
        Assert.False(controller.TryArm(Interval, (_, _) => Task.CompletedTask));
        Assert.False(await lease.TryBeginAsync(_ => throw new InvalidOperationException("A revoked action was executed.")));
        Assert.False(await lease.TryContinueAsync(() => throw new InvalidOperationException("A deferred click ran after stop.")));
        actualAction.SetResult();
        Assert.Equal(ProgressCheckState.Stopped, await stopping.WaitAsync(Deadline));
        Assert.Equal(ProgressCheckState.Stopped, controller.State);
    }

    [Fact]
    public async Task Stop_timeout_and_client_cancellation_never_claim_pending_send_is_stopped()
    {
        var clock = new StepClock();
        var controller = new ProgressCheckController(clock);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actualAction = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(controller.TryArm(Interval, (lease, _) => lease.TryBeginAsync(_ =>
        {
            entered.SetResult();
            return actualAction.Task;
        })));
        Assert.True((await clock.NextTimerAsync(Interval)).Fire());
        await entered.Task.WaitAsync(Deadline);

        using var cancelled = new CancellationTokenSource();
        var cancelledStop = controller.StopAsync(cancelled.Token);
        await clock.NextTimerAsync(TimeSpan.FromSeconds(3));
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelledStop.WaitAsync(Deadline));
        Assert.Equal(ProgressCheckState.Stopping, controller.State);

        var stopping = controller.StopAsync();
        Assert.True((await clock.NextTimerAsync(TimeSpan.FromSeconds(3))).Fire());
        Assert.Equal(ProgressCheckState.Stopping, await stopping.WaitAsync(Deadline));

        var completed = controller.StopAsync();
        actualAction.SetResult();
        Assert.Equal(ProgressCheckState.Stopped, await completed.WaitAsync(Deadline));
    }

    [Fact]
    public async Task One_launch_per_tick_and_no_catch_up_even_if_host_adapter_does_not_await_action()
    {
        var clock = new StepClock();
        var controller = new ProgressCheckController(clock);
        var begins = 0;
        var actualAction = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(controller.TryArm(Interval, async (lease, ct) =>
        {
            if (Volatile.Read(ref begins) != 0)
            {
                nextEntered.TrySetResult();
                return;
            }

            _ = lease.TryBeginAsync(_ =>
            {
                Interlocked.Increment(ref begins);
                return actualAction.Task;
            });
            firstFinished.SetResult(await lease.TryBeginAsync(_ => throw new InvalidOperationException("Two actions in one tick.")));
        }));
        Assert.True((await clock.NextTimerAsync(Interval)).Fire());
        Assert.False(await firstFinished.Task.WaitAsync(Deadline));
        Assert.False(clock.HasNextTimer);
        actualAction.SetResult();
        Assert.True((await clock.NextTimerAsync(Interval)).Fire());
        await nextEntered.Task.WaitAsync(Deadline);
        Assert.Equal(1, Volatile.Read(ref begins));
        Assert.Equal(ProgressCheckState.Stopped, await controller.StopAsync());
    }

    [Fact]
    public async Task An_adapter_can_skip_unsafe_ticks_without_queuing_any_send()
    {
        var clock = new StepClock();
        var controller = new ProgressCheckController(clock);
        var captured = new TaskCompletionSource<ProgressCheckLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(controller.TryArm(Interval, (lease, _) =>
        {
            captured.TrySetResult(lease);
            return Task.CompletedTask;
        }));
        Assert.True((await clock.NextTimerAsync(Interval)).Fire());
        var expiredLease = await captured.Task.WaitAsync(Deadline);
        await clock.NextTimerAsync(Interval);
        Assert.False(await expiredLease.TryBeginAsync(_ => throw new InvalidOperationException("Expired tick was executed.")));
        Assert.Equal(ProgressCheckState.Stopped, await controller.StopAsync());
    }

    [Fact]
    public async Task Faulted_browser_operation_disarms_instead_of_retrying()
    {
        var clock = new StepClock();
        var controller = new ProgressCheckController(clock);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(controller.TryArm(Interval, async (lease, _) =>
        {
            try
            {
                await lease.TryBeginAsync(_ => Task.FromException(new InvalidOperationException("Unknown dispatch outcome.")));
            }
            catch (InvalidOperationException)
            {
                observed.SetResult();
            }
        }));
        Assert.True((await clock.NextTimerAsync(Interval)).Fire());
        await observed.Task.WaitAsync(Deadline);
        Assert.Equal(ProgressCheckState.Stopped, controller.State);
        Assert.False(clock.HasNextTimer);
    }

    private sealed class StepClock : TimeProvider
    {
        private readonly Channel<StepTimer> _scheduled = Channel.CreateUnbounded<StepTimer>();
        public bool HasNextTimer => _scheduled.Reader.TryPeek(out _);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new StepTimer(callback, state, dueTime);
            if (!_scheduled.Writer.TryWrite(timer))
                throw new InvalidOperationException("Could not capture a timer.");
            return timer;
        }

        public async Task<StepTimer> NextTimerAsync(TimeSpan expected)
        {
            using var deadline = new CancellationTokenSource(Deadline);
            var timer = await _scheduled.Reader.ReadAsync(deadline.Token);
            Assert.Equal(expected, timer.DueTime);
            return timer;
        }
    }

    private sealed class StepTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
    {
        private int _done;
        public TimeSpan DueTime { get; } = dueTime;

        public bool Fire()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0)
                return false;
            callback(state);
            return true;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => Interlocked.Exchange(ref _done, 1);
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
