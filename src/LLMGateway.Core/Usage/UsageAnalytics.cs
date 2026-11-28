using System.Globalization;

namespace LLMGateway.Core.Usage;

public sealed record UsageAnalyticsSnapshot(
    UsageSummary Summary,
    IReadOnlyList<UsageGroup> ByHour,
    IReadOnlyList<UsageGroup> ByDay,
    IReadOnlyList<UsageGroup> ByMonth,
    IReadOnlyList<UsageGroup> ByProvider,
    IReadOnlyList<UsageGroup> ByProviderModel);

public enum UsageTrendGranularity
{
    All,
    Hour,
    Day,
    Month
}

public sealed class UsageAnalyticsAccumulator
{
    private readonly DateTimeOffset? _from;
    private readonly DateTimeOffset _until;
    private readonly TimeZoneInfo _timeZone;
    private readonly UsageTrendGranularity _trendGranularity;
    private readonly DateTime _olderMonthsCutoff;
    private readonly UsageSummaryAccumulator _summary = new();
    private readonly Dictionary<string, UsageSummaryAccumulator> _hours = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UsageSummaryAccumulator> _days = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UsageSummaryAccumulator> _months = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UsageSummaryAccumulator> _providers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UsageSummaryAccumulator> _providerModels = new(StringComparer.Ordinal);

    public UsageAnalyticsAccumulator(DateTimeOffset? from, DateTimeOffset until, TimeZoneInfo timeZone)
        : this(from, until, timeZone, UsageTrendGranularity.All)
    {
    }

    public UsageAnalyticsAccumulator(
        DateTimeOffset? from,
        DateTimeOffset until,
        TimeZoneInfo timeZone,
        UsageTrendGranularity trendGranularity)
    {
        _from = from?.ToUniversalTime();
        _until = until.ToUniversalTime();
        _timeZone = timeZone ?? throw new ArgumentNullException(nameof(timeZone));
        if (!Enum.IsDefined(trendGranularity))
        {
            throw new ArgumentOutOfRangeException(nameof(trendGranularity));
        }

        _trendGranularity = trendGranularity;

        var localUntil = TimeZoneInfo.ConvertTime(_until, _timeZone).DateTime;
        _olderMonthsCutoff = new DateTime(localUntil.Year, localUntil.Month, 1).AddMonths(-22);
    }

    public void Add(UsageRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var startedAt = record.StartedAt.ToUniversalTime();
        if ((_from is { } from && startedAt < from) || startedAt >= _until)
        {
            return;
        }

        _summary.Add(record);
        var local = TimeZoneInfo.ConvertTime(startedAt, _timeZone).DateTime;
        var dayKey = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        AddToGroup(_days, dayKey, record);

        if (_trendGranularity is UsageTrendGranularity.All or UsageTrendGranularity.Hour)
        {
            AddToGroup(_hours, local.ToString("yyyy-MM-dd HH", CultureInfo.InvariantCulture), record);
        }

        if (_trendGranularity is UsageTrendGranularity.All or UsageTrendGranularity.Month)
        {
            var monthKey = local < _olderMonthsCutoff
                ? $"before:{_olderMonthsCutoff:yyyy-MM}"
                : local.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            AddToGroup(_months, monthKey, record);
        }

        var firstAttempt = record.Attempts.FirstOrDefault();
        var assignedAttempt = record.Attempts.FirstOrDefault(static attempt => attempt.IsWinner) ?? firstAttempt;
        var providerKey = string.IsNullOrWhiteSpace(assignedAttempt?.ProviderId)
            ? "unassigned"
            : assignedAttempt.ProviderId;
        var modelKey = string.IsNullOrWhiteSpace(assignedAttempt?.ProviderModelId)
            ? "unassigned"
            : assignedAttempt.ProviderModelId;

        AddToGroup(_providers, providerKey, record);
        AddToGroup(_providerModels, modelKey, record);
    }

    public UsageAnalyticsSnapshot Build()
        => new(
            _summary.Build(),
            BuildGroups(_hours),
            BuildGroups(_days),
            BuildGroups(_months),
            BuildGroups(_providers),
            BuildGroups(_providerModels));

