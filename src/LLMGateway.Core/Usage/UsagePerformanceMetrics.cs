namespace LLMGateway.Core.Usage;

/// <summary>Aggregated latency and throughput metrics for upstream attempts.</summary>
public sealed record UsagePerformanceMetrics(
    long RequestCount,
    long SuccessfulRequestCount,
    long TimeToFirstTokenSampleCount,
    double? AverageTimeToFirstTokenMilliseconds,
    long OutputTokenSpeedSampleCount,
    double? AverageOutputTokensPerSecond)
{
    /// <summary>Successful upstream attempts divided by non-cancelled attempts.</summary>
    public double? SuccessRate => RequestCount == 0
        ? null
        : (double)SuccessfulRequestCount / RequestCount;
}

/// <summary>Performance metrics grouped independently by provider and provider model.</summary>
public sealed record UsagePerformanceSnapshot(
    IReadOnlyDictionary<string, UsagePerformanceMetrics> ByProviderId,
    IReadOnlyDictionary<string, UsagePerformanceMetrics> ByProviderModelId,
    UsagePerformanceMetrics? Overall = null);

/// <summary>Aggregates request-attempt performance without depending on storage or UI.</summary>
public static class UsagePerformanceAggregator
{
    public static UsagePerformanceSnapshot Aggregate(IEnumerable<UsageRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        var provider = new Dictionary<string, Accumulator>(StringComparer.OrdinalIgnoreCase);
        var model = new Dictionary<string, Accumulator>(StringComparer.OrdinalIgnoreCase);
        var overall = new Accumulator();

        foreach (var record in records)
        {
            ArgumentNullException.ThrowIfNull(record);
            if (record.RequestId.StartsWith("test-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var attempt in record.Attempts)
            {
                if (attempt.WasCancelled)
                {
                    continue;
                }

                overall.Add("overall", attempt);
                Add(provider, attempt.ProviderId, attempt);
                Add(model, attempt.ProviderModelId, attempt);
            }
        }

        return new UsagePerformanceSnapshot(ToSnapshot(provider), ToSnapshot(model), overall.ToMetrics());
    }

    private static void Add(
        Dictionary<string, Accumulator> groups,
        string key,
        UsageAttempt attempt)
    {
        if (!groups.TryGetValue(key, out var accumulator))
        {
            accumulator = new Accumulator();
            groups.Add(key, accumulator);
        }

        accumulator.Add(key, attempt);
    }

    private static IReadOnlyDictionary<string, UsagePerformanceMetrics> ToSnapshot(
        Dictionary<string, Accumulator> groups)
    {
        // Canonicalize casing and order keys so snapshots are stable when inputs
        // contain identifiers that differ only by letter case.
        var result = new Dictionary<string, UsagePerformanceMetrics>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in groups.Values
                     .OrderBy(accumulator => accumulator.Key!, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(accumulator => accumulator.Key!, StringComparer.Ordinal))
        {
            result.Add(pair.Key!, pair.ToMetrics());
        }

        return result;
    }

    private sealed class Accumulator
    {
        public string? Key { get; private set; }

        private long _requestCount;
        private long _successfulRequestCount;
        private long _ttftSampleCount;
        private double _ttftMillisecondsTotal;
        private long _outputTokenSpeedSampleCount;
        private double _outputTokensTotal;
        private double _generationSecondsTotal;

        public void Add(string key, UsageAttempt attempt)
        {
            if (Key is null || StringComparer.Ordinal.Compare(key, Key) < 0)
            {
                Key = key;
            }

            _requestCount++;
            if (attempt.StatusCode is < 200 or >= 300)
            {
                return;
            }

            _successfulRequestCount++;

            if (attempt.TimeToFirstMeaningfulOutputMilliseconds is >= 0 and var ttft)
            {
                _ttftSampleCount++;
                _ttftMillisecondsTotal += ttft;

                if (attempt.Tokens.OutputTokens is > 0
                    && attempt.DurationMilliseconds > ttft)
                {
                    _outputTokenSpeedSampleCount++;
                    _outputTokensTotal += attempt.Tokens.OutputTokens.Value;
                    _generationSecondsTotal += (attempt.DurationMilliseconds - ttft) / 1000d;
                }
            }
        }

        public UsagePerformanceMetrics ToMetrics()
            => new(
                _requestCount,
                _successfulRequestCount,
                _ttftSampleCount,
                _ttftSampleCount == 0 ? null : _ttftMillisecondsTotal / _ttftSampleCount,
                _outputTokenSpeedSampleCount,
                _outputTokenSpeedSampleCount == 0 ? null : _outputTokensTotal / _generationSecondsTotal);
    }
}
