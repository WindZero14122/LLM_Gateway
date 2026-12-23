namespace LLMGateway.App;

public enum SidebarTabDragPhase
{
    Idle = 0,
    PendingHold = 1,
    Dragging = 2
}

public enum SidebarTabMoveAction
{
    None = 0,
    CancelHold = 1,
    UpdateDrag = 2
}

public enum SidebarTabDragReleaseKind
{
    None = 0,
    OrdinaryClick = 1,
    CommitReorder = 2,
    CancelDrag = 3
}

public readonly record struct SidebarTabDragReleaseResult(
    SidebarTabDragReleaseKind Kind,
    int SourceIndex,
    int TargetIndex);

public static class SidebarTabStripLogic
{
    public const string HiddenSettingKey = "Inspiration.HiddenTabs";

    public static HashSet<SidebarTab> ParseHidden(string? value)
    {
        var hidden = new HashSet<SidebarTab>();
        foreach (var id in (value ?? "").Split(','))
            if (TryParseId(id, out var tab)) hidden.Add(tab);
        if (hidden.Count == DefaultOrder.Count) hidden.Clear();
        return hidden;
    }

    // Retain only the user's pending per-tab changes, picking up unrelated saved changes from sync.
    public static HashSet<SidebarTab> RebaseHiddenEdits(IReadOnlySet<SidebarTab> shownBaseline,
        IReadOnlySet<SidebarTab> draft, IReadOnlySet<SidebarTab> newlySaved)
        => DefaultOrder.Where(tab => draft.Contains(tab) != shownBaseline.Contains(tab)
            ? draft.Contains(tab) : newlySaved.Contains(tab)).ToHashSet();

    public static SidebarTab ResolveVisibleTab(IEnumerable<SidebarTab> order,
        IReadOnlySet<SidebarTab> hidden, SidebarTab selected)
    {
        var available = NormalizeOrder(order).Where(tab => !hidden.Contains(tab)).ToArray();
        if (available.Length == 0) return DefaultOrder[0];
        return available.Contains(selected) ? selected : available[0];
    }

    public static SidebarTab[]? MoveVisibleAdjacent(IEnumerable<SidebarTab> order,
        IReadOnlySet<SidebarTab> hidden, SidebarTab selected, int offset)
    {
        if (offset is not (-1 or 1) || hidden.Contains(selected)) return null;
        var result = NormalizeOrder(order);
        var index = Array.IndexOf(result, selected);
        if (index < 0) return null;
        for (var next = index + offset; next >= 0 && next < result.Length; next += offset)
        {
            if (hidden.Contains(result[next])) continue;
            (result[next], result[index]) = (result[index], result[next]);
            return result;
        }
        return null;
    }

    public const string OrderSettingKey = "Inspiration.TabOrder";
    public const double FixedTabWidthDip = 62.0;
    public const double TabHeightDip = 32.0;
    public const double TabSpacingDip = 4.0;
    public const double DropIndicatorWidthDip = 2.0;
    public const int LongPressHoldMilliseconds = 280;
    public const double HoldCancelDistanceDip = 8.0;
    public const double EdgeScrollZoneDip = 28.0;
    public const double EdgeScrollStepDip = 12.0;

    public static IReadOnlyList<SidebarTab> DefaultOrder { get; } =
    [
        SidebarTab.Inspiration,
        SidebarTab.Files,
        SidebarTab.Cost,
        SidebarTab.Browser,
        SidebarTab.Terminal,
        SidebarTab.Tasks,
        SidebarTab.Git
    ];

    internal static double PageSlideOffset(
        SidebarTab[] order, SidebarTab previous, SidebarTab next, double width, bool animationsEnabled)
    {
        if (!animationsEnabled || previous == next || !double.IsFinite(width) || width <= 0) return 0;
        var from = Array.IndexOf(order, previous);
        var to = Array.IndexOf(order, next);
        if (from < 0 || to < 0) return 0;
        return Math.Sign(to - from) * Math.Min(width * 0.20, 96);
    }

    public static string ToId(SidebarTab tab) => tab switch
    {
        SidebarTab.Inspiration => "inspiration",
        SidebarTab.Files => "files",
        SidebarTab.Cost => "cost",
        SidebarTab.Browser => "browser",
        SidebarTab.Terminal => "terminal",
        SidebarTab.Tasks => "tasks",
        SidebarTab.Git => "git",
        _ => throw new ArgumentOutOfRangeException(nameof(tab), tab, "Unknown sidebar tab.")
    };

