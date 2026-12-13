using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using LLMGateway.Core;
using LLMGateway.Core.Search;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Usage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace LLMGateway.App;

public sealed partial class UsagePage : Page
{
    private readonly UsagePageQueryScheduler _usageQueryScheduler = new();
    private IUsagePageHost? _host;
    private bool _pageInitialized;
    private bool _isActive;
    private string _usageRangeKey = "today";
    private int _usageLoadVersion;
    private int _usageRaceLoadVersion;
    private int _usageSearchLoadVersion;
    private int _usageHeatmapLoadVersion;
    private CancellationTokenSource? _usageLoadCancellation;
    private CancellationTokenSource? _usageHeatmapLoadCancellation;
    private UsageAnalyticsSnapshot? _usageAnalyticsSnapshot;
    private DateTimeOffset? _usageWindowFrom;
    private DateTimeOffset _usageWindowUntil;
    private DateOnly? _usageRangeStartDate;
    private DateOnly _usageWindowEndExclusiveDate;
    private DateOnly? _usageLoadedStartDate;
    private string? _usageLoadedRangeKey;
    private DateTimeOffset? _usageLastUpdatedAt;
    private IReadOnlyList<int> _usageHeatmapYears = [];
    private int? _usageHeatmapLoadedYear;
    private bool _usageHeatmapYearsLoaded;
    private int _usageGroupPageIndex;
    private string _usageGroupSortKey = "date";
    private bool _usageGroupSortDescending = true;
    private readonly Dictionary<UsageGroupSortCacheKey, IReadOnlyList<UsageGroupDisplayData>> _usageGroupSortCache = [];
    private IReadOnlyList<UsageGroupDisplayData> _usageSortedGroups = [];
    private int _usageAnalyticsGeneration;
    private int _usageGroupSortVersion;
    private int _searchGroupPageIndex;
    private IReadOnlyList<SearchRequestGroupRow> _searchSortedGroups = [];
    private int _racePageIndex;
    private IReadOnlyList<RaceStatRow> _raceSortedRows = [];
    private int _usageMainMetricColumns = -1;
    private int _usageSecondaryMetricColumns = -1;
    private bool _usageGroupCompactLayout;
    private double _usageAvailableWidth;
    private bool _usageLayoutUpdateQueued;

    private readonly record struct UsageGroupSortCacheKey(
        int SnapshotGeneration,
        UsageGroupBy GroupBy,
        string SortKey,
        bool Descending);

    private sealed record UsageGroupDisplayData(UsageGroup Group, string DisplayName);

    public ObservableCollection<UsageGroupRow> UsageGroups { get; } = new();
    public ObservableCollection<UsageTrendRow> UsageTrendPoints { get; } = new();
    public ObservableCollection<SearchRequestGroupRow> SearchUsageGroups { get; } = new();
    public ObservableCollection<RaceStatRow> RaceStats { get; } = new();

    public UsagePage()
    {
        InitializeComponent();
        UsageRangeCombo.Items.Add("今天");
        UsageRangeCombo.Items.Add("昨日");
        UsageRangeCombo.Items.Add("最近 7 天");
        UsageRangeCombo.Items.Add("最近 30 天");
        UsageRangeCombo.Items.Add("本月");
        UsageRangeCombo.Items.Add("全部");
        UsageRangeCombo.SelectedIndex = 2;
        UsageGroupCombo.Items.Add("按日期");
        UsageGroupCombo.Items.Add("按供应商");
        UsageGroupCombo.Items.Add("按模型");
        UsageGroupCombo.SelectedIndex = 0;
        UsageTrendMetricCombo.Items.Add("请求数");
        UsageTrendMetricCombo.Items.Add("估算成本");
        UsageTrendMetricCombo.Items.Add("Token 用量");
        UsageTrendMetricCombo.Items.Add("成功率");
        UsageTrendMetricCombo.SelectedIndex = 0;
        SearchUsageGroupCombo.Items.Add("按日期");
        SearchUsageGroupCombo.Items.Add("按搜索供应商");
        SearchUsageGroupCombo.SelectedIndex = 0;
        UsageHeatmap.YearRequested += UsageHeatmap_YearRequested;
        UsageHeatmap.RefreshRequested += UsageHeatmap_RefreshRequested;
        _pageInitialized = true;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not IUsagePageHost host)
        {
            throw new InvalidOperationException("UsagePage requires an IUsagePageHost navigation parameter.");
        }

