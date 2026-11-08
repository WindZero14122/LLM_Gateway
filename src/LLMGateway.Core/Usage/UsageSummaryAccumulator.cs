using System.Globalization;

namespace LLMGateway.Core.Usage;

/// <summary>
/// Incrementally accumulates usage summaries without retaining underlying records in memory.
/// Guarantees bit-for-bit identical results to UsageAggregator.Summarize.
/// </summary>
public sealed class UsageSummaryAccumulator
{
    private readonly DateTimeOffset? _from;
    private readonly string? _providerId;
    private readonly string? _providerModelId;
    private readonly bool _hasProviderFilter;
    private readonly bool _hasProviderModelFilter;
    private readonly bool _hasAttemptFilter;
    private readonly bool _strictSucceededStatus;

    private long _requestCount;
    private long _successfulRequestCount;
    private long _attemptCount;

    private bool _hasInputTokens;
    private long _inputTokensSum;

    private bool _hasCachedReadTokens;
    private long _cachedReadTokensSum;

    private bool _hasCacheWriteTokens;
    private long _cacheWriteTokensSum;

    private bool _hasOutputTokens;
    private long _outputTokensSum;

    private bool _hasCost;
    private bool _costInvalid;
    private decimal _costTotal;

    private long _ttftCount;
    private double _ttftSum;

    private long _durationCount;
    private double _durationSum;

    private bool _cacheSavingsComputed;
    private decimal _cacheSavingsTotal;

    private bool _hasCacheMeasuredInput;
    private long _cacheMeasuredInputSum;

    private bool _hasCacheMeasuredRead;
    private long _cacheMeasuredReadSum;
    private long _cacheMeasuredAttemptCount;

    public UsageSummaryAccumulator(
        DateTimeOffset? from = null,
        string? providerId = null,
        string? providerModelId = null,
        bool strictSucceededStatus = false)
    {
        _from = from;
        _providerId = providerId;
        _providerModelId = providerModelId;
        _hasProviderFilter = !string.IsNullOrWhiteSpace(providerId);
        _hasProviderModelFilter = !string.IsNullOrWhiteSpace(providerModelId);
        _hasAttemptFilter = _hasProviderFilter || _hasProviderModelFilter;
        _strictSucceededStatus = strictSucceededStatus;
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

        _requestCount++;
        if (_strictSucceededStatus)
        {
            if (record.FinalStatus == LogicalRequestStatus.Succeeded && record.FinalStatusCode is >= 200 and < 300)
            {
                _successfulRequestCount++;
            }
        }
        else
        {
            if (record.FinalStatusCode is >= 200 and < 300)
            {
                _successfulRequestCount++;
            }
        }

        for (var i = 0; i < attempts.Count; i++)
        {
            var attempt = attempts[i];
            _attemptCount++;

            var tokens = attempt.Tokens;
            if (tokens.InputTokens is { } input)
            {
                _hasInputTokens = true;
                _inputTokensSum += input;
            }
            if (tokens.CachedReadTokens is { } cachedRead)
            {
                _hasCachedReadTokens = true;
                _cachedReadTokensSum += cachedRead;
            }
            if (tokens.CacheWriteTokens is { } cacheWrite)
            {
                _hasCacheWriteTokens = true;
                _cacheWriteTokensSum += cacheWrite;
            }
            if (tokens.OutputTokens is { } output)
            {
                _hasOutputTokens = true;
                _outputTokensSum += output;
            }

            if (attempt.EstimatedCost is not null)
            {
                _hasCost = true;
                if (!_costInvalid)
                {
                    if (UsageCostConversion.ToReportingCny(attempt.EstimatedCost, attempt.PriceSnapshot?.Currency) is { } converted)
                    {
                        _costTotal += converted;
                    }
                    else
                    {
                        _costInvalid = true;
                    }
                }
            }

            if (attempt.TimeToFirstMeaningfulOutputMilliseconds is { } ttft)
            {
                _ttftCount++;
                _ttftSum += ttft;
            }

            if (attempt.DurationMilliseconds >= 0)
            {
                _durationCount++;
                _durationSum += attempt.DurationMilliseconds;
            }

            if (tokens.CachedReadTokens is > 0 &&
                attempt.PriceSnapshot?.InputPerMillionTokens is { } inputPrice &&
                attempt.PriceSnapshot.CachedReadPerMillionTokens is { } cachedPrice)
            {
                var nativeSavings = (inputPrice - cachedPrice) * tokens.CachedReadTokens.Value / 1_000_000m;
                if (CurrencyExchangeRates.TryConvertToCny(nativeSavings, attempt.PriceSnapshot.Currency, out var cnySavings))
                {
                    _cacheSavingsTotal += cnySavings;
                    _cacheSavingsComputed = true;
                }
            }

            if (tokens.InputTokens is >= 0 && tokens.CachedReadTokens is >= 0 && tokens.CachedReadTokens <= tokens.InputTokens)
            {
                _cacheMeasuredAttemptCount++;
                if (tokens.InputTokens is { } mInput)
                {
                    _hasCacheMeasuredInput = true;
                    _cacheMeasuredInputSum += mInput;
                }
                if (tokens.CachedReadTokens is { } mRead)
                {
                    _hasCacheMeasuredRead = true;
                    _cacheMeasuredReadSum += mRead;
                }
            }
        }
    }

    public UsageSummary Build()
    {
        decimal? cost = _hasCost && !_costInvalid
            ? decimal.Round(_costTotal, 6, MidpointRounding.AwayFromZero)
            : null;

        decimal? cacheSavings = _cacheSavingsComputed
            ? decimal.Round(_cacheSavingsTotal, 6, MidpointRounding.AwayFromZero)
            : null;

        return new UsageSummary(
            _requestCount,
            _successfulRequestCount,
            _attemptCount,
            _hasInputTokens ? _inputTokensSum : null,
            _hasCachedReadTokens ? _cachedReadTokensSum : null,
            _hasCacheWriteTokens ? _cacheWriteTokensSum : null,
            _hasOutputTokens ? _outputTokensSum : null,
            cost,
            _ttftCount == 0 ? null : _ttftSum / _ttftCount,
            _durationCount == 0 ? null : _durationSum / _durationCount,
            cacheSavings,
            _hasCacheMeasuredInput ? _cacheMeasuredInputSum : null,
            _hasCacheMeasuredRead ? _cacheMeasuredReadSum : null,
            _cacheMeasuredAttemptCount);
    }
}