    public static bool TryParseId(string? id, out SidebarTab tab)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            switch (id.Trim().ToLowerInvariant())
            {
                case "inspiration":
                    tab = SidebarTab.Inspiration;
                    return true;
                case "files":
                    tab = SidebarTab.Files;
                    return true;
                case "cost":
                    tab = SidebarTab.Cost;
                    return true;
                case "browser":
                    tab = SidebarTab.Browser;
                    return true;
                case "terminal":
                    tab = SidebarTab.Terminal;
                    return true;
                case "tasks":
                    tab = SidebarTab.Tasks;
                    return true;
                case "git":
                    tab = SidebarTab.Git;
                    return true;
            }
        }

        tab = default;
        return false;
    }

    public static string GetLabel(SidebarTab tab) => tab switch
    {
        SidebarTab.Inspiration => "灵感",
        SidebarTab.Files => "文件",
        SidebarTab.Cost => "成本",
        SidebarTab.Browser => "浏览器",
        SidebarTab.Terminal => "终端",
        SidebarTab.Tasks => "任务",
        SidebarTab.Git => "Git",
        _ => string.Empty
    };

    public static SidebarTab[] NormalizeOrder(IEnumerable<SidebarTab>? order)
    {
        var result = new List<SidebarTab>(DefaultOrder.Count);
        var seen = new HashSet<SidebarTab>();
        if (order is not null)
        {
            foreach (var tab in order)
            {
                if (Enum.IsDefined(tab) && seen.Add(tab))
                    result.Add(tab);
            }
        }

        foreach (var fallback in DefaultOrder)
        {
            if (seen.Add(fallback))
                result.Add(fallback);
        }

        return [.. result];
    }

    public static SidebarTab[] ParseOrder(string? serialized)
    {
        if (string.IsNullOrWhiteSpace(serialized))
            return [.. DefaultOrder];

        var parsed = new List<SidebarTab>(DefaultOrder.Count);
        foreach (var token in serialized.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (TryParseId(token, out var tab))
                parsed.Add(tab);
        }

        return NormalizeOrder(parsed);
    }

    public static string SerializeOrder(IEnumerable<SidebarTab>? order)
        => string.Join('|', NormalizeOrder(order).Select(ToId));

    public static SidebarTab[] Move(IReadOnlyList<SidebarTab> order, int fromIndex, int toIndex)
    {
        ArgumentNullException.ThrowIfNull(order);
        var normalized = NormalizeOrder(order);
        if (fromIndex < 0 || fromIndex >= normalized.Length ||
            toIndex < 0 || toIndex >= normalized.Length ||
            fromIndex == toIndex)
        {
            return normalized;
        }

        var list = normalized.ToList();
        var moved = list[fromIndex];
        list.RemoveAt(fromIndex);
        list.Insert(toIndex, moved);
        return [.. list];
    }

    public static double ComputeStripWidth(
        int tabCount,
        double tabWidth = FixedTabWidthDip,
        double tabSpacing = TabSpacingDip)
    {
        if (tabCount <= 0) return 0;
        return tabCount * tabWidth + (tabCount - 1) * tabSpacing;
    }

    public static bool NeedsHorizontalScroll(
        double viewportWidthDip,
        int tabCount,
        double tabWidth = FixedTabWidthDip,
        double tabSpacing = TabSpacingDip)
        => double.IsFinite(viewportWidthDip) && viewportWidthDip > 0 &&
           ComputeStripWidth(tabCount, tabWidth, tabSpacing) > viewportWidthDip + 0.5;

    public static int CalculateInsertionSlot(
        double pointerXInStrip,
        int tabCount,
        double tabWidth = FixedTabWidthDip,
        double tabSpacing = TabSpacingDip)
    {
        if (tabCount <= 0 || !double.IsFinite(pointerXInStrip))
            return 0;

        var step = tabWidth + tabSpacing;
        for (var i = 0; i < tabCount; i++)
        {
            var midpoint = i * step + tabWidth / 2.0;
            if (pointerXInStrip < midpoint)
                return i;
        }

        return tabCount;
    }

    public static int CalculateTargetIndex(int sourceIndex, int insertionSlot, int tabCount)
    {
        if (tabCount <= 0) return 0;
        var clampedSource = Math.Clamp(sourceIndex, 0, tabCount - 1);
        var clampedSlot = Math.Clamp(insertionSlot, 0, tabCount);
        var target = clampedSlot > clampedSource ? clampedSlot - 1 : clampedSlot;
        return Math.Clamp(target, 0, tabCount - 1);
    }

    public static double CalculateDropIndicatorOffsetX(
        int insertionSlot,
        int tabCount,
        double tabWidth = FixedTabWidthDip,
        double tabSpacing = TabSpacingDip,
        double indicatorWidth = DropIndicatorWidthDip)
    {
        if (tabCount <= 0) return 0;
        var clampedSlot = Math.Clamp(insertionSlot, 0, tabCount);
        if (clampedSlot == 0) return 0;
        if (clampedSlot >= tabCount)
            return Math.Max(0, ComputeStripWidth(tabCount, tabWidth, tabSpacing) - indicatorWidth);

        var step = tabWidth + tabSpacing;
        return Math.Max(0, clampedSlot * step - (tabSpacing + indicatorWidth) / 2.0);
    }

    public static double CalculateEdgeAutoScrollDelta(
        double pointerXInViewport,
        double viewportWidthDip,
        double scrollableWidthDip)
    {
        if (!double.IsFinite(pointerXInViewport) || !double.IsFinite(viewportWidthDip) ||
            !double.IsFinite(scrollableWidthDip) || scrollableWidthDip <= 0 || viewportWidthDip <= 0)
            return 0;

        if (pointerXInViewport >= 0 && pointerXInViewport < EdgeScrollZoneDip)
            return -EdgeScrollStepDip;

        if (pointerXInViewport <= viewportWidthDip && pointerXInViewport > viewportWidthDip - EdgeScrollZoneDip)
            return EdgeScrollStepDip;

        return 0;
    }
}

