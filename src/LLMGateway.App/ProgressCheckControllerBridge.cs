using LLMGateway.Server.ProgressChecks;

namespace LLMGateway.App;

internal sealed class ProgressCheckControllerBridge : ISidebarProgressCheckController
{
    private readonly ProgressCheckController _inner;

    public ProgressCheckControllerBridge(ProgressCheckController inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    public SidebarProgressCheckState State => MapState(_inner.State);

    public bool TryArm(TimeSpan interval, Func<ISidebarProgressCheckLease, CancellationToken, Task> attempt)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        return _inner.TryArm(interval, (lease, ct) => attempt(new LeaseAdapter(lease), ct));
    }

    public async Task<SidebarProgressCheckState> StopAsync(CancellationToken cancellationToken = default)
        => MapState(await _inner.StopAsync(cancellationToken).ConfigureAwait(false));

    private static SidebarProgressCheckState MapState(ProgressCheckState state) => state switch
    {
        ProgressCheckState.Stopped => SidebarProgressCheckState.Stopped,
        ProgressCheckState.Armed => SidebarProgressCheckState.Armed,
        ProgressCheckState.Stopping => SidebarProgressCheckState.Stopping,
        _ => SidebarProgressCheckState.Stopped
    };

    private sealed class LeaseAdapter(ProgressCheckLease inner) : ISidebarProgressCheckLease
    {
        public Task<bool> TryBeginAsync(Func<string, Task> begin) => inner.TryBeginAsync(begin);
        public Task<bool> TryContinueAsync(Func<Task> action) => inner.TryContinueAsync(action);
    }
}
