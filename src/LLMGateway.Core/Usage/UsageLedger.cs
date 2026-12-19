using LLMGateway.Core.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace LLMGateway.Core.Usage;

/// <summary>Token values reported by an upstream response. Null means unknown, never zero.</summary>
public sealed record UsageTokens(
    long? InputTokens,
    long? CachedReadTokens,
    long? CacheWriteTokens,
    long? OutputTokens,
    long? ReasoningTokens,
    long? TotalTokens)
{
    public static UsageTokens Unknown { get; } = new(null, null, null, null, null, null);

    public bool HasAnyValue =>
        InputTokens is not null ||
        CachedReadTokens is not null ||
        CacheWriteTokens is not null ||
        OutputTokens is not null ||
        ReasoningTokens is not null ||
        TotalTokens is not null;

    public UsageTokens MergeWith(UsageTokens latest)
    {
        ArgumentNullException.ThrowIfNull(latest);
        if (latest.TotalTokens is null && latest.InputTokens is null && latest.OutputTokens is null)
        {
            return this;
        }

        return new UsageTokens(
            latest.InputTokens ?? InputTokens,
            latest.CachedReadTokens ?? CachedReadTokens,
            latest.CacheWriteTokens ?? CacheWriteTokens,
            latest.OutputTokens ?? OutputTokens,
            latest.ReasoningTokens ?? ReasoningTokens,
            latest.TotalTokens ?? TotalTokens);
    }

    public decimal? CacheHitRate => InputTokens is > 0 && CachedReadTokens is not null
        ? decimal.Round((decimal)CachedReadTokens.Value / InputTokens.Value, 4)
        : null;
}

/// <summary>Per-million-token price snapshot copied from the configured provider model at request time.</summary>
public sealed record UsagePriceSnapshot(
    decimal? InputPerMillionTokens,
    decimal? CachedReadPerMillionTokens,
    decimal? CacheWritePerMillionTokens,
    decimal? OutputPerMillionTokens,
    string? Currency)
{
    public static UsagePriceSnapshot? FromPricing(ProviderModelPricing? pricing)
        => pricing is null
            ? null
            : new UsagePriceSnapshot(
                pricing.InputPerMillionTokens,
                pricing.CachedReadPerMillionTokens,
                pricing.CacheWritePerMillionTokens,
                pricing.OutputPerMillionTokens,
                pricing.Currency);
}

/// <summary>Calculated cost with its provenance. Unknown cost stays null, never zero.</summary>
public sealed record UsageCost(decimal? CalculatedCost, string? Currency, string? CostSource);

public sealed record UsageAttempt(
    string ProviderId,
    string ProviderModelId,
    string UpstreamModelId,
    int StatusCode,
    bool IsWinner,
    bool WasCancelled,
    UsageTokens Tokens,
    long? TimeToFirstMeaningfulOutputMilliseconds,
    long DurationMilliseconds,
    decimal? EstimatedCost = null,
    UsagePriceSnapshot? PriceSnapshot = null,
    string? CostSource = null,
    string? PoolStage = null,
    string? FailureReason = null,
    string? OAuthAccountScopeKey = null,
    string? ProviderCredentialId = null,
    string? RequestedServiceTier = null,
    string? ReportedServiceTier = null);

public sealed record UsageRecord(
    string RequestId,
    DateTimeOffset StartedAt,
    string PublicModelId,
    bool IsStreaming,
    int FinalStatusCode,
    long DurationMilliseconds,
    IReadOnlyList<UsageAttempt> Attempts,
    LogicalRequestStatus FinalStatus = LogicalRequestStatus.Succeeded,
    DateTimeOffset? FinishedAt = null);

