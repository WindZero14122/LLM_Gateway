using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class RacePoolDragSessionStateTests
{
    [Fact]
    public void Session_transitions_once_from_press_to_drag_and_ignores_stale_tokens()
    {
        var state = new RacePoolDragSessionState();
        var first = state.BeginPress();

        Assert.Equal(RacePoolDragSessionPhase.Pressed, state.Phase);
        Assert.True(state.TryBeginStarting(first));
        Assert.False(state.TryBeginStarting(first));
        Assert.True(state.TryBeginDragging(first));
        Assert.False(state.TryBeginDragging(first));

        var second = state.BeginPress();
        Assert.NotEqual(first, second);
        Assert.False(state.IsCurrent(first));
        Assert.True(state.IsCurrent(second));
        Assert.False(state.End(first));
        Assert.True(state.End(second));
        Assert.Equal(RacePoolDragSessionPhase.Idle, state.Phase);
        Assert.Null(state.CurrentToken);
    }

    [Fact]
    public void Ending_old_session_cannot_clear_new_session()
    {
        var state = new RacePoolDragSessionState();
        var oldToken = state.BeginPress();
        state.TryBeginStarting(oldToken);
        var newToken = state.BeginPress();

        Assert.False(state.End(oldToken));
        Assert.True(state.IsCurrent(newToken));
        Assert.Equal(RacePoolDragSessionPhase.Pressed, state.Phase);
    }

    [Fact]
    public void Empty_or_cancelled_session_cannot_start_drag()
    {
        var state = new RacePoolDragSessionState();
        var token = state.BeginPress();
        Assert.True(state.End(token));
        Assert.False(state.TryBeginStarting(token));
        Assert.False(state.TryBeginDragging(token));
    }
}
