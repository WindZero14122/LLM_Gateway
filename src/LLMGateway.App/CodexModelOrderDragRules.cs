namespace LLMGateway.App;

internal static class CodexModelOrderDragRules
{
    public static int ScrollDelta(double pointerY, double viewportHeight, int edgeSize = 48, int step = 16)
    {
        if (!double.IsFinite(pointerY) || !double.IsFinite(viewportHeight) || viewportHeight <= 0 ||
            edgeSize <= 0 || step <= 0 || edgeSize * 2 >= viewportHeight) return 0;
        if (pointerY >= 0 && pointerY < edgeSize) return -step;
        if (pointerY <= viewportHeight && pointerY > viewportHeight - edgeSize) return step;
        return 0;
    }

    public static int ResolveTargetIndex(int sourceIndex, int insertionIndex, int itemCount)
    {
        if (sourceIndex < 0 || sourceIndex >= itemCount || itemCount <= 0) return -1;
        var clampedInsertion = Math.Clamp(insertionIndex, 0, itemCount);
        return Math.Clamp(clampedInsertion > sourceIndex ? clampedInsertion - 1 : clampedInsertion,
            0,
            itemCount - 1);
    }

    public static int ResolveTargetIndex(int sourceIndex, int insertionIndex, int itemCount, int lastVisibleIndex)
    {
        var target = ResolveTargetIndex(sourceIndex, insertionIndex, itemCount);
        if (target < 0 || lastVisibleIndex < 0 || lastVisibleIndex >= itemCount) return target;
        return Math.Min(target, lastVisibleIndex);
    }

    public static int MoveIndex<T>(IList<T> items, int sourceIndex, int insertionIndex)
    {
        ArgumentNullException.ThrowIfNull(items);
        var targetIndex = ResolveTargetIndex(sourceIndex, insertionIndex, items.Count);
        if (targetIndex < 0 || targetIndex == sourceIndex) return sourceIndex;

        var item = items[sourceIndex];
        items.RemoveAt(sourceIndex);
        items.Insert(targetIndex, item);
        return targetIndex;
    }

    public static int MoveToTargetIndex<T>(IList<T> items, int sourceIndex, int targetIndex)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (sourceIndex < 0 || sourceIndex >= items.Count || items.Count == 0) return sourceIndex;
        var clampedTarget = Math.Clamp(targetIndex, 0, items.Count - 1);
        var insertionIndex = clampedTarget > sourceIndex ? clampedTarget + 1 : clampedTarget;
        return MoveIndex(items, sourceIndex, insertionIndex);
    }

    public static int MoveToTargetIndex(System.Collections.IList items, int sourceIndex, int targetIndex)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (sourceIndex < 0 || sourceIndex >= items.Count || items.Count == 0) return sourceIndex;
        var clampedTarget = Math.Clamp(targetIndex, 0, items.Count - 1);
        var insertionIndex = clampedTarget > sourceIndex ? clampedTarget + 1 : clampedTarget;
        var movedIndex = ResolveTargetIndex(sourceIndex, insertionIndex, items.Count);
        if (movedIndex < 0 || movedIndex == sourceIndex) return sourceIndex;

        var item = items[sourceIndex];
        items.RemoveAt(sourceIndex);
        items.Insert(movedIndex, item);
        return movedIndex;
    }
}