public sealed record UsageSummary(
    long RequestCount,
    long SuccessfulRequestCount,
    long AttemptCount,
    long? InputTokens,
    long? CachedReadTokens,
    long? CacheWriteTokens,
    long? OutputTokens,
    decimal? EstimatedCost,
    double? AverageTimeToFirstMeaningfulOutputMilliseconds,
    double? AverageDurationMilliseconds,
    decimal? CacheSavings = null,
    long? CacheMeasuredInputTokens = null,
    long? CacheMeasuredReadTokens = null,
    long? CacheMeasuredAttemptCount = null)
{
    public decimal? CacheHitRate => CacheMeasuredAttemptCount is not null
        ? CacheMeasuredInputTokens is > 0 && CacheMeasuredReadTokens is not null
            ? decimal.Round((decimal)CacheMeasuredReadTokens.Value / CacheMeasuredInputTokens.Value, 4) : null
        : InputTokens is > 0 && CachedReadTokens is not null
            ? decimal.Round((decimal)CachedReadTokens.Value / InputTokens.Value, 4) : null;

    public decimal? CacheMeasurementCoverage => InputTokens is > 0 && CacheMeasuredAttemptCount is not null
        ? decimal.Round((decimal)(CacheMeasuredInputTokens ?? 0) / InputTokens.Value, 4) : null;

    /// <summary>Currency used by EstimatedCost and CacheSavings in this summary.</summary>
    public string CostCurrency => CurrencyExchangeRates.ReportingCurrency;
}

/// <summary>Summary and performance metrics from one usage-ledger read.</summary>
public sealed record UsageHomeSnapshot(UsageSummary Summary, UsagePerformanceSnapshot Performance);

/// <summary>Dimension used by grouped usage queries.</summary>
public enum UsageGroupBy
{
    Day = 0,
    Provider = 1,
    ProviderModel = 2,
    ExposedModel = 3
}

public sealed record UsageGroup(string Key, UsageSummary Summary);

/// <summary>
/// Payload-free usage storage contract. Implementations must never retain
/// prompt or response bodies.
/// </summary>
public interface IUsageLedger
{
    Task RecordAsync(UsageRecord record, CancellationToken cancellationToken = default);

    Task<UsageHomeSnapshot> GetHomeSnapshotAsync(
        DateTimeOffset? from = null,
        CancellationToken cancellationToken = default);

