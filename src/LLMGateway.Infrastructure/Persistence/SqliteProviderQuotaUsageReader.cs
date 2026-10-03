using LLMGateway.Core;
using LLMGateway.Core.Quota;
using LLMGateway.Core.Usage;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Persistence;

/// <summary>
/// 供应商限额参考的轻量成本读取器。SQL 内完成 join + 分组聚合，
/// 只取 (Currency, 行数, 已知成本) 聚合行，不加载完整请求/尝试对象，
/// 供每分钟局部刷新使用（避免重蹈 v0.9.2 之前的全量读取性能问题）。
/// </summary>
public sealed class SqliteProviderQuotaUsageReader : IProviderQuotaUsageReader
{
    private readonly DbContextOptions<GatewayDbContext> _options;

    public SqliteProviderQuotaUsageReader(IDataDirectoryProvider dataDirectories)
    {
        ArgumentNullException.ThrowIfNull(dataDirectories);
        var databasePath = dataDirectories.GetFilePath("gateway.db");
        _options = new DbContextOptionsBuilder<GatewayDbContext>().UseSqlite($"Data Source={databasePath}").Options;
    }

    public async Task<ProviderCostAggregate> GetCostAsync(
        string providerId,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        await using var db = new GatewayDbContext(_options);

        // 该供应商的全部上游尝试都计入（含竞争落选、失败但有 usage、模型测试、MCP），
        // 与「网关记录产生的估算成本」口径一致；时间取自 logical_requests.StartedAtUtc。
        var groups = await db.UpstreamAttempts
            .AsNoTracking()
            .Where(attempt => attempt.ProviderId == providerId)
            .Join(
                db.LogicalRequests.AsNoTracking(),
                attempt => attempt.LogicalRequestId,
                request => request.Id,
                (attempt, request) => new { request.StartedAtUtc, attempt.CalculatedCost, attempt.Currency })
            .Where(row => row.StartedAtUtc >= fromUtc.UtcDateTime && row.StartedAtUtc < toUtc.UtcDateTime)
            .GroupBy(row => row.Currency)
            .Select(group => new
            {
                Currency = group.Key,
                RowCount = group.Count(),
                KnownCount = group.Count(row => row.CalculatedCost != null),
                KnownTotal = group.Sum(row => row.CalculatedCost)
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        decimal? totalCny = null;
        var knownAttemptCount = 0;
        var unknownAttemptCount = 0;
        foreach (var group in groups)
        {
            if (group.KnownTotal is { } nativeTotal &&
                CurrencyExchangeRates.TryConvertToCny(nativeTotal, group.Currency, out var converted))
            {
                totalCny = (totalCny ?? 0m) + converted;
                knownAttemptCount += group.KnownCount;
                unknownAttemptCount += group.RowCount - group.KnownCount;
            }
            else
            {
                // 无已知成本或币种无法换算（如 EUR）：整组按未知计，绝不伪造 0。
                unknownAttemptCount += group.RowCount;
            }
        }

        return new(
            totalCny is null ? null : decimal.Round(totalCny.Value, 6, MidpointRounding.AwayFromZero),
            knownAttemptCount,
            unknownAttemptCount);
    }

    /// <summary>
    /// Recalculates the selected window with the currently configured model
    /// prices. This is used only by OAuth quota inference so a user who adds a
    /// price after earlier calls can still use the recorded token counts.
    /// </summary>
    public Task<ProviderCostAggregate> GetCostWithPricingAsync(
        string providerId,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        IReadOnlyDictionary<string, ProviderModelPricing> pricingByProviderModelId,
        CancellationToken cancellationToken = default)
        => GetCostWithPricingCoreAsync(
            providerId,
            fromUtc,
            toUtc,
            pricingByProviderModelId,
            requireCompletePricing: false,
            oauthAccountScopeKey: null,
            providerModelIds: null,
            cancellationToken);

    /// <summary>
    /// Calculates quota-estimation cost with a stricter completeness rule:
    /// every reported input/output dimension must have a usable price. This
    /// prevents a partially priced request from being mistaken for complete
    /// observed account usage.
    /// </summary>
    public Task<ProviderCostAggregate> GetCompleteCostWithPricingAsync(
        string providerId,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        IReadOnlyDictionary<string, ProviderModelPricing> pricingByProviderModelId,
        CancellationToken cancellationToken = default)
        => GetCostWithPricingCoreAsync(
            providerId,
            fromUtc,
            toUtc,
            pricingByProviderModelId,
            requireCompletePricing: true,
            oauthAccountScopeKey: null,
            providerModelIds: null,
            cancellationToken);

    public Task<ProviderCostAggregate> GetCompleteAntigravityCostWithPricingAsync(
        string providerId,
        string oauthAccountScopeKey,
        IReadOnlyCollection<string> providerModelIds,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        IReadOnlyDictionary<string, ProviderModelPricing> pricingByProviderModelId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(oauthAccountScopeKey);
        ArgumentNullException.ThrowIfNull(providerModelIds);
        if (providerModelIds.Count == 0) return Task.FromResult(ProviderCostAggregate.Empty);
        return GetCostWithPricingCoreAsync(
            providerId,
            fromUtc,
            toUtc,
            pricingByProviderModelId,
            requireCompletePricing: true,
            oauthAccountScopeKey,
            providerModelIds.ToArray(),
            cancellationToken);
    }

    public async Task<int> GetUnattributedAntigravityAttemptCountAsync(
        string providerId,
        string oauthAccountScopeKey,
        IReadOnlyCollection<string> recognizedProviderModelIds,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(oauthAccountScopeKey);
        ArgumentNullException.ThrowIfNull(recognizedProviderModelIds);
        await using var db = new GatewayDbContext(_options);
        var attempts = db.UpstreamAttempts.AsNoTracking()
            .Where(attempt => attempt.ProviderId == providerId &&
                              (attempt.OAuthAccountScopeKey == oauthAccountScopeKey || attempt.OAuthAccountScopeKey == null))
            .Join(db.LogicalRequests.AsNoTracking(), attempt => attempt.LogicalRequestId, request => request.Id,
                (attempt, request) => new { attempt.ProviderModelId, attempt.OAuthAccountScopeKey, request.StartedAtUtc })
            .Where(row => row.StartedAtUtc >= fromUtc.UtcDateTime && row.StartedAtUtc < toUtc.UtcDateTime);
        if (recognizedProviderModelIds.Count != 0)
        {
            var recognized = recognizedProviderModelIds.ToArray();
            attempts = attempts.Where(row => row.OAuthAccountScopeKey == null || !recognized.Contains(row.ProviderModelId));
        }
        return await attempts.CountAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<ProviderCostAggregate> GetCostWithPricingCoreAsync(
        string providerId,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        IReadOnlyDictionary<string, ProviderModelPricing> pricingByProviderModelId,
        bool requireCompletePricing,
        string? oauthAccountScopeKey,
        IReadOnlyCollection<string>? providerModelIds,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentNullException.ThrowIfNull(pricingByProviderModelId);
        await using var db = new GatewayDbContext(_options);

        var attempts = db.UpstreamAttempts
            .AsNoTracking()
            .Where(attempt => attempt.ProviderId == providerId);
        if (oauthAccountScopeKey is not null)
        {
            attempts = attempts.Where(attempt => attempt.OAuthAccountScopeKey == oauthAccountScopeKey);
        }
        if (providerModelIds is not null)
        {
            var modelIds = providerModelIds.ToArray();
            attempts = attempts.Where(attempt => modelIds.Contains(attempt.ProviderModelId));
        }

        var rows = await attempts
            .Join(
                db.LogicalRequests.AsNoTracking(),
                attempt => attempt.LogicalRequestId,
                request => request.Id,
                (attempt, request) => new
                {
                    request.StartedAtUtc,
                    attempt.ProviderModelId,
                    attempt.InputTokens,
                    attempt.CachedReadTokens,
                    attempt.CacheWriteTokens,
                    attempt.OutputTokens,
                    attempt.ReasoningTokens,
                    attempt.TotalTokens
                })
            .Where(row => row.StartedAtUtc >= fromUtc.UtcDateTime && row.StartedAtUtc < toUtc.UtcDateTime)
            .Select(row => new PricingUsageRow(
                row.StartedAtUtc,
                row.ProviderModelId,
                row.InputTokens,
                row.CachedReadTokens,
                row.CacheWriteTokens,
                row.OutputTokens,
                row.ReasoningTokens,
                row.TotalTokens))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        decimal? totalCny = null;
        var knownAttemptCount = 0;
        var unknownAttemptCount = 0;
        foreach (var row in rows)
        {
            if (!pricingByProviderModelId.TryGetValue(row.ProviderModelId, out var pricing))
            {
                unknownAttemptCount++;
                continue;
            }

            var tokens = new UsageTokens(
                row.InputTokens,
                row.CachedReadTokens,
                row.CacheWriteTokens,
                row.OutputTokens,
                row.ReasoningTokens,
                row.TotalTokens);
            if (requireCompletePricing && !HasCompleteUsagePricing(tokens, pricing))
            {
                unknownAttemptCount++;
                continue;
            }

            var cost = CostCalculator.Calculate(
                tokens,
                pricing);
            if (cost?.CalculatedCost is not { } nativeCost ||
                !CurrencyExchangeRates.TryConvertToCny(nativeCost, pricing.Currency, out var converted))
            {
                unknownAttemptCount++;
                continue;
            }

            totalCny = (totalCny ?? 0m) + converted;
            knownAttemptCount++;
        }

        return new(
            totalCny is null ? null : decimal.Round(totalCny.Value, 6, MidpointRounding.AwayFromZero),
            knownAttemptCount,
            unknownAttemptCount);
    }

    private static bool HasCompleteUsagePricing(UsageTokens tokens, ProviderModelPricing pricing)
    {
        // Input usage is the minimum evidence that a successful attempt can be
        // attributed to a quota interval. A missing output count is treated as
        // no reported output; a reported positive output requires its price.
        if (tokens.InputTokens is null)
        {
            return false;
        }

        if (tokens.TotalTokens is { } totalTokens &&
            totalTokens > tokens.InputTokens.Value + (tokens.OutputTokens ?? 0L))
        {
            // Total usage proves that some output/reasoning tokens exist even
            // when the provider omitted the detailed output count.
            return false;
        }

        if (tokens.OutputTokens is null && tokens.ReasoningTokens is > 0)
        {
            return false;
        }

        return HasPriceForReportedTokens(tokens.InputTokens, pricing.InputPerMillionTokens) &&
               HasPriceForReportedTokens(tokens.CachedReadTokens, pricing.CachedReadPerMillionTokens) &&
               HasPriceForReportedTokens(tokens.CacheWriteTokens, pricing.CacheWritePerMillionTokens) &&
               HasPriceForReportedTokens(tokens.OutputTokens, pricing.OutputPerMillionTokens);
    }

    private static bool HasPriceForReportedTokens(long? tokens, decimal? price)
        => tokens is not > 0 || price is not null;

    /// <inheritdoc />
    public async Task<DateTimeOffset?> GetFirstAttemptAtOrAfterAsync(
        string providerId,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        await using var db = new GatewayDbContext(_options);

        // SQL 内 MIN 聚合：同一逻辑请求的多次尝试天然合并为最早时间；
        // 与成本聚合相同的 join/过滤，只返回一个时间点。
        // StartedAtUtc 以 UTC DateTime 文本存储（EF 可排序），读回后标注 UTC。
        var first = await db.UpstreamAttempts
            .AsNoTracking()
            .Where(attempt => attempt.ProviderId == providerId)
            .Join(
                db.LogicalRequests.AsNoTracking(),
                attempt => attempt.LogicalRequestId,
                request => request.Id,
                (attempt, request) => new { request.StartedAtUtc })
            .Where(row => row.StartedAtUtc >= fromUtc.UtcDateTime && row.StartedAtUtc < toUtc.UtcDateTime)
            .MinAsync(row => (DateTime?)row.StartedAtUtc, cancellationToken)
            .ConfigureAwait(false);

        return first is { } value ? new DateTimeOffset(value.Ticks, TimeSpan.Zero) : null;
    }

    private sealed record PricingUsageRow(
        DateTime StartedAtUtc,
        string ProviderModelId,
        long? InputTokens,
        long? CachedReadTokens,
        long? CacheWriteTokens,
        long? OutputTokens,
        long? ReasoningTokens,
        long? TotalTokens);
}