        _host = host;
        _isActive = true;
        _ = LoadUsageAsync();
    }

    public async Task RefreshFromNavigationAsync()
    {
        if (_host is null)
        {
            throw new InvalidOperationException("UsagePage has not been initialized by its host.");
        }

        _isActive = true;
        await LoadUsageAsync();
    }

    public void Deactivate()
    {
        if (!_isActive)
        {
            return;
        }

        _isActive = false;
        InvalidateUsageQueries();
    }

    private void InvalidateUsageQueries()
    {
        _usageLoadVersion++;
        _usageHeatmapLoadVersion++;
        _usageRaceLoadVersion++;
        _usageSearchLoadVersion++;
        _usageGroupSortVersion++;
        _usageQueryScheduler.CancelAll();
        _usageLoadCancellation?.Cancel();
        _usageHeatmapLoadCancellation?.Cancel();
        UsageLoadingPanel.Visibility = Visibility.Collapsed;
        UsageHeatmap.SetLoading(false);
        UsageRaceLoadingPanel.Visibility = Visibility.Collapsed;
        SearchUsageLoadingPanel.Visibility = Visibility.Collapsed;
        SearchUsagePreviousPageButton.IsEnabled = false;
        SearchUsageNextPageButton.IsEnabled = false;
        UsageRacePreviousPageButton.IsEnabled = false;
        UsageRaceNextPageButton.IsEnabled = false;
        RefreshUsageButton.IsEnabled = true;
    }

    private void UsageSection_SizeChanged(object sender, SizeChangedEventArgs e)
        => ScheduleUsageMetricLayout(e.NewSize.Width);

    private (DateOnly? StartDate, DateOnly EndExclusiveDate, DateTimeOffset? From, DateTimeOffset Until) GetUsageWindow(DateTimeOffset now)
    {
        var localNow = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local);
        var today = DateOnly.FromDateTime(localNow.DateTime);
        var startDate = _usageRangeKey switch
        {
            "yesterday" => today.AddDays(-1),
            "week" => today.AddDays(-6),
            "month30" => today.AddDays(-29),
            "month" => new DateOnly(today.Year, today.Month, 1),
            "all" => (DateOnly?)null,
            _ => today
        };
        var endExclusiveDate = _usageRangeKey == "yesterday" ? today : today.AddDays(1);
        var until = _usageRangeKey == "yesterday"
            ? UsageLocalTime.StartOfDateUtc(endExclusiveDate, TimeZoneInfo.Local)
            : now.ToUniversalTime();
        DateTimeOffset? from = startDate is { } date
            ? UsageLocalTime.StartOfDateUtc(date, TimeZoneInfo.Local)
            : null;
        return (startDate, endExclusiveDate, from, until);
    }

    private async Task LoadUsageAsync(bool forceHeatmap = false)
    {
        var version = ++_usageLoadVersion;
        var rangeKey = _usageRangeKey;
        var cancellation = new CancellationTokenSource();
        var previousCancellation = _usageLoadCancellation;
        _usageLoadCancellation = cancellation;
        previousCancellation?.Cancel();

        var window = GetUsageWindow(DateTimeOffset.UtcNow);
        var sameRange = _usageAnalyticsSnapshot is not null &&
            _usageLoadedRangeKey == _usageRangeKey &&
            _usageLoadedStartDate == window.StartDate;
        _usageWindowFrom = window.From;
        _usageWindowUntil = window.Until;
        _usageRangeStartDate = window.StartDate;
        _usageWindowEndExclusiveDate = window.EndExclusiveDate;
        UsageRangeDescriptionText.Text = FormatUsageRangeDescription(window.StartDate, window.EndExclusiveDate, window.Until);
        UsageLoadingPanel.Visibility = Visibility.Visible;
        UsageErrorInfoBar.IsOpen = false;
        RefreshUsageButton.IsEnabled = false;
        if (!sameRange)
        {
            _usageAnalyticsSnapshot = null;
            _usageLoadedRangeKey = null;
            _usageLoadedStartDate = null;
            _usageLastUpdatedAt = null;
            UsageUpdatedAtText.Text = "尚未刷新";
            ClearUsageResults();
        }

        try
        {
            var granularity = GetUsageTrendGranularity(rangeKey);
            var snapshot = await _usageQueryScheduler.RunLatestAsync(
                UsagePageQueryKind.Overview,
                token => _host!.GetUsageAnalyticsSnapshotAsync(
                    window.From,
                    window.Until,
                    TimeZoneInfo.Local,
                    granularity,
                    token),
                cancellation.Token);
            if (!IsUsageLoadCurrent(version))
            {
                return;
            }

            _usageAnalyticsSnapshot = snapshot;
            _usageAnalyticsGeneration++;
            _usageGroupSortCache.Clear();
            _usageSortedGroups = [];
            _usageGroupSortVersion++;
            _usageGroupPageIndex = 0;
            _usageLoadedRangeKey = rangeKey;
            _usageLoadedStartDate = window.StartDate;
            _usageLastUpdatedAt = DateTimeOffset.UtcNow;
            UpdateUsageSummary(snapshot.Summary);
            if (CurrentUsageViewKey() == "overview")
            {
                RenderUsageTrend();
                await LoadSortedUsageGroupsAsync(version, cancellation.Token);
            }

            if (!IsUsageLoadCurrent(version))
            {
                return;
            }

            UsageUpdatedAtText.Text = $"更新于 {TimeZoneInfo.ConvertTime(_usageLastUpdatedAt.Value, TimeZoneInfo.Local):HH:mm:ss}";

            if (CurrentUsageViewKey() == "overview")
            {
                await LoadUsageHeatmapAsync(forceHeatmap, parentToken: cancellation.Token);
            }

            if (CurrentUsageViewKey() == "race")
            {
                await LoadRaceStatsAsync(window.From, window.Until, version, cancellation.Token);
            }
            else if (CurrentUsageViewKey() == "search")
            {
                await LoadSearchUsageAsync(window.From, window.Until, version, cancellation.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"使用统计加载失败: {exception.Message}");
            UsageErrorInfoBar.Message = "无法读取本地统计数据库。请检查数据目录后重试。";
            UsageErrorInfoBar.IsOpen = true;
        }
        finally
        {
            if (IsUsageLoadCurrent(version))
            {
                UsageLoadingPanel.Visibility = Visibility.Collapsed;
                RefreshUsageButton.IsEnabled = true;
            }

            if (ReferenceEquals(_usageLoadCancellation, cancellation))
            {
                _usageLoadCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private static UsageTrendGranularity GetUsageTrendGranularity(string rangeKey)
        => rangeKey switch
        {
            "today" or "yesterday" => UsageTrendGranularity.Hour,
            "all" => UsageTrendGranularity.Month,
            _ => UsageTrendGranularity.Day
        };

    private bool IsUsageLoadCurrent(int version)
        => version == _usageLoadVersion && _isActive;

    private string FormatUsageRangeDescription(DateOnly? startDate, DateOnly endExclusiveDate, DateTimeOffset until)
    {
        var end = TimeZoneInfo.ConvertTime(until.AddTicks(-1), TimeZoneInfo.Local);
        var timeRange = startDate is { } start
            ? $"{start:yyyy-MM-dd} 至 {DateOnly.FromDateTime(end.DateTime):yyyy-MM-dd}"
            : "全部历史";
        return $"{timeRange} · 本地时间";
    }

    private void UpdateUsageSummary(UsageSummary summary)
    {
        UsageRequestCountText.Text = summary.RequestCount.ToString("N0");
        UsageSuccessCountText.Text = summary.RequestCount > 0
            ? $"{(double)summary.SuccessfulRequestCount / summary.RequestCount:P1}"
            : "未知";
        ToolTipService.SetToolTip(UsageSuccessCountText,
            $"成功 {summary.SuccessfulRequestCount:N0} / 请求 {summary.RequestCount:N0}");
        UsageTokensText.Text = FormatTokens(summary.InputTokens, summary.OutputTokens, 1);
        UsageCostText.Text = summary.EstimatedCost is { } cost
            ? DisplayFormatters.FormatCost(cost, 1)
            : "未知";
        ToolTipService.SetToolTip(UsageCostText, "按请求记录中的供应商计价快照估算，USD 按 1:6.8 折算为 CNY。");

        var cacheHit = summary.CacheHitRate is { } hit ? $"{hit:P1}" : "未知";
        var savings = summary.CacheSavings is { } savedCost
            ? DisplayFormatters.FormatCost(savedCost, 1)
            : "未知";
        UsageCacheText.Text = summary.CacheHitRate is null && summary.CacheSavings is null
            ? "未知"
            : $"{cacheHit} / {savings}";
        ToolTipService.SetToolTip(UsageCacheText, SidebarCostPresentation.CacheRateExplanation(summary));
        var duration = DisplayFormatters.FormatDurationMilliseconds(summary.AverageDurationMilliseconds, 1);
        var ttft = DisplayFormatters.FormatDurationMilliseconds(summary.AverageTimeToFirstMeaningfulOutputMilliseconds, 1);
        UsageDurationText.Text = $"{ttft} / {duration}";
        UsageAttemptCountText.Text = summary.AttemptCount.ToString("N0");
    }

    private void ClearUsageResults()
    {
        UsageRequestCountText.Text = "0";
        UsageSuccessCountText.Text = "未知";
        UsageTokensText.Text = "未知";
        UsageCostText.Text = "未知";
        UsageCacheText.Text = "未知";
        UsageDurationText.Text = "未知";
        UsageAttemptCountText.Text = "0";
        UsageTrendPoints.Clear();
        UsageGroups.Clear();
        UsageGroupsEmptyText.Visibility = Visibility.Collapsed;
        UsagePageText.Text = string.Empty;
        UsagePreviousPageButton.IsEnabled = false;
        UsageNextPageButton.IsEnabled = false;
        _usageGroupSortCache.Clear();
        RaceStats.Clear();
        SearchUsageGroups.Clear();
        SearchRequestCountText.Text = "0";
        SearchSuccessRateText.Text = "未知";
        SearchAverageDurationText.Text = "未知";
        SearchResultCountText.Text = "0";
        SearchUsageEmptyText.Visibility = Visibility.Visible;
        SearchUsageErrorInfoBar.IsOpen = false;
        SearchUsageLoadingPanel.Visibility = Visibility.Collapsed;
        SearchUsagePreviousPageButton.IsEnabled = false;
        SearchUsageNextPageButton.IsEnabled = false;
        UsageRaceEmptyText.Visibility = Visibility.Collapsed;
        UsageRaceLimitInfo.IsOpen = false;
        UsageRaceLoadingPanel.Visibility = Visibility.Collapsed;
        UsageRacePreviousPageButton.IsEnabled = false;
        UsageRaceNextPageButton.IsEnabled = false;
        _usageSortedGroups = [];
        _searchSortedGroups = [];
        _raceSortedRows = [];
        _searchGroupPageIndex = 0;
        _racePageIndex = 0;
        SearchUsagePageText.Text = "0 项";
        UsageRacePageText.Text = "0 项";
    }

    private void RenderUsageTrend()
    {
        UsageTrendPoints.Clear();
        if (_usageAnalyticsSnapshot is not { } snapshot)
        {
            return;
        }

        var metric = UsageTrendMetricCombo.SelectedIndex switch
        {
            1 => UsageTrendMetric.Cost,
            2 => UsageTrendMetric.Tokens,
            3 => UsageTrendMetric.SuccessRate,
            _ => UsageTrendMetric.Requests
        };
        var buckets = GetUsageTrendBuckets(snapshot);
        var values = buckets.Select(bucket => GetTrendValue(bucket.Summary, metric)).ToArray();
        var max = values.Where(static value => value is > 0).Select(static value => value!.Value).DefaultIfEmpty(1).Max();
        for (var index = 0; index < buckets.Count; index++)
        {
            UsageTrendPoints.Add(new UsageTrendRow(buckets[index].Label, buckets[index].Key,
                buckets[index].Summary, metric, values[index], max));
        }

        UsageTrendDescriptionText.Text = metric switch
        {
            UsageTrendMetric.Cost => "估算人民币成本 · 本地时间",
            UsageTrendMetric.Tokens => "已记录输入与输出 Token · 本地时间",
            UsageTrendMetric.SuccessRate => "成功逻辑请求占比 · 本地时间",
            _ => "逻辑请求数 · 本地时间"
        };
    }

    private IReadOnlyList<(string Key, string Label, UsageSummary Summary)> GetUsageTrendBuckets(UsageAnalyticsSnapshot snapshot)
    {
        var localUntil = TimeZoneInfo.ConvertTime(_usageWindowUntil, TimeZoneInfo.Local);
        var today = DateOnly.FromDateTime(localUntil.DateTime);
        var metricGroups = _usageRangeKey switch
        {
            "today" or "yesterday" => snapshot.ByHour,
            "all" => snapshot.ByMonth,
            _ => snapshot.ByDay
        };
        var byKey = metricGroups.ToDictionary(static group => group.Key, static group => group.Summary, StringComparer.Ordinal);
        var buckets = new List<(string Key, string Label, UsageSummary Summary)>();

        if (_usageRangeKey is "today" or "yesterday")
        {
            var date = _usageRangeStartDate ?? today;
            var lastHour = _usageRangeKey == "today" ? localUntil.Hour : 23;
            for (var hour = 0; hour <= lastHour; hour++)
            {
                var key = $"{date:yyyy-MM-dd} {hour:00}";
                buckets.Add((key, hour.ToString("00", CultureInfo.InvariantCulture),
                    byKey.GetValueOrDefault(key, EmptyUsageSummary())));
            }

            return buckets;
        }

        if (_usageRangeKey == "all")
        {
            var beforeKey = metricGroups.FirstOrDefault(static group => group.Key.StartsWith("before:", StringComparison.Ordinal))?.Key;
            if (beforeKey is not null)
            {
                buckets.Add((beforeKey, "更早", byKey[beforeKey]));
            }

            var firstMonth = new DateOnly(localUntil.Year, localUntil.Month, 1).AddMonths(-22);
            var currentMonth = new DateOnly(localUntil.Year, localUntil.Month, 1);
            for (var month = firstMonth; month <= currentMonth; month = month.AddMonths(1))
            {
                var key = month.ToString("yyyy-MM", CultureInfo.InvariantCulture);
                buckets.Add((key, month.ToString("M月", CultureInfo.CurrentCulture),
                    byKey.GetValueOrDefault(key, EmptyUsageSummary())));
            }

            return buckets;
        }

        var startDate = _usageRangeStartDate ?? today;
        for (var day = startDate; day < _usageWindowEndExclusiveDate; day = day.AddDays(1))
        {
            var key = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var label = _usageRangeKey == "week"
                ? day.ToString("ddd", CultureInfo.CurrentCulture)
                : day.ToString("M/d", CultureInfo.CurrentCulture);
            buckets.Add((key, label, byKey.GetValueOrDefault(key, EmptyUsageSummary())));
        }

        return buckets;
    }

    private static double? GetTrendValue(UsageSummary summary, UsageTrendMetric metric)
    {
        if (summary.RequestCount == 0)
        {
            return metric == UsageTrendMetric.SuccessRate ? null : 0d;
        }

        return metric switch
        {
            UsageTrendMetric.Cost => summary.EstimatedCost is { } cost ? (double)cost : null,
            UsageTrendMetric.Tokens => summary.InputTokens is null && summary.OutputTokens is null
                ? null
                : checked((double)((summary.InputTokens ?? 0) + (summary.OutputTokens ?? 0))),
            UsageTrendMetric.SuccessRate => (double)summary.SuccessfulRequestCount / summary.RequestCount,
            _ => summary.RequestCount
        };
    }

    private static UsageSummary EmptyUsageSummary()
        => new(0, 0, 0, null, null, null, null, 0m, null, null);

    private void RenderUsageGroups()
    {
        UsageGroups.Clear();
        var total = _usageSortedGroups.Count;
        var pageCount = Math.Max(1, (int)Math.Ceiling(total / 20d));
        _usageGroupPageIndex = Math.Clamp(_usageGroupPageIndex, 0, pageCount - 1);
        foreach (var item in _usageSortedGroups.Skip(_usageGroupPageIndex * 20).Take(20))
        {
            UsageGroups.Add(new UsageGroupRow(item.Group, item.DisplayName, _usageGroupCompactLayout));
        }

        UsageGroupsEmptyText.Visibility = total == 0 ? Visibility.Visible : Visibility.Collapsed;
        UsagePageText.Text = total == 0
            ? "0 项"
            : $"{_usageGroupPageIndex * 20 + 1}–{Math.Min((_usageGroupPageIndex + 1) * 20, total)} / {total}";
        UsagePreviousPageButton.IsEnabled = _usageGroupPageIndex > 0;
        UsageNextPageButton.IsEnabled = _usageGroupPageIndex + 1 < pageCount;
    }

    private async Task LoadSortedUsageGroupsAsync(int version, CancellationToken cancellationToken)
    {
        if (_usageAnalyticsSnapshot is not { } snapshot)
        {
            _usageSortedGroups = [];
            RenderUsageGroups();
            return;
        }

        var sortVersion = ++_usageGroupSortVersion;
        var generation = _usageAnalyticsGeneration;
        var groupBy = UsageGroupCombo.SelectedIndex switch
        {
            1 => UsageGroupBy.Provider,
            2 => UsageGroupBy.ProviderModel,
            _ => UsageGroupBy.Day
        };
        var key = new UsageGroupSortCacheKey(generation, groupBy, _usageGroupSortKey, _usageGroupSortDescending);
        if (!_usageGroupSortCache.TryGetValue(key, out var sorted))
        {
            var catalog = _host!.GetDisplayCatalog();
            var providerNames = catalog.ProviderNames;
            var modelsById = catalog.ModelsById;
            var sourceGroups = groupBy switch
            {
                UsageGroupBy.Provider => snapshot.ByProvider,
                UsageGroupBy.ProviderModel => snapshot.ByProviderModel,
                _ => snapshot.ByDay
            };

            try
            {
                sorted = await _usageQueryScheduler.RunLatestAsync(
                    UsagePageQueryKind.GroupSort,
                    _ => Task.FromResult(BuildSortedUsageGroups(sourceGroups, groupBy, providerNames, modelsById, key.SortKey, key.Descending)),
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (!IsUsageLoadCurrent(version) || sortVersion != _usageGroupSortVersion || generation != _usageAnalyticsGeneration)
            {
                return;
            }

            _usageGroupSortCache[key] = sorted;
        }

        if (!IsUsageLoadCurrent(version) || sortVersion != _usageGroupSortVersion || generation != _usageAnalyticsGeneration)
        {
            return;
        }

        _usageSortedGroups = sorted;
        RenderUsageGroups();
    }

    private static IReadOnlyList<UsageGroupDisplayData> BuildSortedUsageGroups(
        IReadOnlyList<UsageGroup> sourceGroups,
        UsageGroupBy groupBy,
        IReadOnlyDictionary<string, string> providerNames,
        IReadOnlyDictionary<string, StoredProviderModel> modelsById,
        string sortKey,
        bool descending)
    {
        var rows = sourceGroups.Select(group => new UsageGroupDisplayData(group, groupBy switch
        {
            UsageGroupBy.Provider when group.Key == "unassigned" => "未分配供应商",
            UsageGroupBy.Provider => providerNames.GetValueOrDefault(group.Key, "已删除的供应商"),
            UsageGroupBy.ProviderModel when group.Key == "unassigned" => "未分配模型",
            UsageGroupBy.ProviderModel => ResolveUsageModelDisplayName(group.Key, modelsById, providerNames),
            _ => group.Key
        }));

        IOrderedEnumerable<UsageGroupDisplayData> ordered = sortKey switch
        {
            "cost" when descending => rows.OrderBy(static row => row.Group.Summary.EstimatedCost is null).ThenByDescending(static row => row.Group.Summary.EstimatedCost),
            "cost" => rows.OrderBy(static row => row.Group.Summary.EstimatedCost is null).ThenBy(static row => row.Group.Summary.EstimatedCost),
            "success" when descending => rows.OrderBy(static row => row.Group.Summary.RequestCount == 0).ThenByDescending(static row => row.Group.Summary.RequestCount == 0 ? null : (double?)row.Group.Summary.SuccessfulRequestCount / row.Group.Summary.RequestCount),
            "success" => rows.OrderBy(static row => row.Group.Summary.RequestCount == 0).ThenBy(static row => row.Group.Summary.RequestCount == 0 ? null : (double?)row.Group.Summary.SuccessfulRequestCount / row.Group.Summary.RequestCount),
            "input" when descending => rows.OrderBy(static row => row.Group.Summary.InputTokens is null).ThenByDescending(static row => row.Group.Summary.InputTokens),
            "input" => rows.OrderBy(static row => row.Group.Summary.InputTokens is null).ThenBy(static row => row.Group.Summary.InputTokens),
            "output" when descending => rows.OrderBy(static row => row.Group.Summary.OutputTokens is null).ThenByDescending(static row => row.Group.Summary.OutputTokens),
            "output" => rows.OrderBy(static row => row.Group.Summary.OutputTokens is null).ThenBy(static row => row.Group.Summary.OutputTokens),
            "date" when descending => rows.OrderByDescending(static row => row.Group.Key, StringComparer.Ordinal),
            "date" => rows.OrderBy(static row => row.Group.Key, StringComparer.Ordinal),
            "requests" when descending => rows.OrderByDescending(static row => row.Group.Summary.RequestCount),
            _ => rows.OrderBy(static row => row.Group.Summary.RequestCount)
        };

        return ordered
            .ThenBy(static row => row.DisplayName, StringComparer.Ordinal)
            .ToArray();
    }

    private void ToggleUsageGroupSort(string key)
    {
        if (_usageGroupSortKey == key)
        {
            _usageGroupSortDescending = !_usageGroupSortDescending;
        }
        else
        {
            _usageGroupSortKey = key;
            _usageGroupSortDescending = true;
        }

        UpdateUsageSortHeaders();
        _usageGroupPageIndex = 0;
        _ = LoadSortedUsageGroupsAsync(_usageLoadVersion, CancellationToken.None);
    }

    private void UpdateUsageSortHeaders()
    {
        UsageSortRequestsButton.Content = GetSortHeader("requests", "请求数");
        UsageSortSuccessButton.Content = GetSortHeader("success", "成功率");
        UsageSortInputButton.Content = GetSortHeader("input", "输入 Token");
        UsageSortOutputButton.Content = GetSortHeader("output", "输出 Token");
        UsageSortCostButton.Content = GetSortHeader("cost", "估算成本");
    }

    private string GetSortHeader(string key, string label)
        => _usageGroupSortKey != key ? label : label + (_usageGroupSortDescending ? " ↓" : " ↑");

    private string _selectedUsageSubview = "overview";

    private string CurrentUsageViewKey() => _selectedUsageSubview;

    public bool IsActive => _isActive;

    private void UpdateUsageSubviewVisibility()
    {
        var view = CurrentUsageViewKey();
        UsageOverviewSection.Visibility = view == "overview" ? Visibility.Visible : Visibility.Collapsed;
        UsageRaceSection.Visibility = view == "race" ? Visibility.Visible : Visibility.Collapsed;
        SearchUsageSection.Visibility = view == "search" ? Visibility.Visible : Visibility.Collapsed;
    }

    public Task SelectSubviewAsync(string view, bool reloadSummary) => UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (view is not ("overview" or "race" or "search"))
            return;

        _selectedUsageSubview = view;
        UpdateUsageSubviewVisibility();
        if (reloadSummary)
        {
            await RefreshFromNavigationAsync();
            return;
        }
        if (view != "race")
        {
            _usageRaceLoadVersion++;
            _usageQueryScheduler.Cancel(UsagePageQueryKind.Race);
            UsageRaceLoadingPanel.Visibility = Visibility.Collapsed;
        }

        if (view != "search")
        {
            _usageSearchLoadVersion++;
            _usageQueryScheduler.Cancel(UsagePageQueryKind.Search);
            SearchUsageLoadingPanel.Visibility = Visibility.Collapsed;
        }

        if (view != "overview")
        {
            _usageGroupSortVersion++;
            _usageQueryScheduler.Cancel(UsagePageQueryKind.GroupSort);
            _usageHeatmapLoadVersion++;
            _usageQueryScheduler.Cancel(UsagePageQueryKind.Heatmap);
            UsageHeatmap.SetLoading(false);
        }

        if (!_isActive || _usageAnalyticsSnapshot is null)
        {
            return;
        }

        var version = _usageLoadVersion;
        try
        {
            if (view == "overview")
            {
                await LoadSortedUsageGroupsAsync(version, CancellationToken.None);
                RenderUsageTrend();
                if (_usageHeatmapLoadedYear != UsageHeatmap.SelectedYear)
                {
                    await LoadUsageHeatmapAsync(force: false, year: UsageHeatmap.SelectedYear);
                }
            }
            else if (view == "race")
            {
                await LoadRaceStatsAsync(_usageWindowFrom, _usageWindowUntil, version, CancellationToken.None);
            }
            else if (view == "search")
            {
                await LoadSearchUsageAsync(_usageWindowFrom, _usageWindowUntil, version, CancellationToken.None);
            }
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"使用统计分视图加载失败: {exception.Message}");
            if (version == _usageLoadVersion && (view is "race" or "overview"))
            {
                UsageErrorInfoBar.Message = view == "race"
                    ? "无法读取竞争统计，请重试刷新。"
                    : "无法整理用量明细，请重试刷新。";
                UsageErrorInfoBar.IsOpen = true;
            }
        }
    }, nameof(SelectSubviewAsync), _ =>
    {
        UsageErrorInfoBar.Message = "无法切换统计视图，请重试刷新。";
        UsageErrorInfoBar.IsOpen = true;
    });

    private void UsageHeatmap_YearRequested(object? sender, int year)
        => _ = LoadUsageHeatmapAsync(force: false, year: year);

    private void UsageHeatmap_RefreshRequested(object? sender, EventArgs e)
        => _ = LoadUsageHeatmapAsync(force: true, year: UsageHeatmap.SelectedYear);

    private async Task LoadUsageHeatmapAsync(bool force, int? year = null, CancellationToken parentToken = default)
    {
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        var previousCancellation = _usageHeatmapLoadCancellation;
        _usageHeatmapLoadCancellation = cancellation;
        previousCancellation?.Cancel();
        var version = ++_usageHeatmapLoadVersion;
        var currentYear = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.Local).DateTime).Year;

        try
        {
            var selectedYear = year ?? (UsageHeatmap.SelectedYear == 0 ? currentYear : UsageHeatmap.SelectedYear);
            if (!force && _usageHeatmapLoadedYear == selectedYear)
            {
                UsageHeatmap.SetLoading(false);
                UsageHeatmap.RestoreDisplayedYearSelection();
                return;
            }

            UsageHeatmap.SetError(null);
            UsageHeatmap.SetLoading(true);
            var loadYears = !_usageHeatmapYearsLoaded;
            var cachedYears = _usageHeatmapYears;
            var (years, days) = await _usageQueryScheduler.RunLatestAsync(
                UsagePageQueryKind.Heatmap,
                async token =>
                {
                    var availableYears = loadYears
                        ? await _host!.GetUsageYearsAsync(TimeZoneInfo.Local, token)
                        : cachedYears;
                    var snapshot = await _host!.GetHeatmapSnapshotAsync(selectedYear, TimeZoneInfo.Local, token);
                    return (availableYears, snapshot);
                },
                cancellation.Token);
            if (version != _usageHeatmapLoadVersion ||
                !_isActive ||
                CurrentUsageViewKey() != "overview")
            {
                return;
            }

            if (loadYears)
            {
                _usageHeatmapYears = years.Append(currentYear).Distinct().OrderDescending().ToArray();
                _usageHeatmapYearsLoaded = true;
            }

            UsageHeatmap.ApplySnapshot(_usageHeatmapYears, selectedYear, days);
            _usageHeatmapLoadedYear = selectedYear;
        }
        catch (OperationCanceledException)
        {
            if (version == _usageHeatmapLoadVersion && CurrentUsageViewKey() == "overview")
            {
                UsageHeatmap.SetLoading(false);
            }
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"年度用量热力图加载失败: {exception.Message}");
            if (version == _usageHeatmapLoadVersion && CurrentUsageViewKey() == "overview")
            {
                UsageHeatmap.SetLoading(false);
                UsageHeatmap.SetError("无法读取所选年度的统计数据，请重试。");
            }
        }
        finally
        {
            if (ReferenceEquals(_usageHeatmapLoadCancellation, cancellation))
            {
                _usageHeatmapLoadCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private void UsageSortRequests_Click(object sender, RoutedEventArgs e)
        => ToggleUsageGroupSort("requests");

    private void UsageSortSuccess_Click(object sender, RoutedEventArgs e)
        => ToggleUsageGroupSort("success");

    private void UsageSortInput_Click(object sender, RoutedEventArgs e)
        => ToggleUsageGroupSort("input");

    private void UsageSortOutput_Click(object sender, RoutedEventArgs e)
        => ToggleUsageGroupSort("output");

    private void UsageSortCost_Click(object sender, RoutedEventArgs e)
        => ToggleUsageGroupSort("cost");

    private void UsagePreviousPageButton_Click(object sender, RoutedEventArgs e)
    {
        _usageGroupPageIndex = Math.Max(0, _usageGroupPageIndex - 1);
        RenderUsageGroups();
    }

    private void UsageNextPageButton_Click(object sender, RoutedEventArgs e)
    {
        _usageGroupPageIndex++;
        RenderUsageGroups();
    }

    private void SearchUsagePreviousPageButton_Click(object sender, RoutedEventArgs e)
    {
        _searchGroupPageIndex = Math.Max(0, _searchGroupPageIndex - 1);
        RenderSearchUsagePage();
    }

    private void SearchUsageNextPageButton_Click(object sender, RoutedEventArgs e)
    {
        _searchGroupPageIndex++;
        RenderSearchUsagePage();
    }

    private void UsageRacePreviousPageButton_Click(object sender, RoutedEventArgs e)
    {
        _racePageIndex = Math.Max(0, _racePageIndex - 1);
        RenderRaceStatsPage();
    }

    private void UsageRaceNextPageButton_Click(object sender, RoutedEventArgs e)
    {
        _racePageIndex++;
        RenderRaceStatsPage();
    }

    private void RenderSearchUsagePage()
    {
        SearchUsageGroups.Clear();
        var total = _searchSortedGroups.Count;
        var pageCount = Math.Max(1, (int)Math.Ceiling(total / 20d));
        _searchGroupPageIndex = Math.Clamp(_searchGroupPageIndex, 0, pageCount - 1);
        foreach (var row in _searchSortedGroups.Skip(_searchGroupPageIndex * 20).Take(20))
        {
            SearchUsageGroups.Add(row);
        }

        SearchUsagePageText.Text = total == 0
            ? "0 项"
            : $"{_searchGroupPageIndex * 20 + 1}–{Math.Min((_searchGroupPageIndex + 1) * 20, total)} / {total}";
        SearchUsagePreviousPageButton.IsEnabled = _searchGroupPageIndex > 0;
        SearchUsageNextPageButton.IsEnabled = _searchGroupPageIndex + 1 < pageCount;
    }

    private void RenderRaceStatsPage()
    {
        RaceStats.Clear();
        var total = _raceSortedRows.Count;
        var pageCount = Math.Max(1, (int)Math.Ceiling(total / 20d));
        _racePageIndex = Math.Clamp(_racePageIndex, 0, pageCount - 1);
        foreach (var row in _raceSortedRows.Skip(_racePageIndex * 20).Take(20))
        {
            RaceStats.Add(row);
        }

        UsageRacePageText.Text = total == 0
            ? "0 项"
            : $"{_racePageIndex * 20 + 1}–{Math.Min((_racePageIndex + 1) * 20, total)} / {total}";
        UsageRacePreviousPageButton.IsEnabled = _racePageIndex > 0;
        UsageRaceNextPageButton.IsEnabled = _racePageIndex + 1 < pageCount;
    }

    private void ScheduleUsageMetricLayout(double width)
    {
        _usageAvailableWidth = width > 0 ? width : UsageSectionRoot.ActualWidth;
        if (_usageLayoutUpdateQueued)
        {
            return;
        }

        _usageLayoutUpdateQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            _usageLayoutUpdateQueued = false;
            var availableWidth = _usageAvailableWidth > 0 ? _usageAvailableWidth : UsageSectionRoot.ActualWidth;
            ApplyUsageMetricLayout(availableWidth);
        }))
        {
            _usageLayoutUpdateQueued = false;
        }
    }

    private void ApplyChartLayout(double availableWidth)
    {
        var sideBySide = UsageChartLayout.FitsSideBySide(availableWidth);
        if ((Grid.GetColumn(UsageHeatmap) == 1) == sideBySide)
        {
            return;
        }

        UsageChartsGrid.ColumnDefinitions[1].Width = new GridLength(sideBySide ? UsageChartLayout.CalendarWidth : 0);
        UsageChartsGrid.ColumnSpacing = sideBySide ? UsageChartLayout.Gap : 0;
        UsageChartsGrid.RowSpacing = sideBySide ? 0 : 20;
        Grid.SetRow(UsageHeatmap, sideBySide ? 0 : 1);
        Grid.SetColumn(UsageHeatmap, sideBySide ? 1 : 0);
    }

    private void UsageTrendSlots_Loaded(object sender, RoutedEventArgs e)
        => UpdateTrendSlotWidth((VariableSizedWrapGrid)sender, UsageTrendViewport.ActualWidth);

    private void UsageTrendViewport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (UsageTrendList.ItemsPanelRoot is VariableSizedWrapGrid panel)
        {
            UpdateTrendSlotWidth(panel, e.NewSize.Width);
        }
    }

    private static void UpdateTrendSlotWidth(VariableSizedWrapGrid panel, double viewport)
    {
        var slot = UsageChartLayout.TrendSlot(viewport);
        if (panel.ItemWidth != slot)
        {
            panel.ItemWidth = slot;
        }
    }

    private void ApplyUsageMetricLayout(double availableWidth)
    {
        ApplyChartLayout(availableWidth);
        var mainColumns = availableWidth >= 930 ? 4 : availableWidth >= 580 ? 2 : 1;
        var secondaryColumns = availableWidth >= 930 ? 3 : availableWidth >= 580 ? 2 : 1;
        var compactGroups = availableWidth < 800;
        if (mainColumns == _usageMainMetricColumns &&
            secondaryColumns == _usageSecondaryMetricColumns &&
            compactGroups == _usageGroupCompactLayout)
        {
            return;
        }

        ApplyMetricGridLayout(UsageMainMetricsGrid, mainColumns);
        ApplyMetricGridLayout(UsageSecondaryMetricsGrid, secondaryColumns);
        ApplyMetricGridLayout(SearchUsageMetricsGrid, mainColumns);
        var groupLayoutChanged = compactGroups != _usageGroupCompactLayout;
        _usageGroupCompactLayout = compactGroups;
        UsageGroupWideHeader.Visibility = compactGroups ? Visibility.Collapsed : Visibility.Visible;
        UsageGroupCompactHeader.Visibility = compactGroups ? Visibility.Visible : Visibility.Collapsed;
        _usageMainMetricColumns = mainColumns;
        _usageSecondaryMetricColumns = secondaryColumns;
        if (groupLayoutChanged)
        {
            RenderUsageGroups();
        }
    }

    private static void ApplyMetricGridLayout(Grid grid, int columns)
    {
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        var childCount = grid.Children.Count;
        var rows = (int)Math.Ceiling(childCount / (double)columns);
        for (var column = 0; column < columns; column++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        for (var row = 0; row < rows; row++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        for (var index = 0; index < childCount; index++)
        {
            var child = (FrameworkElement)grid.Children[index];
            Grid.SetColumn(child, index % columns);
            Grid.SetRow(child, index / columns);
        }
    }

    private static string ResolveUsageModelDisplayName(
        string providerModelId,
        IReadOnlyDictionary<string, StoredProviderModel> modelsById,
        IReadOnlyDictionary<string, string> providerNames)
    {
        if (!modelsById.TryGetValue(providerModelId, out var model))
        {
            return "已删除的模型";
        }

        var providerName = providerNames.GetValueOrDefault(model.ProviderId, "已删除的供应商");
        var modelName = string.IsNullOrWhiteSpace(model.DisplayName) ? "未命名模型" : model.DisplayName;
        return $"{providerName}/{modelName}";
    }

    private async Task LoadRaceStatsAsync(DateTimeOffset? from, DateTimeOffset until, int version, CancellationToken cancellationToken)
    {
        if (version != _usageLoadVersion)
        {
            return;
        }

        var loadVersion = ++_usageRaceLoadVersion;
        UsageRaceLoadingPanel.Visibility = Visibility.Visible;
        var catalog = _host!.GetDisplayCatalog();
        var racePoolIds = catalog.RacePoolPublicModelIds;
        if (racePoolIds.Count == 0)
        {
            RaceStats.Clear();
            _raceSortedRows = [];
            _racePageIndex = 0;
            UsageRaceLimitInfo.IsOpen = false;
            UsageRaceEmptyText.Text = "当前没有已配置的竞争池。";
            UsageRaceEmptyText.Visibility = Visibility.Visible;
            UsageRacePageText.Text = "0 项";
            UsageRacePreviousPageButton.IsEnabled = false;
            UsageRaceNextPageButton.IsEnabled = false;
            UsageRaceLoadingPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var modelNames = catalog.ModelNamesById;
        try
        {
            var result = await _usageQueryScheduler.RunLatestAsync(
                UsagePageQueryKind.Race,
                async token =>
                {
                    var recent = await _host!.GetRecentUsageAsync(10_001, from, until, token);
                    var reachedLimit = recent.Count > 10_000;
                    var attempts = recent
                        .Take(10_000)
                        .Where(record => racePoolIds.Contains(record.PublicModelId))
                        .Where(static record => record.Attempts.Any(static attempt => attempt.IsWinner))
                        .SelectMany(static record => record.Attempts);
                    var rows = attempts.GroupBy(static attempt => attempt.ProviderModelId)
                        .Select(group =>
                        {
                            var all = group.ToArray();
                            var wins = all.Count(static attempt => attempt.IsWinner);
                            var winnerTtft = all
                                .Where(static attempt => attempt.IsWinner && attempt.TimeToFirstMeaningfulOutputMilliseconds is not null)
                                .Select(static attempt => attempt.TimeToFirstMeaningfulOutputMilliseconds!.Value)
                                .ToArray();
                            return new RaceStatRow(
                                modelNames.GetValueOrDefault(group.Key, group.Key),
                                all.Length,
                                wins,
                                wins > 0 ? (double)wins / all.Length : 0,
                                winnerTtft.Length == 0 ? null : winnerTtft.Average(),
                                UsageCostConversion.SumToReportingCny(all));
                        })
                        .ToArray();
                    return (Rows: (IReadOnlyList<RaceStatRow>)rows, ReachedLimit: reachedLimit);
                },
                cancellationToken);

            if (!IsUsageLoadCurrent(version) || loadVersion != _usageRaceLoadVersion || CurrentUsageViewKey() != "race")
            {
                return;
            }

            _raceSortedRows = result.Rows;
            _racePageIndex = 0;
            UsageRaceLimitInfo.IsOpen = result.ReachedLimit;
            RenderRaceStatsPage();
            UsageRaceEmptyText.Text = "所选范围内没有竞争调用。";
            UsageRaceEmptyText.Visibility = result.Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"竞争统计加载失败: {exception.Message}");
            if (version == _usageLoadVersion && loadVersion == _usageRaceLoadVersion && CurrentUsageViewKey() == "race")
            {
                UsageErrorInfoBar.Message = "无法读取竞争统计，请重试刷新。";
                UsageErrorInfoBar.IsOpen = true;
            }
        }
        finally
        {
            if (version == _usageLoadVersion && loadVersion == _usageRaceLoadVersion && CurrentUsageViewKey() == "race")
            {
                UsageRaceLoadingPanel.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async Task LoadSearchUsageAsync(DateTimeOffset? from, DateTimeOffset until, int version, CancellationToken cancellationToken)
    {
        if (!IsUsageLoadCurrent(version) || CurrentUsageViewKey() != "search")
        {
            return;
        }

        var loadVersion = ++_usageSearchLoadVersion;
        SearchUsageLoadingPanel.Visibility = Visibility.Visible;
        try
        {
            var groupBy = SearchUsageGroupCombo.SelectedIndex == 1
                ? SearchRequestGroupBy.Provider
                : SearchRequestGroupBy.Day;
            SearchUsageErrorInfoBar.IsOpen = false;
            var (summary, sortedRows) = await _usageQueryScheduler.RunLatestAsync(
                UsagePageQueryKind.Search,
                async token =>
                {
                    var (querySummary, groups) = await _host!.GetSearchSnapshotAsync(
                        groupBy, from, until, TimeZoneInfo.Local, token);
                    IEnumerable<SearchRequestGroup> orderedGroups = groupBy == SearchRequestGroupBy.Day
                        ? groups.OrderByDescending(static group => group.Key, StringComparer.Ordinal)
                        : groups.OrderByDescending(static group => group.Summary.RequestCount)
                            .ThenBy(static group => group.Key, StringComparer.Ordinal);
                    return (querySummary, (IReadOnlyList<SearchRequestGroupRow>)orderedGroups
                        .Select(static group => new SearchRequestGroupRow(group))
                        .ToArray());
                },
                cancellationToken);
            if (!IsUsageLoadCurrent(version) || loadVersion != _usageSearchLoadVersion || CurrentUsageViewKey() != "search")
            {
                return;
            }

            SearchRequestCountText.Text = summary.RequestCount.ToString("N0");
            SearchSuccessRateText.Text = summary.RequestCount > 0 ? $"{summary.SuccessRate:P1}" : "未知";
            ToolTipService.SetToolTip(SearchSuccessRateText,
                $"可用 {summary.SucceededCount + summary.EmptyCount:N0} / 请求 {summary.RequestCount:N0}，空结果计为可用");
            SearchAverageDurationText.Text = DisplayFormatters.FormatDurationMilliseconds(summary.AverageElapsedMilliseconds, 1);
            SearchResultCountText.Text = summary.TotalResultCount.ToString("N0");

            _searchSortedGroups = sortedRows;
            _searchGroupPageIndex = 0;
            RenderSearchUsagePage();
            SearchUsageEmptyText.Visibility = summary.RequestCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"搜索使用统计加载失败: {exception.Message}");
            SearchUsageErrorInfoBar.Message = "无法读取搜索统计，请重试刷新。";
            if (IsUsageLoadCurrent(version) && loadVersion == _usageSearchLoadVersion && CurrentUsageViewKey() == "search")
            {
                SearchUsageErrorInfoBar.IsOpen = true;
            }
        }
        finally
        {
            if (IsUsageLoadCurrent(version) && loadVersion == _usageSearchLoadVersion && CurrentUsageViewKey() == "search")
            {
                SearchUsageLoadingPanel.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void RefreshUsageButton_Click(object sender, RoutedEventArgs e)
        => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await LoadUsageAsync(forceHeatmap: CurrentUsageViewKey() == "overview");
    }, nameof(RefreshUsageButton_Click), _ =>
    {
        UsageErrorInfoBar.Message = "无法刷新用量统计，请重试。";
        UsageErrorInfoBar.IsOpen = true;
    });

    private void UsageRangeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _usageRangeKey = UsageRangeCombo.SelectedIndex switch
        {
            1 => "yesterday",
            2 => "week",
            3 => "month30",
            4 => "month",
            5 => "all",
            _ => "today"
        };
        if (_pageInitialized)
        {
            _ = LoadUsageAsync();
        }
    }

    private void UsageGroupCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_pageInitialized)
        {
            return;
        }

        _usageGroupPageIndex = 0;
        _usageGroupSortKey = UsageGroupCombo.SelectedIndex == 0 ? "date" : "requests";
        _usageGroupSortDescending = true;
        UpdateUsageSortHeaders();
        _ = LoadSortedUsageGroupsAsync(_usageLoadVersion, CancellationToken.None);
    }

    private void SearchUsageGroupCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (!_pageInitialized || CurrentUsageViewKey() != "search" || _usageAnalyticsSnapshot is null)
        {
            return;
        }

        await LoadSearchUsageAsync(_usageWindowFrom, _usageWindowUntil, _usageLoadVersion, CancellationToken.None);
    }, nameof(SearchUsageGroupCombo_SelectionChanged), _ =>
    {
        SearchUsageErrorInfoBar.Message = "无法更新搜索统计，请重试刷新。";
        SearchUsageErrorInfoBar.IsOpen = true;
    });

    private void UsageTrendMetricCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_pageInitialized)
        {
            RenderUsageTrend();
        }
    }

