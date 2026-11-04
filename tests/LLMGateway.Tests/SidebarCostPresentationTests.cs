using System.Text;
using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Core.Antigravity;
using LLMGateway.Core.Quota;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;

namespace LLMGateway.Tests;

public sealed class SidebarCostPresentationTests
{
    [Fact]
    public void Cache_rate_reports_paired_samples_and_their_input_coverage()
    {
        var now = DateTimeOffset.UtcNow;
        var record = new UsageRecord("r", now.AddMinutes(-1), "m", true, 200, 1000,
            [new("p", "m", "u", 200, true, false, new(1000, 900, null, 10, null, 1010), null, 1),
             new("p", "m", "u", 200, true, false, new(1000, null, null, 10, null, 1010), null, 1)]);
        var metric = SidebarCostPresentation.Format(SidebarCostAggregator.Aggregate([record], now)).Single(m => m.Label == "命中率");
        Assert.Contains("90", metric.Value);
        Assert.Contains("50", metric.Tooltip);
        Assert.Contains("均已知", metric.Tooltip);
    }

    [Fact]
    public void Empty_window_uses_requested_card_order_and_does_not_invent_rates()
    {
        var metrics = SidebarCostPresentation.Format(SidebarCostAggregator.Aggregate([], DateTimeOffset.UtcNow));
        Assert.Equal(["总量", "成本", "缓存", "命中率", "输入", "输出", "速度", "成功率"], metrics.Select(m => m.Label));
        Assert.Equal("¥0.00", metrics[1].Value);
        foreach (var index in new[] { 0, 2, 4, 5 }) Assert.Equal("0", metrics[index].Value);
        foreach (var index in new[] { 3, 6, 7 }) Assert.Equal("—", metrics[index].Value);
    }

    [Theory]
    [InlineData(10, "刚刚")]
    [InlineData(29, "刚刚")]
    [InlineData(30, "30秒前")]
    [InlineData(59, "59秒前")]
    [InlineData(60, "1分钟前")]
    [InlineData(3599, "59分钟前")]
    [InlineData(3600, "1小时前")]
    [InlineData(86399, "23小时前")]
    [InlineData(86400, "1天前")]
    [InlineData(2591999, "29天前")]
    public void Relative_time_formats_various_ranges_accurately(int elapsedSeconds, string expected)
    {
        var now = new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
        var timestamp = now.AddSeconds(-elapsedSeconds);
        Assert.Equal(expected, ProviderQuotaText.RelativeTime(timestamp, now));
        Assert.Equal("（更新于 " + expected + "）", ProviderQuotaText.UpdatedAtRelative(timestamp, now));
    }

