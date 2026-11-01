namespace LLMGateway.Core.Inspirations;

/// <summary>Provides the stable display order for inspiration cards.</summary>
public static class InspirationCardSortPolicy
{
    public static IOrderedEnumerable<InspirationItem> Sort(IEnumerable<InspirationItem> items)
        => items
            .OrderByDescending(static item => item.IsReviewing)
            .ThenBy(static item => item.Priority.HasValue ? (int)item.Priority.Value : int.MaxValue)
            .ThenByDescending(static item => item.CreatedAtUtc)
            .ThenBy(static item => item.Id, StringComparer.Ordinal);

    public static IOrderedEnumerable<InspirationItem> SortArchived(IEnumerable<InspirationItem> items)
        => items
            .OrderByDescending(static item => item.ArchivedAtUtc ?? item.CreatedAtUtc)
            .ThenByDescending(static item => item.CreatedAtUtc)
            .ThenBy(static item => item.Id, StringComparer.Ordinal);
}
