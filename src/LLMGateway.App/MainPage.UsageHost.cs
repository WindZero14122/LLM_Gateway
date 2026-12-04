using LLMGateway.Core;
using LLMGateway.Core.Search;
using LLMGateway.Core.Usage;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private sealed class UsagePageHost(MainPage owner) : IUsagePageHost
    {
        public Task<UsageAnalyticsSnapshot> GetUsageAnalyticsSnapshotAsync(
            DateTimeOffset? from,
            DateTimeOffset until,
            TimeZoneInfo timeZone,
            UsageTrendGranularity granularity,
            CancellationToken cancellationToken)
            => owner._usageLedger.GetUsageAnalyticsSnapshotAsync(from, until, timeZone, granularity, cancellationToken);

        public Task<IReadOnlyList<int>> GetUsageYearsAsync(
            TimeZoneInfo timeZone,
            CancellationToken cancellationToken)
            => owner._usageLedger.GetUsageYearsAsync(timeZone, cancellationToken);

        public Task<IReadOnlyList<UsageHeatmapDay>> GetHeatmapSnapshotAsync(
            int year,
            TimeZoneInfo timeZone,
            CancellationToken cancellationToken)
            => owner._usageLedger.GetHeatmapSnapshotAsync(year, timeZone, cancellationToken);

        public Task<IReadOnlyList<UsageRecord>> GetRecentUsageAsync(
            int maximum,
            DateTimeOffset? from,
            DateTimeOffset until,
            CancellationToken cancellationToken)
            => owner._usageLedger.GetRecentAsync(maximum, from, until, cancellationToken);

        public Task<(SearchRequestSummary Summary, IReadOnlyList<SearchRequestGroup> Groups)> GetSearchSnapshotAsync(
            SearchRequestGroupBy groupBy,
            DateTimeOffset? from,
            DateTimeOffset until,
            TimeZoneInfo timeZone,
            CancellationToken cancellationToken)
            => owner._searchUsageStore.GetSnapshotAsync(groupBy, from, until, timeZone, cancellationToken);

        public UsagePageDisplayCatalog GetDisplayCatalog()
        {
            if (owner._snapshot is not { } snapshot)
                return UsagePageDisplayCatalog.Empty;

            var providerNames = snapshot.Providers.ToDictionary(
                static provider => provider.Id,
                static provider => provider.Name,
                StringComparer.OrdinalIgnoreCase);
            var modelsById = snapshot.ProviderModels.ToDictionary(
                static model => model.Id,
                StringComparer.OrdinalIgnoreCase);
            var modelNamesById = snapshot.ProviderModels.ToDictionary(
                static model => model.Id,
                static model => model.DisplayName,
                StringComparer.OrdinalIgnoreCase);
            var racePoolPublicModelIds = snapshot.ExposedModels
                .Where(static model => string.Equals(model.Kind, ExposedModelKind.Race.ToString(), StringComparison.OrdinalIgnoreCase))
                .Select(static model => model.PublicModelId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            return new UsagePageDisplayCatalog(providerNames, modelsById, modelNamesById, racePoolPublicModelIds);
        }
    }
}
