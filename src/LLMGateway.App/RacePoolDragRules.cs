using LLMGateway.Core;

namespace LLMGateway.App;

public enum DragKind
{
    Pool,
    Member
}

public enum RacePoolDropRejection
{
    None,
    EmptyId,
    DuplicateId,
    UnknownId,
    MissingId,
    CrossPool,
    CrossStage
}

public readonly record struct RacePoolItemBounds(string Id, double Top, double Bottom);

public readonly record struct RacePoolDropValidation(bool IsValid, RacePoolDropRejection Rejection)
{
    public static RacePoolDropValidation Accepted { get; } = new(true, RacePoolDropRejection.None);
}

public static class RacePoolDragRules
{
    public static double PreviewOffset(int sourceIndex, int targetIndex, int itemIndex, double sourceHeight)
    {
        if (sourceIndex < 0 || targetIndex < 0 || itemIndex < 0 || !double.IsFinite(sourceHeight) || sourceHeight <= 0)
            return 0;
        if (sourceIndex < targetIndex && itemIndex > sourceIndex && itemIndex <= targetIndex) return -sourceHeight;
        if (sourceIndex > targetIndex && itemIndex >= targetIndex && itemIndex < sourceIndex) return sourceHeight;
        return 0;
    }

    public static bool IsMatchingStage(RaceMemberStage source, RaceMemberStage target) => source == target;

    public static RacePoolDropValidation ValidateDrop(
        DragKind kind,
        IReadOnlyList<string> draggedIds,
        IReadOnlyList<string> targetOrder,
        IReadOnlyList<string> completeOrder,
        string? sourcePoolId = null,
        string? targetPoolId = null,
        RaceMemberStage? sourceStage = null,
        RaceMemberStage? targetStage = null)
    {
        ArgumentNullException.ThrowIfNull(draggedIds);
        ArgumentNullException.ThrowIfNull(targetOrder);
        ArgumentNullException.ThrowIfNull(completeOrder);

        if (kind == DragKind.Member)
        {
            if (!string.Equals(sourcePoolId, targetPoolId, StringComparison.OrdinalIgnoreCase))
                return new(false, RacePoolDropRejection.CrossPool);
            if (sourceStage is null || targetStage is null || !IsMatchingStage(sourceStage.Value, targetStage.Value))
                return new(false, RacePoolDropRejection.CrossStage);
        }

        var draggedValidation = ValidateUniqueKnownIds(draggedIds, completeOrder);
        if (!draggedValidation.IsValid)
            return draggedValidation;

        var targetValidation = ValidatePermutation(targetOrder, completeOrder);
        return targetValidation;
    }

    public static RacePoolDropValidation ValidatePermutation(
        IReadOnlyList<string> proposedOrder,
        IReadOnlyList<string> completeOrder)
    {
        ArgumentNullException.ThrowIfNull(proposedOrder);
        ArgumentNullException.ThrowIfNull(completeOrder);
        var known = new HashSet<string>(completeOrder, StringComparer.OrdinalIgnoreCase);
        if (known.Count != completeOrder.Count)
            return new(false, RacePoolDropRejection.DuplicateId);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in proposedOrder)
        {
            if (string.IsNullOrWhiteSpace(id))
                return new(false, RacePoolDropRejection.EmptyId);
            if (!known.Contains(id))
                return new(false, RacePoolDropRejection.UnknownId);
            if (!seen.Add(id))
                return new(false, RacePoolDropRejection.DuplicateId);
        }
        return seen.Count == known.Count
            ? RacePoolDropValidation.Accepted
            : new(false, RacePoolDropRejection.MissingId);
    }

    public static int GetInsertionIndex(double pointerY, IReadOnlyList<RacePoolItemBounds> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (pointerY < (item.Top + item.Bottom) / 2d)
                return index;
        }
        return items.Count;
    }

    private static RacePoolDropValidation ValidateUniqueKnownIds(
        IReadOnlyList<string> ids,
        IReadOnlyList<string> completeOrder)
    {
        var known = new HashSet<string>(completeOrder, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            if (string.IsNullOrWhiteSpace(id))
                return new(false, RacePoolDropRejection.EmptyId);
            if (!known.Contains(id))
                return new(false, RacePoolDropRejection.UnknownId);
            if (!seen.Add(id))
                return new(false, RacePoolDropRejection.DuplicateId);
        }
        return RacePoolDropValidation.Accepted;
    }
}