    Task<UsageSummary> GetSummaryAsync(
        DateTimeOffset? from = null,
        string? providerId = null,
        string? providerModelId = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UsageGroup>> GetGroupsAsync(
        UsageGroupBy groupBy,
        DateTimeOffset? from = null,
        string? providerId = null,
        string? providerModelId = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UsageRecord>> GetRecentAsync(int maximum = 100, CancellationToken cancellationToken = default);
}

/// <summary>
/// Bounded in-process ledger. The storage contract remains payload-free so it
/// can be mirrored by SQLite without changing what is collected.
/// </summary>
public sealed class InMemoryUsageLedger : IUsageLedger
{
    private const int MaximumRecords = 10_000;
    private readonly object _sync = new();
    private readonly List<UsageRecord> _records = [];

    public Task RecordAsync(UsageRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_sync)
        {
            _records.Add(record with
            {
                Attempts = record.Attempts.Select(static attempt => attempt with
                {
                    FailureReason = SafeLogFields.ErrorCode(attempt.FailureReason)
                }).ToArray(),
                FinishedAt = record.FinishedAt ?? DateTimeOffset.UtcNow
            });
            if (_records.Count > MaximumRecords)
            {
                _records.RemoveRange(0, _records.Count - MaximumRecords);
            }
        }

        return Task.CompletedTask;
    }

    public Task<UsageHomeSnapshot> GetHomeSnapshotAsync(
        DateTimeOffset? from = null,
        CancellationToken cancellationToken = default)
    {
        UsageRecord[] records;
        lock (_sync)
        {
            records = _records.ToArray();
        }

        var performanceRecords = from is { } start
            ? records.Where(record => record.StartedAt >= start)
            : records;

        return Task.FromResult(new UsageHomeSnapshot(
            UsageAggregator.Summarize(records, from),
            UsagePerformanceAggregator.Aggregate(performanceRecords)));
    }

    public Task<UsageSummary> GetSummaryAsync(
        DateTimeOffset? from = null,
        string? providerId = null,
        string? providerModelId = null,
        CancellationToken cancellationToken = default)
    {
        UsageRecord[] records;
        lock (_sync)
        {
            records = _records.ToArray();
        }

        return Task.FromResult(UsageAggregator.Summarize(records, from, providerId, providerModelId));
    }

    public Task<IReadOnlyList<UsageGroup>> GetGroupsAsync(
        UsageGroupBy groupBy,
        DateTimeOffset? from = null,
        string? providerId = null,
        string? providerModelId = null,
        CancellationToken cancellationToken = default)
    {
        UsageRecord[] records;
        lock (_sync)
        {
            records = _records.ToArray();
        }

        return Task.FromResult(UsageAggregator.Group(records, groupBy, from, providerId, providerModelId));
    }

    public Task<IReadOnlyList<UsageRecord>> GetRecentAsync(int maximum = 100, CancellationToken cancellationToken = default)
    {
        if (maximum is < 1 or > MaximumRecords)
        {
            throw new ArgumentOutOfRangeException(nameof(maximum));
        }

        lock (_sync)
        {
            return Task.FromResult<IReadOnlyList<UsageRecord>>(_records.TakeLast(maximum).Reverse().ToArray());
        }
    }
}

/// <summary>
/// Pure aggregation logic shared by in-memory and SQLite ledgers. Unknown token
/// or cost values propagate as null, never as zero.
/// </summary>
public static class UsageAggregator
{
    public static UsageSummary Summarize(
        IEnumerable<UsageRecord> records,
        DateTimeOffset? from = null,
        string? providerId = null,
        string? providerModelId = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        var accumulator = new UsageSummaryAccumulator(from, providerId, providerModelId);
        foreach (var record in records)
        {
            accumulator.Add(record);
        }

        return accumulator.Build();
    }

    public static IReadOnlyList<UsageGroup> Group(
        IEnumerable<UsageRecord> records,
        UsageGroupBy groupBy,
        DateTimeOffset? from = null,
        string? providerId = null,
        string? providerModelId = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        var accumulator = new UsageGroupAccumulator(groupBy, from, providerId, providerModelId);
        foreach (var record in records)
        {
            accumulator.Add(record);
        }

        return accumulator.Build();
    }

    internal static string? GetGroupKey(UsageRecord record, UsageGroupBy groupBy)
        => groupBy switch
        {
            UsageGroupBy.Day => record.StartedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            UsageGroupBy.Provider => record.Attempts.FirstOrDefault(static attempt => attempt.IsWinner)?.ProviderId ?? record.Attempts.FirstOrDefault()?.ProviderId,
            UsageGroupBy.ProviderModel => record.Attempts.FirstOrDefault(static attempt => attempt.IsWinner)?.ProviderModelId ?? record.Attempts.FirstOrDefault()?.ProviderModelId,
            UsageGroupBy.ExposedModel => record.PublicModelId,
            _ => null
        };
}

/// <summary>
/// Calculates cost from usage tokens and a configured price snapshot.
/// OpenAI-style <c>prompt_tokens</c> includes cached read/write tokens, so the
/// input price applies only to the non-cached remainder. Each priced dimension
/// is accumulated independently; missing dimensions stay omitted as a lower
/// bound rather than causing the whole cost to become unknown.
/// </summary>
public static class CostCalculator
{
    private const decimal PerMillion = 1_000_000m;

    public static UsageCost? Calculate(UsageTokens tokens, ProviderModelPricing? pricing)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        if (pricing is null)
        {
            return null;
        }

        decimal total = 0m;
        var computedAny = false;

