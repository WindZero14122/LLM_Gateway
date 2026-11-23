using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class CodexModelOrderDragRulesTests
{
    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(0, 1, 0)]
    [InlineData(0, 2, 1)]
    [InlineData(1, 3, 2)]
    [InlineData(2, 0, 0)]
    [InlineData(2, 2, 2)]
    public void ResolveTargetIndex_accounts_for_removal_before_insertion(int source, int insertion, int expected)
    {
        Assert.Equal(expected, CodexModelOrderDragRules.ResolveTargetIndex(source, insertion, 3));
    }

    [Fact]
    public void ResolveTargetIndex_keeps_virtualized_drop_within_visible_cards()
    {
        Assert.Equal(12, CodexModelOrderDragRules.ResolveTargetIndex(2, 200, 200, 12));
    }

    [Fact]
    public void ResolveTargetIndex_does_not_move_source_past_last_realized_card()
    {
        Assert.Equal(2, CodexModelOrderDragRules.ResolveTargetIndex(2, 3, 3, 2));
    }

    [Fact]
    public void ResolveTargetIndex_without_visible_containers_keeps_existing_fallback()
    {
        Assert.Equal(0, CodexModelOrderDragRules.ResolveTargetIndex(2, 0, 3, -1));
    }

    [Fact]
    public void MoveIndex_moves_first_item_one_position_down()
    {
        var items = new List<string> { "alpha", "beta", "gamma" };
        var target = CodexModelOrderDragRules.MoveToTargetIndex<string>(items, 0, 1);
        Assert.Equal(1, target);
        Assert.Equal(["beta", "alpha", "gamma"], items);
    }

    [Fact]
    public void MoveIndex_moves_items_without_losing_or_duplicating()
    {
        var items = new List<string> { "alpha", "beta", "gamma" };

        var target = CodexModelOrderDragRules.MoveIndex(items, 0, 2);

        Assert.Equal(1, target);
        Assert.Equal(["beta", "alpha", "gamma"], items);
    }

    [Fact]
    public void MoveIndex_at_unchanged_position_is_a_no_op()
    {
        var items = new List<string> { "alpha", "beta", "gamma" };

        var target = CodexModelOrderDragRules.MoveIndex(items, 1, 1);

        Assert.Equal(1, target);
        Assert.Equal(["alpha", "beta", "gamma"], items);
    }

    [Fact]
    public void MoveToTargetIndex_moves_first_item_down_in_non_generic_list()
    {
        System.Collections.ArrayList items = ["alpha", "beta", "gamma"];

        var target = CodexModelOrderDragRules.MoveToTargetIndex(items, 0, 1);

        Assert.Equal(1, target);
        Assert.Equal(["beta", "alpha", "gamma"], items.Cast<string>());
    }

    [Fact]
    public void MoveToTargetIndex_moves_last_item_up_in_non_generic_list()
    {
        System.Collections.ArrayList items = ["alpha", "beta", "gamma"];

        var target = CodexModelOrderDragRules.MoveToTargetIndex(items, 2, 0);

        Assert.Equal(0, target);
        Assert.Equal(["gamma", "alpha", "beta"], items.Cast<string>());
    }

    [Theory]
    [InlineData(10, 200, -16)]
    [InlineData(100, 200, 0)]
    [InlineData(190, 200, 16)]
    [InlineData(1, 96, 0)]
    [InlineData(-1, 200, 0)]
    [InlineData(201, 200, 0)]
    public void ScrollDelta_only_activates_inside_vertical_edges(double pointerY, double viewportHeight, int expected)
    {
        Assert.Equal(expected, CodexModelOrderDragRules.ScrollDelta(pointerY, viewportHeight));
    }
}
