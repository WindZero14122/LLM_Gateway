using LLMGateway.Core.Usage;

namespace LLMGateway.Tests;

public sealed class UsagePerformanceAggregatorTests
{
    [Fact]
    public void Aggregate_groups_provider_and_model_attempts_independently_case_insensitively()
    {
        var records = new[]
        {
            Record(Attempt("Provider-A", "Model-X", 200, outputTokens: 100, ttft: 200, duration: 1_200)),
            Record(Attempt("provider-a", "model-x", 204, outputTokens: 300, ttft: 100, duration: 2_100)),
            Record(Attempt("Provider-B", "Model-X", 200, outputTokens: 200, ttft: 50, duration: 1_050))
        };

        var snapshot = UsagePerformanceAggregator.Aggregate(records);

        var provider = Assert.Single(snapshot.ByProviderId, pair => pair.Key.Equals("PROVIDER-A", StringComparison.OrdinalIgnoreCase)).Value;
        Assert.Equal(2, provider.RequestCount);
        Assert.Equal(2, provider.SuccessfulRequestCount);
        Assert.Equal(2, provider.TimeToFirstTokenSampleCount);
        Assert.Equal(150d, provider.AverageTimeToFirstTokenMilliseconds);
        Assert.Equal(2, provider.OutputTokenSpeedSampleCount);
        Assert.Equal(400d / 3d, provider.AverageOutputTokensPerSecond!.Value, 6);
        Assert.Equal(1d, provider.SuccessRate);

        var model = Assert.Single(snapshot.ByProviderModelId, pair => pair.Key.Equals("MODEL-X", StringComparison.OrdinalIgnoreCase)).Value;
        Assert.Equal(3, model.RequestCount);
        Assert.Equal(3, model.SuccessfulRequestCount);
        Assert.Equal(150d, model.AverageOutputTokensPerSecond!.Value, 6);
        Assert.Equal(1d, model.SuccessRate);
    }

    [Fact]
    public void Aggregate_excludes_cancelled_attempts_and_counts_non_success_as_failures()
    {
        var snapshot = UsagePerformanceAggregator.Aggregate(
        [
            Record(Attempt("p", "m", 200, outputTokens: 50, ttft: 100, duration: 600)),
            Record(Attempt("p", "m", 503, outputTokens: 500, ttft: 50, duration: 1_000)),
            Record(Attempt("p", "m", 200, cancelled: true, outputTokens: 800, ttft: 20, duration: 900))
        ]);

        var metrics = snapshot.ByProviderId["P"];
        Assert.Equal(2, metrics.RequestCount);
        Assert.Equal(1, metrics.SuccessfulRequestCount);
        Assert.Equal(0.5d, metrics.SuccessRate);
        Assert.Equal(1, metrics.TimeToFirstTokenSampleCount);
        Assert.Equal(100d, metrics.AverageTimeToFirstTokenMilliseconds);
        Assert.Equal(1, metrics.OutputTokenSpeedSampleCount);
        Assert.Equal(100d, metrics.AverageOutputTokensPerSecond!.Value, 6);
    }

    [Fact]
    public void Aggregate_excludes_model_test_requests_from_daily_usage_performance()
    {
        var normalRequest = Record(Attempt("p", "m", 200, outputTokens: 100, ttft: 100, duration: 1_100));
        var modelTest = Record(Attempt("p", "m", 500, outputTokens: 900, ttft: 50, duration: 1_000))
            with { RequestId = "test-manual-diagnostic" };

        var metrics = UsagePerformanceAggregator.Aggregate([normalRequest, modelTest]).ByProviderId["p"];

        Assert.Equal(1, metrics.RequestCount);
        Assert.Equal(1, metrics.SuccessfulRequestCount);
        Assert.Equal(1d, metrics.SuccessRate);
        Assert.Equal(100d, metrics.AverageOutputTokensPerSecond!.Value, 6);
    }