private static string FormatTokens(long? input, long? output, int decimals = 3)
        => $"{DisplayFormatters.FormatTokens(input, decimals, unit: "")} / {DisplayFormatters.FormatTokens(output, decimals, unit: "")}";
}

public enum UsageTrendMetric
{
    Requests,
    Cost,
    Tokens,
    SuccessRate
}

public sealed class UsageTrendRow
{
    public UsageTrendRow(string label, string key, UsageSummary summary, UsageTrendMetric metric, double? value, double maximum)
    {
        Label = label;
        BarVisibility = value is null ? Visibility.Collapsed : Visibility.Visible;
        BarHeight = value is null ? 0 : value <= 0 ? 2 : Math.Clamp(value.Value / Math.Max(maximum, 1e-12) * 112, 2, 112);
        var valueText = value is null ? "未知" : metric switch
        {
            UsageTrendMetric.Cost => DisplayFormatters.FormatCost(summary.EstimatedCost, 2),
            UsageTrendMetric.Tokens => DisplayFormatters.FormatTokens(
                summary.InputTokens is null && summary.OutputTokens is null
                    ? null
                    : (summary.InputTokens ?? 0) + (summary.OutputTokens ?? 0), 2),
            UsageTrendMetric.SuccessRate => summary.RequestCount == 0
                ? "未知"
                : $"{(double)summary.SuccessfulRequestCount / summary.RequestCount:P1}",
            _ => summary.RequestCount.ToString("N0")
        };
        var partial = metric == UsageTrendMetric.Tokens && summary.RequestCount > 0 &&
            (summary.InputTokens is null || summary.OutputTokens is null)
            ? " · 部分计量"
            : string.Empty;
        ToolTip = $"{key} · {valueText}{partial} · 请求 {summary.RequestCount:N0}";
    }

