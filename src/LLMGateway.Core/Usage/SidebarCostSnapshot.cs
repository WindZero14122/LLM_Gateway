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
        var summaryAccumulator = new UsageSummaryAccumulator(from, strictSucceededStatus: true);
        var performanceAccumulator = new UsagePerformanceAccumulator();

        foreach (var record in records)
        {
            if (record.StartedAt < from || record.StartedAt >= until || IsDiagnostic(record))
            {
                continue;
            }

            summaryAccumulator.Add(record);
            performanceAccumulator.Add(record);
        }

        return new SidebarCostSnapshot(from, until, summaryAccumulator.Build(), performanceAccumulator.BuildOverall());
    }

    public static bool IsDiagnostic(UsageRecord record)
        => record.RequestId.StartsWith("test-", StringComparison.OrdinalIgnoreCase)
            || record.PublicModelId.StartsWith("test-", StringComparison.OrdinalIgnoreCase);
}
