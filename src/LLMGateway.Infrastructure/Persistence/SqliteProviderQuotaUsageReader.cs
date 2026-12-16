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

    // Counts retained ledger observations, not subscription quota deductions.
    // Historical rows do not record independently verified response speed tiers.
    public async Task<CodexModelUsageSlice> ReadCodexModelUsageAsync(
        string providerId,
        string oauthAccountScopeKey,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(oauthAccountScopeKey);
        if (toUtc <= fromUtc || toUtc - fromUtc > TimeSpan.FromDays(7))
            throw new ArgumentOutOfRangeException(nameof(fromUtc), "Choose a positive window no longer than seven days.");

        const int maxModels = 64;
        const int codexApiShortInputLimit = 272_000;
        await using var db = new GatewayDbContext(_options);
        var rows = await db.UpstreamAttempts.AsNoTracking()
            .Where(a => a.ProviderId == providerId && a.OAuthAccountScopeKey == oauthAccountScopeKey
                && a.UpstreamModelId != "")
            .Join(db.LogicalRequests.AsNoTracking(), a => a.LogicalRequestId, r => r.Id,
                (a, r) => new { Attempt = a, r.StartedAtUtc })
            .Where(row => row.StartedAtUtc >= fromUtc.UtcDateTime && row.StartedAtUtc < toUtc.UtcDateTime)
            .Select(row => new
            {
                row.Attempt,
                ReferenceEligible = row.Attempt.InputTokens >= 0 && row.Attempt.InputTokens <= codexApiShortInputLimit
                    && row.Attempt.CachedReadTokens >= 0 && row.Attempt.CachedReadTokens <= row.Attempt.InputTokens
                    && row.Attempt.OutputTokens >= 0 && (row.Attempt.CacheWriteTokens == null || row.Attempt.CacheWriteTokens == 0)
            })
            .GroupBy(row => row.Attempt.UpstreamModelId)
            .Select(group => new
            {
                Model = group.Key,
                Requests = group.Select(row => row.Attempt.LogicalRequestId).Distinct().Count(),
                Attempts = group.Count(),
                InputCount = group.Count(r => r.Attempt.InputTokens >= 0),
                Input = group.Sum(r => r.Attempt.InputTokens >= 0 ? r.Attempt.InputTokens : null),
                CacheCount = group.Count(r => r.Attempt.CachedReadTokens >= 0 &&
                    (r.Attempt.InputTokens == null || r.Attempt.CachedReadTokens <= r.Attempt.InputTokens)),
                Cached = group.Sum(r => r.Attempt.CachedReadTokens >= 0 &&
                    (r.Attempt.InputTokens == null || r.Attempt.CachedReadTokens <= r.Attempt.InputTokens)
                    ? r.Attempt.CachedReadTokens : null),
                PairedCount = group.Count(r => r.Attempt.InputTokens >= 0 && r.Attempt.CachedReadTokens >= 0
                    && r.Attempt.CachedReadTokens <= r.Attempt.InputTokens),
                Uncached = group.Sum(r => r.Attempt.InputTokens >= 0 && r.Attempt.CachedReadTokens >= 0
                    && r.Attempt.CachedReadTokens <= r.Attempt.InputTokens
                    ? r.Attempt.InputTokens - r.Attempt.CachedReadTokens : null),
                ReferenceCount = group.Count(r => r.ReferenceEligible),
                ReferenceUncached = group.Sum(r => r.ReferenceEligible ? r.Attempt.InputTokens - r.Attempt.CachedReadTokens : null),
                ReferenceCached = group.Sum(r => r.ReferenceEligible ? r.Attempt.CachedReadTokens : null),
                ReferenceOutput = group.Sum(r => r.ReferenceEligible ? r.Attempt.OutputTokens : null),
                OutputCount = group.Count(r => r.Attempt.OutputTokens >= 0),
                Output = group.Sum(r => r.Attempt.OutputTokens >= 0 ? r.Attempt.OutputTokens : null),
            })
            .OrderByDescending(row => row.Attempts).ThenBy(row => row.Model)
            .Take(maxModels + 1)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return new(fromUtc, toUtc, rows.Count > maxModels, rows.Take(maxModels)
            .Select(row => new CodexModelUsageObservation(row.Model, row.Requests, row.Attempts,
                row.InputCount == 0 ? null : row.Input, row.InputCount,
                row.CacheCount == 0 ? null : row.Cached, row.CacheCount,
                row.OutputCount == 0 ? null : row.Output, row.OutputCount,
                row.PairedCount == 0 ? null : row.Uncached, row.PairedCount,
                CalculateCodexApiShortStandardReference(row.Model, row.ReferenceCount,
                    row.ReferenceUncached ?? 0, row.ReferenceCached ?? 0, row.ReferenceOutput ?? 0)))
            .ToArray());
    }

    // Exact IDs verified in the OpenAI Pricing Standard / Short table (2026-12-16):
    // https://developers.openai.com/api/docs/pricing. This is a counterfactual token
    // subtotal, excluding separate charges, not a service tier observation.
    private static CodexApiShortStandardReference? CalculateCodexApiShortStandardReference(
        string model, int count, long uncached, long cached, long output)
    {
        if (count == 0 || model is not ("gpt-6.3-astra" or "gpt-6.2-sol" or "gpt-6.1-terra" or "gpt-6-luna"))
            return null;
        var pricing = CodexOAuthModelPresets.TryGet(ProviderKind.CodexOAuth, model)?.Pricing;
        if (pricing is not { Currency: "USD", InputPerMillionTokens: { } input,
            CachedReadPerMillionTokens: { } read, OutputPerMillionTokens: { } outputRate })
            return null;

        return new((uncached * input + cached * read + output * outputRate) / 1_000_000m, count);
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
            useRequestCompletionWindow: false,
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
            useRequestCompletionWindow: true,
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
            useRequestCompletionWindow: true,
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
                (attempt, request) => new { attempt.ProviderModelId, attempt.OAuthAccountScopeKey, request.StartedAtUtc, request.FinishedAtUtc })
            .Where(row => row.StartedAtUtc >= fromUtc.UtcDateTime &&
                          row.StartedAtUtc < toUtc.UtcDateTime &&
                          row.FinishedAtUtc.HasValue &&
                          row.FinishedAtUtc.Value >= row.StartedAtUtc &&
                          row.FinishedAtUtc.Value < toUtc.UtcDateTime);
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
        bool useRequestCompletionWindow,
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

        var usageRows = attempts
            .Join(
                db.LogicalRequests.AsNoTracking(),
                attempt => attempt.LogicalRequestId,
                request => request.Id,
                (attempt, request) => new
                {
                    request.StartedAtUtc,
                    request.FinishedAtUtc,
                    attempt.ProviderModelId,
                    attempt.InputTokens,
                    attempt.CachedReadTokens,
                    attempt.CacheWriteTokens,
                    attempt.OutputTokens,
                    attempt.ReasoningTokens,
                    attempt.TotalTokens
                });

        if (useRequestCompletionWindow)
        {
            usageRows = usageRows.Where(row =>
                row.StartedAtUtc >= fromUtc.UtcDateTime &&
                row.StartedAtUtc < toUtc.UtcDateTime &&
                row.FinishedAtUtc.HasValue &&
                row.FinishedAtUtc.Value >= row.StartedAtUtc &&
                row.FinishedAtUtc.Value < toUtc.UtcDateTime);
        }
        else
        {
            usageRows = usageRows.Where(row =>
                row.StartedAtUtc >= fromUtc.UtcDateTime &&
                row.StartedAtUtc < toUtc.UtcDateTime);
        }

        var rows = await usageRows
            .Select(row => new PricingUsageRow(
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

    /// <summary>
    /// 为额度推算提取具备容错与质量分级的分项成本证据。
    /// 不因某笔调用缺少输出价格或缺少缓存价格而整批舍弃已知输入成本，
    /// 而是按已知分项尽可能累计，并准确记录完整/部分/未计价/未归属调用数。
    /// </summary>
    public async Task<QuotaPricingEvidence> ReadQuotaPricingEvidenceAsync(
        string providerId,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        IReadOnlyDictionary<string, ProviderModelPricing> pricingByProviderModelId,
        string? oauthAccountScopeKey = null,
        IReadOnlyCollection<string>? recognizedProviderModelIds = null,
        CancellationToken cancellationToken = default,
        bool treatMissingOutputAsPartial = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentNullException.ThrowIfNull(pricingByProviderModelId);
        await using var db = new GatewayDbContext(_options);

        var attempts = db.UpstreamAttempts
            .AsNoTracking()
            .Where(attempt => attempt.ProviderId == providerId);

        if (oauthAccountScopeKey is not null)
        {
            attempts = attempts.Where(attempt => attempt.OAuthAccountScopeKey == oauthAccountScopeKey || attempt.OAuthAccountScopeKey == null);
        }

        var rows = await attempts
            .Join(
                db.LogicalRequests.AsNoTracking(),
                attempt => attempt.LogicalRequestId,
                request => request.Id,
                (attempt, request) => new
                {
                    request.StartedAtUtc,
                    request.FinishedAtUtc,
                    attempt.ProviderModelId,
                    attempt.OAuthAccountScopeKey,
                    attempt.InputTokens,
                    attempt.CachedReadTokens,
                    attempt.CacheWriteTokens,
                    attempt.OutputTokens,
                    attempt.ReasoningTokens,
                    attempt.TotalTokens
                })
            .Where(row =>
                (row.StartedAtUtc >= fromUtc.UtcDateTime && row.StartedAtUtc < toUtc.UtcDateTime) ||
                (row.FinishedAtUtc.HasValue &&
                 row.FinishedAtUtc.Value >= fromUtc.UtcDateTime &&
                 row.FinishedAtUtc.Value < toUtc.UtcDateTime) ||
                (row.StartedAtUtc < fromUtc.UtcDateTime &&
                 row.FinishedAtUtc.HasValue &&
                 row.FinishedAtUtc.Value >= toUtc.UtcDateTime))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        decimal? totalKnownCny = null;
        var fullyPriced = 0;
        var partiallyPriced = 0;
        var unpriced = 0;
        var unattributed = 0;
        var boundaryExcluded = 0;
        var missingFinishedAt = 0;
        var warnings = new HashSet<string>(StringComparer.Ordinal);

        var recognizedSet = recognizedProviderModelIds is not null
            ? new HashSet<string>(recognizedProviderModelIds, StringComparer.OrdinalIgnoreCase)
            : null;

        foreach (var row in rows)
        {
            if (row.StartedAtUtc >= fromUtc.UtcDateTime &&
                row.StartedAtUtc < toUtc.UtcDateTime &&
                row.FinishedAtUtc is null)
            {
                missingFinishedAt++;
                warnings.Add("request_completion_time_missing");
                continue;
            }

            if (row.StartedAtUtc < fromUtc.UtcDateTime ||
                row.StartedAtUtc >= toUtc.UtcDateTime ||
                row.FinishedAtUtc is not { } completedAtUtc ||
                completedAtUtc < row.StartedAtUtc ||
                completedAtUtc >= toUtc.UtcDateTime)
            {
                boundaryExcluded++;
                warnings.Add("request_window_boundary_excluded");
                continue;
            }

            // 归属检查：如果指定了 account scope，且此调用没有 scope 或者是未被识别的模型族
            if (oauthAccountScopeKey is not null)
            {
                if (row.OAuthAccountScopeKey is null)
                {
                    unattributed++;
                    warnings.Add("legacy_unscoped_usage");
                    continue;
                }

                if (recognizedSet is not null && !recognizedSet.Contains(row.ProviderModelId))
                {
                    unattributed++;
                    warnings.Add("unrecognized_model_family_usage");
                    continue;
                }
            }

            if (!pricingByProviderModelId.TryGetValue(row.ProviderModelId, out var pricing))
            {
                unpriced++;
                warnings.Add("model_pricing_missing");
                continue;
            }

            var tokens = new UsageTokens(
                row.InputTokens,
                row.CachedReadTokens,
                row.CacheWriteTokens,
                row.OutputTokens,
                row.ReasoningTokens,
                row.TotalTokens);

            // 分项计算成本
            var (costCny, isFull, isPartial) = CalculateSubItemCostInCny(tokens, pricing, treatMissingOutputAsPartial);
            if (costCny > 0m)
            {
                totalKnownCny = (totalKnownCny ?? 0m) + costCny;
            }

            if (isFull)
            {
                fullyPriced++;
            }
            else if (isPartial)
            {
                partiallyPriced++;
                warnings.Add("partial_pricing_detected");
                if (treatMissingOutputAsPartial && tokens.OutputTokens is null)
                {
                    warnings.Add("output_tokens_missing");
                }
            }
            else
            {
                unpriced++;
                warnings.Add("unpriced_attempt_detected");
            }
        }

        return new QuotaPricingEvidence(
            totalKnownCny is { } knownTotal
                ? decimal.Round(knownTotal, 6, MidpointRounding.AwayFromZero)
                : null,
            fullyPriced,
            partiallyPriced,
            unpriced,
            unattributed,
            warnings.ToArray())
        {
            BoundaryExcludedAttemptCount = boundaryExcluded,
            MissingFinishedAtAttemptCount = missingFinishedAt
        };
    }

    private static (decimal CostCny, bool IsFull, bool IsPartial) CalculateSubItemCostInCny(
        UsageTokens tokens,
        ProviderModelPricing pricing,
        bool treatMissingOutputAsPartial)
    {
        const decimal PerMillion = 1_000_000m;
        decimal nativeTotal = 0m;
        var computedAny = false;
        var missedAny = false;

        // 1. 非缓存输入。缓存读写是 input_tokens 的子集；它们的计数未知时
        // 不能当作 0 把整份输入按普通输入价计费。
        if (tokens.InputTokens is { } inputTokens)
        {
            var cacheSubsetUnknown = tokens.CachedReadTokens is null || tokens.CacheWriteTokens is null;
            var knownCacheTokens = (tokens.CachedReadTokens ?? 0L) + (tokens.CacheWriteTokens ?? 0L);
            var nonCachedInputTokens = Math.Max(0L, inputTokens - knownCacheTokens);

            if (pricing.InputPerMillionTokens is { } inPrice)
            {
                nativeTotal += nonCachedInputTokens * inPrice / PerMillion;
                computedAny = true;
            }
            else if (nonCachedInputTokens > 0)
            {
                missedAny = true;
            }

            if (cacheSubsetUnknown) missedAny = true;

        }
        else
        {
            missedAny = true;
        }

        // 缓存子集可以独立计价；输入总量缺失时仍必须累计这两项已知成本。
        if (tokens.CachedReadTokens is { } cr && cr > 0)
        {
            if (pricing.CachedReadPerMillionTokens is { } crPrice)
            {
                nativeTotal += cr * crPrice / PerMillion;
                computedAny = true;
            }
            else
            {
                missedAny = true;
            }
        }

        if (tokens.CacheWriteTokens is { } cw && cw > 0)
        {
            if (pricing.CacheWritePerMillionTokens is { } cwPrice)
            {
                nativeTotal += cw * cwPrice / PerMillion;
                computedAny = true;
            }
            else
            {
                missedAny = true;
            }
        }

        // 2. 输出
        if (tokens.OutputTokens is { } outTokens && outTokens > 0)
        {
            if (pricing.OutputPerMillionTokens is { } outPrice)
            {
                nativeTotal += outTokens * outPrice / PerMillion;
                computedAny = true;
            }
            else
            {
                missedAny = true;
            }
        }
        else if (treatMissingOutputAsPartial && tokens.OutputTokens is null)
        {
            missedAny = true;
        }

        if (!computedAny)
        {
            return (0m, false, false);
        }

        if (!CurrencyExchangeRates.TryConvertToCny(nativeTotal, pricing.Currency, out var cny))
        {
            return (0m, false, false);
        }

        var isFull = !missedAny;
        var isPartial = missedAny && computedAny;
        return (cny, isFull, isPartial);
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
        string ProviderModelId,
        long? InputTokens,
        long? CachedReadTokens,
        long? CacheWriteTokens,
        long? OutputTokens,
        long? ReasoningTokens,
        long? TotalTokens);
}

public sealed record CodexModelUsageSlice(
    DateTimeOffset FromUtc, DateTimeOffset ToUtc, bool IsTruncated, IReadOnlyList<CodexModelUsageObservation> Models);

public sealed record CodexModelUsageObservation(
    string UpstreamModelId, int RequestCount, int AttemptCount, long? InputTokens, int InputMeasuredAttempts,
    long? CachedInputTokens, int CacheMeasuredAttempts, long? OutputTokens, int OutputMeasuredAttempts,
    long? UncachedInputTokens, int UncachedInputMeasuredAttempts,
    CodexApiShortStandardReference? ApiShortStandardReference = null);

public sealed record CodexApiShortStandardReference(decimal TokenSubtotalUsd, int CoveredAttemptCount);