    public string Label { get; }
    public double BarHeight { get; }
    public Visibility BarVisibility { get; }
    public string ToolTip { get; }
}

public sealed class UsageGroupRow
{
    private readonly UsageGroup _group;

    public UsageGroupRow(UsageGroup group, string displayName, bool compact)
    {
        _group = group;
        Key = displayName;
        WideVisibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CompactVisibility = compact ? Visibility.Visible : Visibility.Collapsed;
    }

    public string Key { get; }
    public long RequestCount => _group.Summary.RequestCount;
    public decimal? CostValue => _group.Summary.EstimatedCost;
    public double? SuccessRateValue => RequestCount == 0 ? null : (double)_group.Summary.SuccessfulRequestCount / RequestCount;
    public long? InputTokenValue => _group.Summary.InputTokens;
    public long? OutputTokenValue => _group.Summary.OutputTokens;
    public string RequestText => RequestCount.ToString("N0");
    public string SuccessRateText => RequestCount == 0
        ? "未知"
        : $"{(double)_group.Summary.SuccessfulRequestCount / RequestCount:P1}";
    public string InputTokenText => DisplayFormatters.FormatTokens(_group.Summary.InputTokens, 1);
    public string OutputTokenText => DisplayFormatters.FormatTokens(_group.Summary.OutputTokens, 1);
    public string CostText => DisplayFormatters.FormatCost(_group.Summary.EstimatedCost, 1);
    public string CompactMetricsText => $"请求 {RequestText} · 成功率 {SuccessRateText} · 输入 {InputTokenText} · 输出 {OutputTokenText} · 成本 {CostText}";
    public Visibility WideVisibility { get; }
    public Visibility CompactVisibility { get; }
}

