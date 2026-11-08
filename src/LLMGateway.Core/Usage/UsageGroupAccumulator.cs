namespace LLMGateway.Core.Usage;

/// <summary>
/// Incrementally accumulates grouped usage metrics without holding full record sets in memory.
/// Guarantees bit-for-bit identical results to UsageAggregator.Group.
/// </summary>
public sealed class UsageGroupAccumulator
{
    private readonly UsageGroupBy _groupBy;
    private readonly DateTimeOffset? _from;
    private readonly string? _providerId;
    private readonly string? _providerModelId;
    private readonly bool _hasProviderFilter;
    private readonly bool _hasProviderModelFilter;
    private readonly bool _hasAttemptFilter;

    private readonly Dictionary<string, UsageSummaryAccumulator> _groups = new(StringComparer.Ordinal);

    public UsageGroupAccumulator(
        UsageGroupBy groupBy,
        DateTimeOffset? from = null,
        string? providerId = null,
        string? providerModelId = null)
    {
        _groupBy = groupBy;
        _from = from;
        _providerId = providerId;
        _providerModelId = providerModelId;
        _hasProviderFilter = !string.IsNullOrWhiteSpace(providerId);
        _hasProviderModelFilter = !string.IsNullOrWhiteSpace(providerModelId);
        _hasAttemptFilter = _hasProviderFilter || _hasProviderModelFilter;
    }

    public void Add(UsageRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (_from is { } from && record.StartedAt < from)
        {
            return;
        }

        var attempts = record.Attempts;
        if (_hasAttemptFilter)
        {
            attempts = attempts
                .Where(a => !_hasProviderFilter || string.Equals(a.ProviderId, _providerId, StringComparison.OrdinalIgnoreCase))
                .Where(a => !_hasProviderModelFilter || string.Equals(a.ProviderModelId, _providerModelId, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            if (attempts.Count == 0)
            {
                return;
            }
        }

        var filteredRecord = _hasAttemptFilter ? record with { Attempts = attempts } : record;
        var key = UsageAggregator.GetGroupKey(filteredRecord, _groupBy);
        if (key is null)
        {
            return;
        }

        if (!_groups.TryGetValue(key, out var accumulator))
        {
            accumulator = new UsageSummaryAccumulator();
            _groups.Add(key, accumulator);
        }

        accumulator.Add(filteredRecord);
    }

    public IReadOnlyList<UsageGroup> Build()
    {
        return _groups
            .Select(pair => new UsageGroup(pair.Key, pair.Value.Build()))
            .OrderBy(static group => group.Key, StringComparer.Ordinal)
            .ToArray();
    }
}
