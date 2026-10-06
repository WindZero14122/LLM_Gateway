using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class RacePoolDragSessionStateTests
{
    [Fact]
    public void Session_transitions_once_from_press_to_drag_and_ignores_stale_tokens()
    {
        var state = new RacePoolDragSessionState();
        Assert.True(state.TryBeginPress(out var first));
        Assert.NotNull(first);

        Assert.Equal(RacePoolDragSessionPhase.Pressed, state.Phase);
        Assert.False(state.TryBeginDragging(first!, 3, 4, 8));
        Assert.Equal(RacePoolDragSessionPhase.Pressed, state.Phase);
        Assert.True(state.TryBeginDragging(first!, 5, 6.25, 8));
        Assert.False(state.TryBeginDragging(first!, 8, 0, 8));
        Assert.True(state.TryBeginSaving(first!));
        Assert.False(state.TryBeginSaving(first!));

        Assert.True(state.End(first!));
        Assert.True(state.TryBeginPress(out var second));
        Assert.NotEqual(first, second);
        Assert.False(state.IsCurrent(first!));
        Assert.True(state.IsCurrent(second!));
        Assert.False(state.End(first!));
        Assert.True(state.End(second!));
        Assert.Equal(RacePoolDragSessionPhase.Idle, state.Phase);
        Assert.Null(state.CurrentToken);
    }

    [Fact]
    public void Active_session_is_not_replaced_by_a_new_press()
    {
        var state = new RacePoolDragSessionState();
        Assert.True(state.TryBeginPress(out var oldToken));
        state.TryBeginDragging(oldToken!, 8, 0, 8);
        Assert.False(state.TryBeginPress(out var newToken));

        Assert.Null(newToken);
        Assert.True(state.IsCurrent(oldToken!));
        Assert.Equal(RacePoolDragSessionPhase.Dragging, state.Phase);

        Assert.True(state.End(oldToken!));
        Assert.Equal(RacePoolDragSessionPhase.Idle, state.Phase);
        Assert.False(state.IsCurrent(oldToken!));
    }

    [Fact]
    public void Empty_or_cancelled_session_cannot_start_drag()
    {
        var state = new RacePoolDragSessionState();
        Assert.True(state.TryBeginPress(out var token));
        Assert.True(state.End(token!));
        Assert.False(state.TryBeginDragging(token!, 8, 0, 8));
        Assert.False(state.TryBeginSaving(token!));
    }

    [Fact]
    public void Sub_threshold_moves_keep_the_session_pressable_until_the_threshold_is_crossed()
    {
        var state = new RacePoolDragSessionState();
        Assert.True(state.TryBeginPress(out var token));

        Assert.False(state.TryBeginDragging(token!, 1, 0, 8));
        Assert.False(state.TryBeginDragging(token!, 3, 0, 8));
        Assert.False(state.TryBeginDragging(token!, 7.99, 0, 8));
        Assert.Equal(RacePoolDragSessionPhase.Pressed, state.Phase);

        Assert.True(state.TryBeginDragging(token!, 8, 0, 8));
        Assert.Equal(RacePoolDragSessionPhase.Dragging, state.Phase);
    }

    [Fact]
    public void Active_session_rejects_a_new_press_until_it_is_finalized()
    {
        var state = new RacePoolDragSessionState();
        Assert.True(state.TryBeginPress(out var first));
        Assert.True(state.TryBeginDragging(first!, 8, 0, 8));

        Assert.False(state.TryBeginPress(out var rejected));
        Assert.Null(rejected);
        Assert.True(state.IsCurrent(first!));

        Assert.True(state.TryBeginSaving(first!));
        Assert.True(state.End(first!));
        Assert.True(state.TryBeginPress(out var second));
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Saving_phase_rejects_duplicate_save_and_allows_next_session()
    {
        var state = new RacePoolDragSessionState();
        Assert.True(state.TryBeginPress(out var token));
        Assert.True(state.TryBeginDragging(token!, 8, 0, 8));
        Assert.True(state.TryBeginSaving(token!));
        Assert.False(state.TryBeginSaving(token!));
        Assert.True(state.End(token!));
        Assert.Equal(RacePoolDragSessionPhase.Idle, state.Phase);
        Assert.Null(state.CurrentToken);
    }

    [Fact]
    public void Consecutive_completed_drags_do_not_leave_the_handle_locked()
    {
        var state = new RacePoolDragSessionState();

        for (var attempt = 0; attempt < 3; attempt++)
        {
            Assert.True(state.TryBeginPress(out var token));
            Assert.True(state.TryBeginDragging(token!, 8, 0, 8));
            Assert.True(state.TryBeginSaving(token!));
            Assert.True(state.End(token!));
            Assert.Equal(RacePoolDragSessionPhase.Idle, state.Phase);
        }
    }
}