public sealed class SearchRequestGroupRow(SearchRequestGroup group)
{
    public string Key { get; } = string.IsNullOrWhiteSpace(group.ProviderName) ? group.Key : group.ProviderName;
    public string RequestText => $"{group.Summary.RequestCount} 请求";
    public string SuccessText => $"成功 {group.Summary.SucceededCount + group.Summary.EmptyCount} · 失败 {group.Summary.FailedCount} · 成功率 {group.Summary.SuccessRate:P1}";
    public string DurationText => $"平均 {DisplayFormatters.FormatDurationMilliseconds(group.Summary.AverageElapsedMilliseconds, 1)}";
    public string ResultText => $"结果 {group.Summary.TotalResultCount:N0}";
}

public sealed class RaceStatRow(string modelText, int participation, int wins, double winRate, double? averageWinnerTtft, decimal? totalCost)
{
    public string ModelText { get; } = modelText;
    public string ParticipationText => $"参与 {participation} · 获胜 {wins}";
    public string WinRateText => $"胜率 {winRate:P1}" + (averageWinnerTtft is { } ttft ? $" · 平均首字延迟 {DisplayFormatters.FormatDurationMilliseconds(ttft, 1)}" : "");
    public string CostText => totalCost is { } cost ? $"成本 {DisplayFormatters.FormatCost(cost, 1)}" : "成本未知";
}
