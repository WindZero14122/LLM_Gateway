using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class ProviderAutoSaveStateMachineTests
{
    [Fact]
    public void Debounce_elapsed_saves_pending_provider_changes_even_while_input_remains_focused()
    {
        var state = new ProviderAutoSaveState(
            IsVisible: true,
            HasPendingChanges: true,
            IsBlocked: false,
            HasTransientBlocker: false);

        Assert.Equal(ProviderAutoSaveAction.Save, ProviderAutoSaveStateMachine.OnDebounceElapsed(state));
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void Debounce_elapsed_ignores_hidden_clean_or_blocked_provider_state(
        bool isVisible,
        bool hasPendingChanges,
        bool isBlocked)
    {
        var state = new ProviderAutoSaveState(isVisible, hasPendingChanges, isBlocked, HasTransientBlocker: false);

        Assert.Equal(ProviderAutoSaveAction.Ignore, ProviderAutoSaveStateMachine.OnDebounceElapsed(state));
    }

    [Fact]
    public void Debounce_elapsed_retries_while_a_transient_provider_operation_is_active()
    {
        var state = new ProviderAutoSaveState(
            IsVisible: true,
            HasPendingChanges: true,
            IsBlocked: false,
            HasTransientBlocker: true);

        Assert.Equal(ProviderAutoSaveAction.Retry, ProviderAutoSaveStateMachine.OnDebounceElapsed(state));
    }
}
