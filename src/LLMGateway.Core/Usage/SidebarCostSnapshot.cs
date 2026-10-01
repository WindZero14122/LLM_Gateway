namespace LLMGateway.Core.Usage;

public sealed record SidebarCostSnapshot(
    DateTimeOffset From,
    DateTimeOffset Until,
    UsageSummary Summary,
    UsagePerformanceMetrics? Performance);

/// <summary>Builds the compact twelve-hour cost and performance snapshot.</summary>
public static class SidebarCostAggregator
{
    public static SidebarCostSnapshot Aggregate(IEnumerable<UsageRecord> records, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(records);

        var until = now.ToUniversalTime();
        var from = until.AddHours(-12);
        var selected = records
            .Where(record => record.StartedAt >= from && record.StartedAt < until)
            .Where(static record => !IsDiagnostic(record))
            .ToArray();

        var summary = UsageAggregator.Summarize(selected);
        summary = summary with
        {
            SuccessfulRequestCount = selected.LongCount(static record =>
                record.FinalStatus == LogicalRequestStatus.Succeeded && record.FinalStatusCode is >= 200 and < 300)
        };

        var performance = UsagePerformanceAggregator.Aggregate(selected).Overall;
        return new SidebarCostSnapshot(from, until, summary, performance);
    }

    private static bool IsDiagnostic(UsageRecord record)
        => record.RequestId.StartsWith("test-", StringComparison.OrdinalIgnoreCase)
            || record.PublicModelId.StartsWith("test-", StringComparison.OrdinalIgnoreCase);
}