    [Fact]
    public void Relative_time_falls_back_to_date_when_older_than_30_days()
    {
        var now = new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
        var timestamp = now.AddDays(-31);
        Assert.Equal(timestamp.ToLocalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.CurrentCulture), ProviderQuotaText.RelativeTime(timestamp, now));
    }

    [Fact]
    public void Provider_quota_percent_always_uses_one_decimal_place()
    {
        Assert.Equal("42.0%", ProviderQuotaText.Percent(42m));
        Assert.Equal("91.0%", ProviderQuotaText.Percent(91m));
        Assert.Equal("42.4%", ProviderQuotaText.Percent(42.36m));
    }

    [Fact]
    public void Sidebar_account_info_reuses_provider_credit_formatting()
    {
        var credits = ProviderQuotaText.Credits(unlimited: false, hasCredits: true, balance: "0");

        Assert.Equal("Credits 余额 0", credits);
        Assert.Equal("账号信息：方案 plus · Credits 余额 0",
            ProviderQuotaText.AccountInfo("plus", limitId: null, credits));
        Assert.Equal("账号信息：方案 plus · 额度桶 codex · Credits 余额 0",
            ProviderQuotaText.AccountInfo("plus", "codex", credits, "账号实时额度已获取"));
    }

    [Theory]
    [InlineData(-1, "即将重置")]
    [InlineData(0, "即将重置")]
    [InlineData(1, "1分")]
    [InlineData(60, "1分")]
    [InlineData(3600, "1小时0分")]
    [InlineData(4500, "1小时15分")]
    [InlineData(90000, "1天1小时0分")]
    [InlineData(643440, "7天10小时44分")]
    public void Reset_countdown_preserves_provider_detail_boundaries_and_timestamp(int remainingSeconds, string expectedCountdown)
    {
        var resetAt = new DateTimeOffset(2026, 10, 3, 16, 34, 3, TimeSpan.FromHours(8));
        var now = resetAt.AddSeconds(-remainingSeconds);

        var formatted = ProviderQuotaText.ResetCountdown(resetAt, now);

        Assert.StartsWith($"下次重置:{expectedCountdown}", formatted);
        Assert.Matches(@"^下次重置:[^（]+（\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}）$", formatted);
    }

    [Fact]
    public void Total_includes_input_and_output_but_does_not_double_count_cached_input()
    {
        var now = DateTimeOffset.UtcNow;
        var record = new UsageRecord("r", now.AddMinutes(-1), "m", true, 200, 1000,
            [new UsageAttempt("p", "m", "u", 200, true, false,
                new UsageTokens(100, 80, null, 20, null, 120), 100, 1000)]);
        var metrics = SidebarCostPresentation.Format(SidebarCostAggregator.Aggregate([record], now));
        Assert.Equal("120", metrics[0].Value);
        Assert.Equal("80", metrics[2].Value);
        Assert.Equal("100", metrics[4].Value);
        Assert.Equal("20", metrics[5].Value);
    }

    [Fact]
    public void Real_unknown_usage_is_not_presented_as_free_or_zero_tokens()
    {
        var now = DateTimeOffset.UtcNow;
        var record = new UsageRecord("r", now.AddMinutes(-1), "m", true, 500, 1000,
            [new UsageAttempt("p", "m", "u", 500, false, false, UsageTokens.Unknown, null, 1000)], LogicalRequestStatus.Failed);
        var metrics = SidebarCostPresentation.Format(SidebarCostAggregator.Aggregate([record], now));
        foreach (var index in new[] { 0, 1, 2, 3, 4, 5, 6 }) Assert.Equal("—", metrics[index].Value);
        Assert.DoesNotContain("—", metrics[7].Value);
    }

    [Fact]
    public void Quota_payload_preserves_real_timestamp_and_partial_window_information()
    {
        var snapshot = SidebarCostDataSource.ParseQuota(Encoding.UTF8.GetBytes(
            "{\"fetchedAtUtc\":\"2026-10-01T03:00:00Z\",\"planType\":\"plus\",\"primary\":{\"remainingPercent\":77,\"windowMinutes\":300,\"resetsAtUtc\":\"2026-10-01T06:00:00Z\"}}"));
        Assert.Equal(23m, snapshot.Primary!.UsedPercent);
        Assert.Equal(77m, snapshot.Primary.RemainingPercent);
        Assert.Equal(300, snapshot.Primary.WindowMinutes);
        Assert.Null(snapshot.Secondary);
        Assert.Equal(new DateTimeOffset(2026, 10, 1, 3, 0, 0, TimeSpan.Zero), snapshot.FetchedAtUtc);
    }

    [Theory]
    [InlineData(10, "当前梁文峰时段", "还可以休息")]
    [InlineData(13, "当前梁文谷时段", "还可以蹬")]
    public void Pricing_uses_requested_state_and_action_with_a_real_countdown(int hour, string state, string countdownPrefix)
    {
        var now = new DateTimeOffset(2026, 9, 30, hour, 0, 0, TimeSpan.FromHours(8));
        var value = SidebarCostPresentation.FormatPricing(DeepSeekPricingClock.GetStatus(now.ToUniversalTime()), now);
        Assert.Equal(state, value.State);
        Assert.StartsWith(countdownPrefix, value.Countdown);
        Assert.DoesNotContain("未知", value.Countdown);
    }

    [Fact]
    public void Unknown_calendar_never_invents_pricing_state_or_countdown()
    {
        var now = new DateTimeOffset(2027, 1, 4, 10, 0, 0, TimeSpan.Zero);
        var value = SidebarCostPresentation.FormatPricing(DeepSeekPricingClock.GetStatus(now), now);
        Assert.Null(value.IsPeak);
        Assert.Equal("时段未知", value.State);
        Assert.Equal("切换时间未知", value.Countdown);
    }

    [Theory]
    [InlineData(-1, "即将切换")]
    [InlineData(0, "即将切换")]
    [InlineData(1, "1秒")]
    [InlineData(59, "59秒")]
    [InlineData(60, "1分")]
    [InlineData(3599, "59分")]
    [InlineData(3600, "1时")]
    [InlineData(3660, "1时1分")]
    [InlineData(86399, "23时59分")]
    [InlineData(86400, "1天")]
    [InlineData(86460, "1天1分")]
    [InlineData(90000, "1天1时")]
    [InlineData(93780, "1天2时3分")]
    public void Countdown_omits_zero_units_and_formats_exact_boundaries(long seconds, string expected)
    {
        var formatted = SidebarCostPresentation.FormatCountdown(TimeSpan.FromSeconds(seconds));

        Assert.Equal(expected, formatted);
        Assert.DoesNotContain("0天", formatted);
        Assert.DoesNotContain("0时", formatted);
        Assert.DoesNotContain("0分", formatted);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"fetchedAtUtc\":\"not-a-date\"}")]
    [InlineData("{\"fetchedAtUtc\":\"2026-10-01T03:00:00Z\"}")]
    public void Empty_or_invalid_quota_is_rejected_instead_of_inventing_zero_percent(string json)
        => Assert.Throws<System.Text.Json.JsonException>(() => SidebarCostDataSource.ParseQuota(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void Antigravity_quota_payload_preserves_dynamic_groups_and_unknown_values()
    {
        var snapshot = SidebarCostDataSource.ParseAntigravityQuota(Encoding.UTF8.GetBytes(
            "{\"fetchedAtUtc\":\"2026-10-04T03:00:00Z\",\"source\":\"OAuth\",\"identityStatus\":\"Verified\",\"accountDisplayName\":\"user@example.test\",\"planType\":\"pro\",\"description\":\"usage\",\"groups\":[{\"id\":\"gemini\",\"displayName\":\"Gemini\",\"description\":null,\"modelFamily\":\"gemini\",\"buckets\":[{\"bucketId\":\"5h\",\"displayName\":\"5 小时\",\"remainingFraction\":0.375,\"resetsAtUtc\":\"2026-10-04T08:00:00Z\",\"resetDescription\":null,\"disabled\":false,\"window\":\"5h\",\"estimatedAmountCny\":126.5,\"estimateStatus\":\"available\",\"estimateReference\":null},{\"bucketId\":\"weekly\",\"displayName\":\"周\",\"remainingFraction\":null,\"resetsAtUtc\":null,\"resetDescription\":null,\"disabled\":false,\"window\":\"weekly\"}]}]}"));

        Assert.Equal(AntigravityQuotaSource.OAuth, snapshot.Source);
        Assert.Equal(AntigravityQuotaIdentityStatus.Verified, snapshot.IdentityStatus);
        Assert.Equal("pro", snapshot.PlanType);
        var group = Assert.Single(snapshot.Groups);
        Assert.Equal("Gemini", group.DisplayName);
        Assert.Equal(AntigravityModelFamily.Gemini, group.ModelFamily);
        Assert.Equal(37.5m, group.Buckets[0].GetRemainingPercent());
        Assert.Equal(126.5m, group.Buckets[0].EstimatedAmountCny);
        Assert.Equal(300, group.Buckets[0].GetWindowMinutes());
        Assert.Null(group.Buckets[1].GetRemainingPercent());
        Assert.Null(group.Buckets[1].GetUsedPercent());
        Assert.Equal(QuotaRingState.Unknown, group.Buckets[1].GetRemainingRingState());
        var presentation = OAuthQuotaReferencePresentation.FromAntigravity("Antigravity", snapshot);
        Assert.Equal(126.5m, Assert.Single(presentation.Groups).Windows[0].EstimateValue);
        Assert.Contains("user@example.test", presentation.AccountInfo);
    }

    [Fact]
    public void Antigravity_quota_localizes_known_names_and_sorts_windows_without_mutating_snapshot()
    {
        var weekly = new AntigravityQuotaBucket(
            "weekly", "Weekly Limit Remaining", 0.48m, null, null, false, "weekly");
        var fiveHours = new AntigravityQuotaBucket(
            "5h", "Five Hour Limit Remaining", 1m, null, null, false, "5h");
        var unknown = new AntigravityQuotaBucket(
            "daily", "Daily Limit Remaining", 0.75m, null, null, false, "day");
        var buckets = new[] { weekly, fiveHours, unknown };
        var snapshot = new AntigravityQuotaSnapshot(
            new DateTimeOffset(2026, 10, 4, 3, 0, 0, TimeSpan.Zero),
            AntigravityQuotaSource.OAuth,
            AntigravityQuotaIdentityStatus.Verified,
            null,
            null,
            null,
            [new AntigravityQuotaGroup(
                "gemini",
                "Gemini Models",
                "Models within this group: Gemini Flash, Gemini Pro",
                buckets,
                AntigravityModelFamily.Gemini)]);

        var group = Assert.Single(OAuthQuotaReferencePresentation.FromAntigravity("Antigravity", snapshot).Groups);

        Assert.Equal("Gemini 模型", group.DisplayName);
        Assert.Equal("组内模型：Gemini Flash, Gemini Pro", group.Description);
        Assert.Equal(
            ["5 小时限额", "周限额", "Daily Limit Remaining"],
            group.Windows.Select(window => window.DisplayName));
        Assert.Equal(0m, group.Windows[0].UsedPercent);
        Assert.Equal(48m, group.Windows[1].RemainingPercent);
        Assert.Equal(buckets, snapshot.Groups[0].Buckets);

        var claudeSnapshot = snapshot with
        {
            Groups =
            [
                new AntigravityQuotaGroup(
                    "claude-gpt",
                    "Claude and GPT models",
                    "Models within this group: Claude Opus, GPT-OSS",
                    [new AntigravityQuotaBucket("weekly", "weekly", 0.5m, null, null, false, "weekly")],
                    AntigravityModelFamily.ClaudeGpt)
            ]
        };
        var claudeGroup = Assert.Single(OAuthQuotaReferencePresentation.FromAntigravity("Antigravity", claudeSnapshot).Groups);
        Assert.Equal("Claude 与 GPT 模型", claudeGroup.DisplayName);
        Assert.Equal("组内模型：Claude Opus, GPT-OSS", claudeGroup.Description);
    }

    [Fact]
    public void Antigravity_quota_sorts_disabled_five_hour_window_and_keeps_unknown_names()
    {
        var snapshot = new AntigravityQuotaSnapshot(
            new DateTimeOffset(2026, 10, 4, 3, 0, 0, TimeSpan.Zero),
            AntigravityQuotaSource.OAuth,
            AntigravityQuotaIdentityStatus.Verified,
            null,
            null,
            null,
            [new AntigravityQuotaGroup(
                "future-group",
                "Experimental Models",
                "Provider supplied details",
                [
                    new AntigravityQuotaBucket("weekly", "Weekly Limit Remaining", 0.5m, null, null, false, "weekly"),
                    new AntigravityQuotaBucket("5h", "Five Hour Limit Remaining", 0m, null, null, true, "5h")
                ])]);

        var group = Assert.Single(OAuthQuotaReferencePresentation.FromAntigravity("Antigravity", snapshot).Groups);

        Assert.Equal("Experimental Models", group.DisplayName);
        Assert.Equal("Provider supplied details", group.Description);
        Assert.Equal(["5 小时限额", "周限额"], group.Windows.Select(window => window.DisplayName));
        Assert.Null(group.Windows[0].RemainingPercent);
        Assert.Equal(QuotaRingState.Unknown, group.Windows[0].RingState);
    }

    [Fact]
    public void Antigravity_quota_does_not_add_a_missing_window_or_reorder_groups()
    {
        var firstGroup = new AntigravityQuotaGroup(
            "custom-a", "Custom A", null,
            [new AntigravityQuotaBucket("weekly", "weekly", 0.8m, null, null, false, "weekly")]);
        var secondGroup = new AntigravityQuotaGroup(
            "custom-b", "Custom B", null,
            [new AntigravityQuotaBucket("monthly", "Monthly Limit", 0.6m, null, null, false, "month")]);
        var snapshot = new AntigravityQuotaSnapshot(
            new DateTimeOffset(2026, 10, 4, 3, 0, 0, TimeSpan.Zero),
            AntigravityQuotaSource.OAuth,
            AntigravityQuotaIdentityStatus.Verified,
            null,
            null,
            null,
            [firstGroup, secondGroup]);

        var groups = OAuthQuotaReferencePresentation.FromAntigravity("Antigravity", snapshot).Groups;

        Assert.Equal(["Custom A", "Custom B"], groups.Select(group => group.DisplayName));
        Assert.Equal("周限额", Assert.Single(groups[0].Windows).DisplayName);
        Assert.Equal("Monthly Limit", Assert.Single(groups[1].Windows).DisplayName);
    }

    [Fact]
    public void Codex_quota_reference_keeps_five_hour_then_weekly_display()
    {
        var snapshot = new CodexOAuthUsageSnapshot(
            new DateTimeOffset(2026, 10, 4, 3, 0, 0, TimeSpan.Zero),
            "codex",
            "plus",
            new CodexOAuthUsageWindow(20m, 300, null),
            new CodexOAuthUsageWindow(35m, 10_080, null),
            null);

        var group = Assert.Single(OAuthQuotaReferencePresentation.FromCodex("OpenAI", snapshot).Groups);

        Assert.Equal(["5 小时限额", "周限额"], group.Windows.Select(window => window.DisplayName));
    }

    [Fact]
    public async Task Antigravity_provider_is_not_routed_through_the_codex_quota_endpoint()
    {
        // This nonexistent directory must not be touched by either unsupported operation.
        using var source = new SidebarCostDataSource(new MissingDirectories(), () => throw new InvalidOperationException("Gateway state must not be queried."));
        var provider = new SidebarQuotaProvider("agy", null, "Antigravity", SidebarQuotaProviderKind.Antigravity);
        Assert.Null(await source.ReadSavedQuotaAsync(provider, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.RefreshQuotaAsync(provider, CancellationToken.None));
    }

    [Fact]
    public void Sidebar_cost_page_xaml_places_metric_labels_above_values()
    {
        var repoRoot = FindRepositoryRoot();
        var xamlPath = Path.Combine(repoRoot, "src", "LLMGateway.App", "SidebarCostPage.xaml");
        Assert.True(File.Exists(xamlPath), $"File not found: {xamlPath}");

        var doc = System.Xml.Linq.XDocument.Load(xamlPath);
        var ns = doc.Root!.Name.Namespace;
        var metricsGrid = doc.Descendants(ns + "Grid")
            .FirstOrDefault(g => (string?)g.Attribute(System.Xml.Linq.XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml")) == "MetricsGrid");
        Assert.NotNull(metricsGrid);

        var borders = metricsGrid.Elements(ns + "Border").ToList();
        Assert.Equal(8, borders.Count);

        var expectedLabels = new[] { "总量", "成本", "缓存", "命中率", "输入", "输出", "速度", "成功率" };
        var expectedValueNames = new[] { "TotalValue", "CostValue", "CacheValue", "HitValue", "InputValue", "OutputValue", "SpeedValue", "SuccessValue" };

        for (var i = 0; i < borders.Count; i++)
        {
            var stackPanel = borders[i].Element(ns + "StackPanel");
            Assert.NotNull(stackPanel);
            var children = stackPanel.Elements(ns + "TextBlock").ToList();
            Assert.Equal(2, children.Count);

            // First child must be the label (title)
            Assert.Equal(expectedLabels[i], (string?)children[0].Attribute("Text"));
            Assert.Equal("{StaticResource CostLabelStyle}", (string?)children[0].Attribute("Style"));

            // Second child must be the value
            Assert.Equal(expectedValueNames[i], (string?)children[1].Attribute(System.Xml.Linq.XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml")));
            Assert.Equal("{StaticResource CostValueStyle}", (string?)children[1].Attribute("Style"));
        }
    }

    private static string FindRepositoryRoot()
    {
        var current = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "LLMGateway.slnx")) || Directory.Exists(Path.Combine(current, ".git")))
            {
                return current;
            }
            var parent = Directory.GetParent(current);
            if (parent is null) break;
            current = parent.FullName;
        }
        throw new InvalidOperationException("Repository root not found from " + AppContext.BaseDirectory);
    }

    private sealed class MissingDirectories : IDataDirectoryProvider
    {
        public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "LLMGateway.NoAccess", Guid.NewGuid().ToString("N"));
        public string GetFilePath(string relativePath) => Path.Combine(DirectoryPath, relativePath);
    }
}