    private static void AddToGroup(
        Dictionary<string, UsageSummaryAccumulator> groups,
        string key,
        UsageRecord record)
    {
        if (!groups.TryGetValue(key, out var accumulator))
        {
            accumulator = new UsageSummaryAccumulator();
            groups.Add(key, accumulator);
        }

        accumulator.Add(record);
    }

    private static IReadOnlyList<UsageGroup> BuildGroups(Dictionary<string, UsageSummaryAccumulator> groups)
        => groups
            .Select(static pair => new UsageGroup(pair.Key, pair.Value.Build()))
            .OrderBy(static group => group.Key, StringComparer.Ordinal)
            .ToArray();
}

public enum UsageHeatmapDayStatus
{
    NoRequests,
    Complete,
    Partial,
    Unknown
}

public sealed record UsageHeatmapDay(
    DateOnly Date,
    long RequestCount,
    long AttemptCount,
    long? InputTokens,
    long? OutputTokens,
    bool HasMissingTokens)
{
    public long? TotalTokens => InputTokens is null && OutputTokens is null
        ? null
        : checked((InputTokens ?? 0) + (OutputTokens ?? 0));

    public UsageHeatmapDayStatus Status => RequestCount == 0
        ? UsageHeatmapDayStatus.NoRequests
        : AttemptCount == 0 || (InputTokens is null && OutputTokens is null)
            ? UsageHeatmapDayStatus.Unknown
            : HasMissingTokens || InputTokens is null || OutputTokens is null
                ? UsageHeatmapDayStatus.Partial
                : UsageHeatmapDayStatus.Complete;
}

public sealed class UsageHeatmapAccumulator
{
    private readonly int _year;
    private readonly TimeZoneInfo _timeZone;
    private readonly Dictionary<DateOnly, MutableDay> _days = [];

    public UsageHeatmapAccumulator(int year, TimeZoneInfo timeZone)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(year, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(year, 9998);
        _year = year;
        _timeZone = timeZone ?? throw new ArgumentNullException(nameof(timeZone));
    }

    public void Add(UsageRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var local = TimeZoneInfo.ConvertTime(record.StartedAt, _timeZone);
        var date = DateOnly.FromDateTime(local.DateTime);
        if (date.Year != _year)
        {
            return;
        }

        if (!_days.TryGetValue(date, out var day))
        {
            day = new MutableDay();
            _days.Add(date, day);
        }

        day.RequestCount++;
        foreach (var attempt in record.Attempts)
        {
            day.AttemptCount++;
            if (attempt.Tokens.InputTokens is { } input)
            {
                day.InputTokens = checked((day.InputTokens ?? 0) + input);
            }
            else
            {
                day.HasMissingTokens = true;
            }

            if (attempt.Tokens.OutputTokens is { } output)
            {
                day.OutputTokens = checked((day.OutputTokens ?? 0) + output);
            }
            else
            {
                day.HasMissingTokens = true;
            }
        }

        if (record.Attempts.Count == 0)
        {
            day.HasMissingTokens = true;
        }
    }

    public IReadOnlyList<UsageHeatmapDay> Build()
        => _days
            .OrderBy(static pair => pair.Key)
            .Select(static pair => new UsageHeatmapDay(
                pair.Key,
                pair.Value.RequestCount,
                pair.Value.AttemptCount,
                pair.Value.InputTokens,
                pair.Value.OutputTokens,
                pair.Value.HasMissingTokens))
            .ToArray();

    private sealed class MutableDay
    {
        public long RequestCount { get; set; }
        public long AttemptCount { get; set; }
        public long? InputTokens { get; set; }
        public long? OutputTokens { get; set; }
        public bool HasMissingTokens { get; set; }
    }
}

public static class UsageLocalTime
{
    public static DateTimeOffset StartOfDateUtc(DateOnly date, TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (timeZone.IsInvalidTime(local))
        {
            local = local.AddMinutes(1);
        }

        var offset = timeZone.IsAmbiguousTime(local)
            ? timeZone.GetAmbiguousTimeOffsets(local).Max()
            : timeZone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }
}
