namespace LLMGateway.Server.ProgressChecks;

public enum ProgressCheckState
{
    Stopped,
    Armed,
    Stopping
}

public sealed class ProgressCheckLease
{
    private readonly Func<Func<string, Task>, Task<bool>> _begin;

    private readonly Func<Func<Task>, Task<bool>> _continue;

    internal ProgressCheckLease(Func<Func<string, Task>, Task<bool>> begin, Func<Func<Task>, Task<bool>> continueAction)
    {
        _begin = begin;
        _continue = continueAction;
    }

    /// <summary>Launch the deferred click only while this tick still owns the running timer.</summary>
    public Task<bool> TryContinueAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return _continue(action);
    }

    /// <summary>
    /// After checking the destination on its owning UI thread, start the actual operation
    /// synchronously in <paramref name="begin"/> and return its real completion task.
    /// Do not dispatch again or make cancellation detach it from the underlying operation.
    /// Returns false if this tick was revoked or already used.
    /// </summary>
    public Task<bool> TryBeginAsync(Func<string, Task> begin)
    {
        ArgumentNullException.ThrowIfNull(begin);
        return _begin(begin);
    }
}

/// <summary>A desktop-owned, non-persistent timer. Only the supplied UI adapter can send.</summary>
public sealed class ProgressCheckController(TimeProvider? timeProvider = null)
{
    public static TimeSpan MinimumInterval { get; } = TimeSpan.FromSeconds(10);
    public static TimeSpan MaximumInterval { get; } = TimeSpan.FromDays(1);
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(3);
    private const string Message = "\u68C0\u67E5\u8FDB\u5EA6";
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private Run? _run;
    private TaskCompletionSource? _inFlight;

    public ProgressCheckState State
    {
        get
        {
            lock (_gate)
            {
                return _run is not null ? ProgressCheckState.Armed
                    : _inFlight is not null ? ProgressCheckState.Stopping
                    : ProgressCheckState.Stopped;
            }
        }
    }

    public bool TryArm(TimeSpan interval, Func<ProgressCheckLease, CancellationToken, Task> attempt)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        if (interval < MinimumInterval || interval > MaximumInterval)
        {
            throw new ArgumentOutOfRangeException(nameof(interval), interval,
                "Progress check interval must be from 10 seconds to 24 hours.");
        }

        Run run;
        lock (_gate)
        {
            if (_run is not null || _inFlight is not null)
                return false;

            _run = run = new Run();
        }

        _ = RunAsync(run, interval, attempt);
        return true;
    }

    public async Task<ProgressCheckState> StopAsync(CancellationToken cancellationToken = default)
    {
        Task? inFlight;
        lock (_gate)
        {
            if (_run is { } run)
                DisarmLocked(run);

            inFlight = _inFlight?.Task;
        }

        if (inFlight is null)
            return ProgressCheckState.Stopped;

        try
        {
            await inFlight.WaitAsync(StopWait, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return ProgressCheckState.Stopping;
        }

        return ProgressCheckState.Stopped;
    }

    private async Task RunAsync(Run run, TimeSpan interval, Func<ProgressCheckLease, CancellationToken, Task> attempt)
    {
        try
        {
            while (true)
            {
                await Task.Delay(interval, _timeProvider, run.Cancellation.Token).ConfigureAwait(false);
                var tick = new Tick();
                var lease = new ProgressCheckLease(
                    begin => TryBeginAsync(run, tick, begin),
                    action => TryContinueAsync(run, tick, action));
                try
                {
                    lock (_gate)
                    {
                        if (!ReferenceEquals(_run, run))
                            return;

                        run.Tick = tick;
                    }

                    await attempt(lease, run.Cancellation.Token).ConfigureAwait(false);
                }
                finally
                {
                    Task? pending;
                    lock (_gate)
                    {
                        run.Tick = null;
                        pending = tick.Completion?.Task;
                    }

                    // Even if an adapter forgets to await its send, no next tick can overlap it.
                    if (pending is not null)
                        await pending.ConfigureAwait(false);
                }
            }
        }
        catch (Exception)
        {
            // A caller's dispatcher or browser may have disappeared. Disarm rather than retry.
        }
        finally
        {
            Task cancellation;
            lock (_gate)
            {
                DisarmLocked(run);
                cancellation = run.CancellationCompletion;
            }

            try
            {
                await cancellation.ConfigureAwait(false);
            }
            catch (AggregateException)
            {
                // A desktop cancellation callback must not fault the background loop.
            }
            catch (Exception)
            {
                // CancelAsync may surface a callback's exception directly.
            }

            run.Cancellation.Dispose();
        }
    }

    private Task<bool> TryBeginAsync(Run run, Tick tick, Func<string, Task> begin)
    {
        TaskCompletionSource settlement;
        Task action;
        lock (_gate)
        {
            if (!ReferenceEquals(_run, run) || !ReferenceEquals(run.Tick, tick) ||
                tick.Completion is not null || _inFlight is not null)
            {
                return Task.FromResult(false);
            }

            _inFlight = tick.Completion = settlement =
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                // This single synchronous launch and Stop share the same linearization point.
                action = begin(Message) ?? throw new InvalidOperationException("The desktop operation returned no completion task.");
            }
            catch (Exception exception)
            {
                action = Task.FromException(exception);
            }
        }

        return SettleAsync(run, settlement, action);
    }

    private async Task<bool> TryContinueAsync(Run run, Tick tick, Func<Task> launch)
    {
        Task action;
        lock (_gate)
        {
            if (!ReferenceEquals(_run, run) || !ReferenceEquals(run.Tick, tick) ||
                tick.Completion is null || !ReferenceEquals(_inFlight, tick.Completion) || tick.Continued)
                return false;

            tick.Continued = true;
            action = launch();
        }

        await action.ConfigureAwait(false);
        return true;
    }

    private async Task<bool> SettleAsync(Run run, TaskCompletionSource settlement, Task action)
    {
        try
        {
            await action.ConfigureAwait(false);
            return true;
        }
        catch
        {
            lock (_gate)
                DisarmLocked(run);

            throw;
        }
        finally
        {
            lock (_gate)
            {
                _inFlight = null;
                settlement.SetResult();
            }
        }
    }

    private void DisarmLocked(Run run)
    {
        if (!ReferenceEquals(_run, run))
            return;

        _run = null;
        run.CancellationCompletion = run.Cancellation.CancelAsync();
    }

    private sealed class Run
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public Task CancellationCompletion { get; set; } = Task.CompletedTask;
        public Tick? Tick { get; set; }
    }

    private sealed class Tick
    {
        public TaskCompletionSource? Completion { get; set; }
        public bool Continued { get; set; }
    }
}