    [Fact]
    public void Aggregate_returns_null_for_metrics_without_qualifying_samples_or_requests()
    {
        var snapshot = UsagePerformanceAggregator.Aggregate(
        [
            Record(Attempt("p", "m", 500, ttft: -1, duration: 100)),
            Record(Attempt("p", "m", 200, outputTokens: 0, ttft: -1, duration: 100)),
            Record(Attempt("p", "m", 200, outputTokens: 10, ttft: null, duration: 100)),
            Record(Attempt("p", "m", 200, outputTokens: 10, ttft: null, duration: 500))
        ]);

        var metrics = snapshot.ByProviderId["P"];
        Assert.Equal(4, metrics.RequestCount);
        Assert.Equal(3, metrics.SuccessfulRequestCount);
        Assert.Equal(0.75d, metrics.SuccessRate);
        Assert.Equal(0, metrics.TimeToFirstTokenSampleCount);
        Assert.Null(metrics.AverageTimeToFirstTokenMilliseconds);
        Assert.Equal(0, metrics.OutputTokenSpeedSampleCount);
        Assert.Null(metrics.AverageOutputTokensPerSecond);

        var empty = UsagePerformanceAggregator.Aggregate([]);
        Assert.Empty(empty.ByProviderId);
        Assert.Empty(empty.ByProviderModelId);
        Assert.Null(new UsagePerformanceMetrics(0, 0, 0, null, 0, null).SuccessRate);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(199, 1)]
    [InlineData(200, 1)]
    [InlineData(299, 1)]
    [InlineData(300, 1)]
    [InlineData(599, 1)]
    [InlineData(-1, 0)]
    public void Aggregate_uses_2xx_status_range_and_ttft_boundary(long ttft, long expectedTtftSamples)
    {
        var record = Record(Attempt("p", "m", 200, outputTokens: 10, ttft: ttft, duration: 500));

        var metrics = UsagePerformanceAggregator.Aggregate([record]).ByProviderId["P"];

        Assert.Equal(1, metrics.RequestCount);
        Assert.Equal(1, metrics.SuccessfulRequestCount);
        Assert.Equal(expectedTtftSamples, metrics.TimeToFirstTokenSampleCount);
        Assert.Equal(expectedTtftSamples == 0 ? null : ttft, metrics.AverageTimeToFirstTokenMilliseconds);
        Assert.Equal(ttft < 500 && ttft >= 0 ? 1 : 0, metrics.OutputTokenSpeedSampleCount);
    }

    [Fact]
    public void Aggregate_uses_weighted_tps_from_total_tokens_over_total_generation_time()
    {
        var snapshot = UsagePerformanceAggregator.Aggregate(
        [
            Record(Attempt("p", "m", 200, outputTokens: 100, ttft: 100, duration: 1_100)),
            Record(Attempt("p", "m", 200, outputTokens: 900, ttft: 100, duration: 9_100))
        ]);

        var metrics = snapshot.ByProviderId["P"];
        Assert.Equal(2, metrics.OutputTokenSpeedSampleCount);
        Assert.Equal(100d, metrics.AverageOutputTokensPerSecond!.Value, 6);
    }

    [Fact]
    public void Overall_only_accumulator_preserves_metrics_without_building_provider_or_model_groups()
    {
        var records = new[]
        {
            Record(
                Attempt("provider-a", "model-a", 200, outputTokens: 100, ttft: 100, duration: 1_100),
                Attempt("provider-b", "model-b", 503, outputTokens: 500, ttft: 50, duration: 1_000)),
            Record(Attempt("provider-a", "model-a", 200, cancelled: true, outputTokens: 900, ttft: 10, duration: 500)),
            Record(Attempt("provider-test", "model-test", 500, outputTokens: 900, ttft: 50, duration: 1_000))
                with { RequestId = "test-diagnostic" }
        };
        var grouped = new UsagePerformanceAccumulator();
        var overallOnly = new UsagePerformanceAccumulator(includeGroups: false);
        foreach (var record in records)
        {
            grouped.Add(record);
            overallOnly.Add(record);
        }

        Assert.Equal(grouped.BuildOverall(), overallOnly.BuildOverall());
        Assert.Equal(2, overallOnly.BuildOverall()!.RequestCount);
        Assert.Equal(1, overallOnly.BuildOverall()!.SuccessfulRequestCount);
        var snapshot = overallOnly.Build();
        Assert.Empty(snapshot.ByProviderId);
        Assert.Empty(snapshot.ByProviderModelId);
    }

    private static UsageRecord Record(params UsageAttempt[] attempts)
        => new("request", DateTimeOffset.UnixEpoch, "public-model", true, 200, 1_000, attempts);

    private static UsageAttempt Attempt(
        string providerId,
        string modelId,
        int statusCode,
        bool cancelled = false,
        long? outputTokens = null,
        long? ttft = null,
        long duration = 1_000)
        => new(
            providerId,
            modelId,
            "upstream-model",
            statusCode,
            IsWinner: false,
            WasCancelled: cancelled,
            new UsageTokens(null, null, null, outputTokens, null, null),
            ttft,
            duration);
}