        // prompt_tokens/input_tokens 是总输入量；缓存读写是其子集，必须先扣除，
        // 否则会把缓存 Token 同时按普通输入价和缓存价计费。
        if (pricing.InputPerMillionTokens is { } inputPrice && tokens.InputTokens is { } inputTokens)
        {
            var nonCachedInputTokens = Math.Max(
                0L,
                inputTokens - (tokens.CachedReadTokens ?? 0L) - (tokens.CacheWriteTokens ?? 0L));
            total += nonCachedInputTokens * inputPrice / PerMillion;
            computedAny = true;
        }

        if (pricing.CachedReadPerMillionTokens is { } cachedReadPrice && tokens.CachedReadTokens is { } cachedReadTokens)
        {
            total += cachedReadTokens * cachedReadPrice / PerMillion;
            computedAny = true;
        }

        if (pricing.CacheWritePerMillionTokens is { } cacheWritePrice && tokens.CacheWriteTokens is { } cacheWriteTokens)
        {
            total += cacheWriteTokens * cacheWritePrice / PerMillion;
            computedAny = true;
        }

        if (pricing.OutputPerMillionTokens is { } outputPrice && tokens.OutputTokens is { } outputTokens)
        {
            total += outputTokens * outputPrice / PerMillion;
            computedAny = true;
        }

        return computedAny
            ? new UsageCost(
                decimal.Round(total, 6, MidpointRounding.AwayFromZero),
                string.IsNullOrWhiteSpace(pricing.Currency) ? null : pricing.Currency.Trim(),
                "configured")
            : null;
    }
}

/// <summary>Extracts only standardized usage fields from OpenAI-compatible JSON.</summary>
public static class OpenAiUsageParser
{
    public static UsageTokens Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || string.Equals(json.Trim(), "[DONE]", StringComparison.Ordinal))
        {
            return UsageTokens.Unknown;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return Parse(document.RootElement);
        }
        catch (JsonException)
        {
            return UsageTokens.Unknown;
        }
    }

    public static UsageTokens Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return UsageTokens.Unknown;
        }

        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return UsageTokens.Unknown;
        }

        return ParseUsage(usage);
    }

    public static UsageTokens ParseUsage(JsonElement usage)
    {
        if (usage.ValueKind != JsonValueKind.Object) return UsageTokens.Unknown;
        var input = ReadInt64(usage, "prompt_tokens", "input_tokens");
        var output = ReadInt64(usage, "completion_tokens", "output_tokens");
        var total = ReadInt64(usage, "total_tokens");
        var cachedRead = ReadInt64(usage, "cached_tokens", "cache_read_input_tokens");
        var cacheWrite = ReadInt64(usage, "cache_creation_input_tokens", "cache_write_tokens");
        var reasoning = ReadInt64(usage, "reasoning_tokens");
        if (usage.TryGetProperty("prompt_tokens_details", out var promptDetails) && promptDetails.ValueKind == JsonValueKind.Object)
        {
            cachedRead ??= ReadInt64(promptDetails, "cached_tokens");
        }
        if (usage.TryGetProperty("input_tokens_details", out var inputDetails) && inputDetails.ValueKind == JsonValueKind.Object)
        {
            cachedRead ??= ReadInt64(inputDetails, "cached_tokens");
            cacheWrite ??= ReadInt64(inputDetails, "cache_write_tokens");
        }
        cachedRead ??= ReadInt64(usage, "prompt_cache_hit_tokens");

        if (usage.TryGetProperty("completion_tokens_details", out var completionDetails) && completionDetails.ValueKind == JsonValueKind.Object)
        {
            reasoning ??= ReadInt64(completionDetails, "reasoning_tokens");
        }
        if (usage.TryGetProperty("output_tokens_details", out var outputDetails) && outputDetails.ValueKind == JsonValueKind.Object)
            reasoning ??= ReadInt64(outputDetails, "reasoning_tokens");

        return new UsageTokens(input, cachedRead, cacheWrite, output, reasoning, total);
    }

    private static long? ReadInt64(JsonElement parent, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            if (parent.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.Number &&
                property.TryGetInt64(out var value) && value >= 0)
            {
                return value;
            }
        }

        return null;
    }
}