public sealed class SidebarTabDragStateMachine
{
    private SidebarTab? _suppressedClickTab;

    public SidebarTabDragPhase Phase { get; private set; } = SidebarTabDragPhase.Idle;
    public SidebarTab ActiveTab { get; private set; }
    public uint ActivePointerId { get; private set; }
    public int SourceIndex { get; private set; } = -1;
    public int InsertionSlot { get; private set; } = -1;
    public int TargetIndex { get; private set; } = -1;
    public double PressX { get; private set; }
    public double PressY { get; private set; }

    public bool OnPointerPressed(SidebarTab tab, int sourceIndex, uint pointerId, double pressX, double pressY)
    {
        _suppressedClickTab = null;
        if (Phase != SidebarTabDragPhase.Idle || sourceIndex < 0)
            return false;

        Phase = SidebarTabDragPhase.PendingHold;
        ActiveTab = tab;
        ActivePointerId = pointerId;
        SourceIndex = sourceIndex;
        InsertionSlot = sourceIndex;
        TargetIndex = sourceIndex;
        PressX = pressX;
        PressY = pressY;
        return true;
    }

    public bool OnHoldElapsed()
    {
        if (Phase != SidebarTabDragPhase.PendingHold)
            return false;

        Phase = SidebarTabDragPhase.Dragging;
        _suppressedClickTab = ActiveTab;
        return true;
    }

    public SidebarTabMoveAction OnPointerMoved(
        uint pointerId,
        double xInHeader,
        double yInHeader,
        double pointerXInStrip,
        int tabCount)
    {
        if (Phase == SidebarTabDragPhase.Idle || ActivePointerId != pointerId)
            return SidebarTabMoveAction.None;

        if (Phase == SidebarTabDragPhase.PendingHold)
        {
            var dx = xInHeader - PressX;
            var dy = yInHeader - PressY;
            if (dx * dx + dy * dy > SidebarTabStripLogic.HoldCancelDistanceDip * SidebarTabStripLogic.HoldCancelDistanceDip)
            {
                ResetIdle();
                return SidebarTabMoveAction.CancelHold;
            }

            return SidebarTabMoveAction.None;
        }

        InsertionSlot = SidebarTabStripLogic.CalculateInsertionSlot(pointerXInStrip, tabCount);
        TargetIndex = SidebarTabStripLogic.CalculateTargetIndex(SourceIndex, InsertionSlot, tabCount);
        return SidebarTabMoveAction.UpdateDrag;
    }

    public SidebarTabDragReleaseResult OnPointerReleased(uint pointerId)
    {
        if (Phase == SidebarTabDragPhase.Idle || ActivePointerId != pointerId)
            return new SidebarTabDragReleaseResult(SidebarTabDragReleaseKind.None, -1, -1);

        if (Phase == SidebarTabDragPhase.PendingHold)
        {
            ResetIdle();
            return new SidebarTabDragReleaseResult(SidebarTabDragReleaseKind.OrdinaryClick, -1, -1);
        }

        var source = SourceIndex;
        var target = TargetIndex;
        var tab = ActiveTab;
        ResetIdle();
        _suppressedClickTab = tab;
        return target != source
            ? new SidebarTabDragReleaseResult(SidebarTabDragReleaseKind.CommitReorder, source, target)
            : new SidebarTabDragReleaseResult(SidebarTabDragReleaseKind.CancelDrag, source, source);
    }

    public bool Cancel()
    {
        if (Phase == SidebarTabDragPhase.Idle)
            return false;

        var wasDragging = Phase == SidebarTabDragPhase.Dragging;
        var tab = ActiveTab;
        ResetIdle();
        if (wasDragging)
            _suppressedClickTab = tab;
        return true;
    }

    public bool TryConsumeSuppressedClick(SidebarTab tab)
    {
        if (Phase == SidebarTabDragPhase.Dragging)
            return true;

        if (_suppressedClickTab == tab)
        {
            _suppressedClickTab = null;
            return true;
        }

        return false;
    }

    public void ClearSuppressedClick() => _suppressedClickTab = null;

    private void ResetIdle()
    {
        Phase = SidebarTabDragPhase.Idle;
        ActiveTab = default;
        ActivePointerId = 0;
        SourceIndex = -1;
        InsertionSlot = -1;
        TargetIndex = -1;
        PressX = 0;
        PressY = 0;
    }
}
