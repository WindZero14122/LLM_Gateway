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
        Assert.False(state.TryBeginStarting(first, 3, 4, 8));
        Assert.Equal(RacePoolDragSessionPhase.Pressed, state.Phase);
        Assert.True(state.TryBeginStarting(first, 5, 6.25, 8));
        Assert.False(state.TryBeginStarting(first, 8, 0, 8));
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
        state.TryBeginStarting(oldToken, 8, 0, 8);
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
        Assert.False(state.TryBeginStarting(token, 8, 0, 8));
        Assert.False(state.TryBeginDragging(token));
    }

    [Fact]
    public void Sub_threshold_moves_keep_the_session_pressable_until_the_threshold_is_crossed()
    {
        var state = new RacePoolDragSessionState();
        var token = state.BeginPress();

        Assert.False(state.TryBeginStarting(token, 1, 0, 8));
        Assert.False(state.TryBeginStarting(token, 3, 0, 8));
        Assert.False(state.TryBeginStarting(token, 7.99, 0, 8));
        Assert.Equal(RacePoolDragSessionPhase.Pressed, state.Phase);

        Assert.True(state.TryBeginStarting(token, 8, 0, 8));
        Assert.Equal(RacePoolDragSessionPhase.Starting, state.Phase);
    }
}
