namespace LLMGateway.App;

public enum ProviderAutoSaveAction
{
    Ignore,
    Retry,
    Save
}

public readonly record struct ProviderAutoSaveState(
    bool IsVisible,
    bool HasPendingChanges,
    bool IsBlocked,
    bool HasTransientBlocker);

public static class ProviderAutoSaveStateMachine
{
    public static ProviderAutoSaveAction OnDebounceElapsed(ProviderAutoSaveState state)
    {
        if (!state.IsVisible || !state.HasPendingChanges || state.IsBlocked)
            return ProviderAutoSaveAction.Ignore;

        return state.HasTransientBlocker
            ? ProviderAutoSaveAction.Retry
            : ProviderAutoSaveAction.Save;
    }
}
