using LLMGateway.Core.Search;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

internal interface IUsagePageHost
{
    Task<UsageAnalyticsSnapshot> GetUsageAnalyticsSnapshotAsync(
        DateTimeOffset? from,
        DateTimeOffset until,
        TimeZoneInfo timeZone,
        UsageTrendGranularity granularity,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<int>> GetUsageYearsAsync(TimeZoneInfo timeZone, CancellationToken cancellationToken);

    Task<IReadOnlyList<UsageHeatmapDay>> GetHeatmapSnapshotAsync(
        int year,
        TimeZoneInfo timeZone,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<UsageRecord>> GetRecentUsageAsync(
        int maximum,
        DateTimeOffset? from,
        DateTimeOffset until,
        CancellationToken cancellationToken);

    Task<(SearchRequestSummary Summary, IReadOnlyList<SearchRequestGroup> Groups)> GetSearchSnapshotAsync(
        SearchRequestGroupBy groupBy,
        DateTimeOffset? from,
        DateTimeOffset until,
        TimeZoneInfo timeZone,
        CancellationToken cancellationToken);

    UsagePageDisplayCatalog GetDisplayCatalog();
}

internal sealed record UsagePageDisplayCatalog(
    IReadOnlyDictionary<string, string> ProviderNames,
    IReadOnlyDictionary<string, StoredProviderModel> ModelsById,
    IReadOnlyDictionary<string, string> ModelNamesById,
    IReadOnlySet<string> RacePoolPublicModelIds)
{
    public static UsagePageDisplayCatalog Empty { get; } = new(
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, StoredProviderModel>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase));
}
