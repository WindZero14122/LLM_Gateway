namespace LLMGateway.Core.Inspirations;

/// <summary>Limits automatic review resumption to ideas explicitly queued by a new save.</summary>
public static class InspirationAutoReviewPolicy
{
    public static IReadOnlyList<InspirationItem> SelectRequestedItems(
        IEnumerable<InspirationItem> items,
        IReadOnlySet<string> requestedIds,
        int maximumCount = 40)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(requestedIds);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumCount);

        return items
            .Where(item => requestedIds.Contains(item.Id) &&
                           item.ArchivedAtUtc is null &&
                           item.Review.State is InspirationReviewState.None or
                               InspirationReviewState.Queued or InspirationReviewState.Reviewing or
                               InspirationReviewState.PriorityReviewing)
            .Take(maximumCount)
            .ToArray();
    }
}
