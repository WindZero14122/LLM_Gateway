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

/// <summary>
/// Incremental accumulator for performance metrics. Avoids materializing all records in memory.
/// </summary>
public sealed class UsagePerformanceAccumulator
{
    private readonly Dictionary<string, PerformanceMetricAccumulator>? _provider;
    private readonly Dictionary<string, PerformanceMetricAccumulator>? _model;
    private readonly PerformanceMetricAccumulator _overall = new();

    public UsagePerformanceAccumulator()
        : this(includeGroups: true)
    {
    }

    public UsagePerformanceAccumulator(bool includeGroups)
    {
        if (includeGroups)
        {
            _provider = new Dictionary<string, PerformanceMetricAccumulator>(StringComparer.OrdinalIgnoreCase);
            _model = new Dictionary<string, PerformanceMetricAccumulator>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Add(UsageRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.RequestId.StartsWith("test-", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        foreach (var attempt in record.Attempts)
        {
            if (attempt.WasCancelled)
            {
                continue;
            }

            _overall.Add("overall", attempt);
            if (_provider is not null && _model is not null)
            {
                AddGroup(_provider, attempt.ProviderId, attempt);
                AddGroup(_model, attempt.ProviderModelId, attempt);
            }
        }
    }

    public UsagePerformanceSnapshot Build()
        => new(
            _provider is null ? new Dictionary<string, UsagePerformanceMetrics>(StringComparer.OrdinalIgnoreCase) : ToSnapshot(_provider),
            _model is null ? new Dictionary<string, UsagePerformanceMetrics>(StringComparer.OrdinalIgnoreCase) : ToSnapshot(_model),
            _overall.ToMetrics());

    public UsagePerformanceMetrics? BuildOverall() => _overall.ToMetrics();

    private static void AddGroup(
        Dictionary<string, PerformanceMetricAccumulator> groups,
        string key,
        UsageAttempt attempt)
    {
        if (!groups.TryGetValue(key, out var accumulator))
        {
            accumulator = new PerformanceMetricAccumulator();
            groups.Add(key, accumulator);
        }

        accumulator.Add(key, attempt);
    }

    internal static IReadOnlyDictionary<string, UsagePerformanceMetrics> ToSnapshot(
        Dictionary<string, PerformanceMetricAccumulator> groups)
    {
        var result = new Dictionary<string, UsagePerformanceMetrics>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in groups.Values
                     .OrderBy(accumulator => accumulator.Key!, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(accumulator => accumulator.Key!, StringComparer.Ordinal))
        {
            result.Add(pair.Key!, pair.ToMetrics());
        }

        return result;
    }
}

internal sealed class PerformanceMetricAccumulator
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

/// <summary>Aggregates request-attempt performance without depending on storage or UI.</summary>
public static class UsagePerformanceAggregator
{
    public static UsagePerformanceSnapshot Aggregate(IEnumerable<UsageRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        var accumulator = new UsagePerformanceAccumulator();
        foreach (var record in records)
        {
            accumulator.Add(record);
        }

        return accumulator.Build();
    }
}
