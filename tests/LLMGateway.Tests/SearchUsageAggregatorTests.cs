using LLMGateway.Core.Search;

namespace LLMGateway.Tests;

public sealed class SearchUsageAggregatorTests
{
    private static readonly DateTimeOffset DayOne = new(2026, 9, 8, 1, 0, 0, TimeSpan.Zero);

    private static SearchRequestRecord Record(
        int offsetMinutes,
        SearchRequestStatus status,
        string providerId = "p1",
        string providerName = "供应商一",
        int results = 3,
        long elapsed = 100)
        => new(DayOne.AddMinutes(offsetMinutes), SearchRequestChannel.Http, providerId, providerName, status, elapsed, results);

    [Fact]
    public void Summarize_counts_success_empty_failure_and_results()
    {
        var records = new[]
        {
            Record(0, SearchRequestStatus.Succeeded, results: 5, elapsed: 100),
            Record(1, SearchRequestStatus.EmptyResults, results: 0, elapsed: 200),
            Record(2, SearchRequestStatus.Failed, results: 0, elapsed: 300)
        };

        var summary = SearchUsageAggregator.Summarize(records);

        Assert.Equal(3, summary.RequestCount);
        Assert.Equal(1, summary.SucceededCount);
        Assert.Equal(1, summary.EmptyCount);
        Assert.Equal(1, summary.FailedCount);
        Assert.Equal(5, summary.TotalResultCount);
        Assert.Equal(2d / 3d, summary.SuccessRate, 6);
        Assert.Equal(200d, summary.AverageElapsedMilliseconds);
    }

    [Fact]
    public void Empty_summary_has_zero_success_rate_and_unknown_average()
    {
        var summary = SearchUsageAggregator.Summarize(Array.Empty<SearchRequestRecord>());

        Assert.Equal(0, summary.RequestCount);
        Assert.Equal(0d, summary.SuccessRate);
        Assert.Null(summary.AverageElapsedMilliseconds);
        Assert.Equal(0, summary.TotalResultCount);
    }

    [Fact]
    public void Filter_excludes_records_before_range()
    {
        var records = new[]
        {
            Record(-1, SearchRequestStatus.Succeeded),
            Record(0, SearchRequestStatus.Succeeded),
            Record(1, SearchRequestStatus.Failed)
        };

        var filtered = SearchUsageAggregator.Filter(records, DayOne);

        Assert.Equal(2, filtered.Count);
        Assert.All(filtered, item => Assert.True(item.StartedAtUtc >= DayOne));
    }

    [Fact]
    public void Group_by_provider_uses_provider_id_for_identity_and_name_for_display()
    {
        var records = new[]
        {
            Record(0, SearchRequestStatus.Succeeded, providerId: "p1", providerName: "供应商一", results: 2),
            Record(1, SearchRequestStatus.Failed, providerId: "p1", providerName: "供应商一", results: 0),
            Record(2, SearchRequestStatus.Succeeded, providerId: "p2", providerName: "供应商二", results: 4)
        };

        var groups = SearchUsageAggregator.Group(records, SearchRequestGroupBy.Provider);

        Assert.Equal(2, groups.Count);
        var first = Assert.Single(groups, group => group.Key == "p1");
        Assert.Equal("供应商一", first.ProviderName);
        Assert.Equal(2, first.Summary.RequestCount);
        Assert.Equal(1, first.Summary.FailedCount);
        Assert.Equal(2, first.Summary.TotalResultCount);
    }

    [Fact]
    public void Group_by_day_uses_utc_iso_date_key()
    {
        var records = new[]
        {
            Record(0, SearchRequestStatus.Succeeded),
            Record(24 * 60, SearchRequestStatus.EmptyResults, results: 0)
        };

        var groups = SearchUsageAggregator.Group(records, SearchRequestGroupBy.Day);

        Assert.Equal(2, groups.Count);
        Assert.Contains(groups, group => group.Key == "2026-09-08" && group.ProviderName == string.Empty);
        Assert.Contains(groups, group => group.Key == "2026-09-09" && group.ProviderName == string.Empty);
    }

    [Fact]
    public void Missing_provider_name_falls_back_to_provider_id_for_diagnostics()
    {
        var groups = SearchUsageAggregator.Group(
            new[] { Record(0, SearchRequestStatus.Succeeded, providerId: "p-missing", providerName: "") },
            SearchRequestGroupBy.Provider);

        var group = Assert.Single(groups);
        Assert.Equal("p-missing", group.ProviderName);
    }
}
