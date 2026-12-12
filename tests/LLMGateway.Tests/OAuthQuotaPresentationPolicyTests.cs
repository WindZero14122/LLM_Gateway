using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Core.Antigravity;

namespace LLMGateway.Tests;

public sealed class OAuthQuotaPresentationPolicyTests
{
    [Fact]
    public void Continuous_color_scale_has_smooth_transitions_and_accessible_contrast_across_all_percentages()
    {
        var lightSurface = new QuotaRgbColor(0xF6, 0xF6, 0xF6);
        var darkSurface = new QuotaRgbColor(0x2B, 0x2B, 0x2B);

        QuotaRgbColor? prevLight = null;
        QuotaRgbColor? prevDark = null;

        for (var i = 0; i <= 100; i++)
        {
            var fraction = i / 100d;
            var light = QuotaRingColorScale.SampleRemainingColor(fraction, isDarkTheme: false);
            var dark = QuotaRingColorScale.SampleRemainingColor(fraction, isDarkTheme: true);

            Assert.True(
                QuotaRingColorScale.ContrastRatio(light, lightSurface) >= 4.0d,
                $"Light contrast too low at {i}%: {QuotaRingColorScale.ContrastRatio(light, lightSurface):F2}");
            Assert.True(
                QuotaRingColorScale.ContrastRatio(dark, darkSurface) >= 4.5d,
                $"Dark contrast too low at {i}%: {QuotaRingColorScale.ContrastRatio(dark, darkSurface):F2}");

            if (prevLight is { } pl)
            {
                var maxDelta = Math.Max(Math.Abs(light.R - pl.R), Math.Max(Math.Abs(light.G - pl.G), Math.Abs(light.B - pl.B)));
                Assert.True(maxDelta <= 6, $"Light color jump too abrupt at {i}%: delta={maxDelta}");
            }

            if (prevDark is { } pd)
            {
                var maxDelta = Math.Max(Math.Abs(dark.R - pd.R), Math.Max(Math.Abs(dark.G - pd.G), Math.Abs(dark.B - pd.B)));
                Assert.True(maxDelta <= 6, $"Dark color jump too abrupt at {i}%: delta={maxDelta}");
            }

            prevLight = light;
            prevDark = dark;
        }

        var full = QuotaRingColorScale.SampleRemainingColor(1.0d, isDarkTheme: false);
        var mid = QuotaRingColorScale.SampleRemainingColor(0.5d, isDarkTheme: false);
        var empty = QuotaRingColorScale.SampleRemainingColor(0.0d, isDarkTheme: false);
        Assert.True(full.G > full.R && full.G > full.B);
        Assert.True(mid.R > mid.B && mid.G > mid.B);
        Assert.True(empty.R > empty.G && empty.R > empty.B);
    }

    [Fact]
    public void Rollover_tracker_animates_once_only_on_confirmed_period_rollover()
    {
        var tracker = new OAuthQuotaRolloverTracker();
        var t0 = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
        var reset1 = t0.AddHours(2);
        var reset2 = reset1.AddHours(5);
        var reset3 = reset2.AddHours(5);

        // Initial cached render: baseline only, no animation
        Assert.False(tracker.TryConsumeConfirmedRollover("primary", 0.30d, reset1, t0, isCached: true, out _));

        // Identical live snapshot or older timestamp: no animation
        Assert.False(tracker.TryConsumeConfirmedRollover("primary", 0.30d, reset1, t0, isCached: false, out _));
        Assert.False(tracker.TryConsumeConfirmedRollover("primary", 0.32d, reset1, t0.AddMinutes(1), isCached: false, out _));

        // Normal decrease within same period: no animation
        Assert.False(tracker.TryConsumeConfirmedRollover("primary", 0.25d, reset1, t0.AddMinutes(2), isCached: false, out _));

        // Upward fluctuation within reset drift tolerance (<= 30s): no animation
        Assert.False(tracker.TryConsumeConfirmedRollover("primary", 0.40d, reset1.AddSeconds(20), t0.AddMinutes(3), isCached: false, out _));

        // Confirmed period rollover (+5h and increase): animates once from previous fraction
        Assert.True(tracker.TryConsumeConfirmedRollover("primary", 1.00d, reset2, t0.AddHours(2).AddMinutes(1), isCached: false, out var from));
        Assert.Equal(0.40d, from, 3);

        // Duplicate / second poll in same new period (even with reset drift): no second animation
        Assert.False(tracker.TryConsumeConfirmedRollover("primary", 1.00d, reset2.AddSeconds(10), t0.AddHours(2).AddMinutes(2), isCached: false, out _));
        Assert.False(tracker.TryConsumeConfirmedRollover("primary", 0.90d, reset2, t0.AddHours(2).AddMinutes(3), isCached: false, out _));

        // Subsequent rollover in next period: animates once again
        Assert.True(tracker.TryConsumeConfirmedRollover("primary", 1.00d, reset3, t0.AddHours(7).AddMinutes(1), isCached: false, out var from2));
        Assert.Equal(0.90d, from2, 3);
    }

    [Fact]
    public void Rollover_tracker_handles_initial_live_nulls_no_increase_and_reset()
    {
        var tracker = new OAuthQuotaRolloverTracker();
        var t0 = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
        var reset1 = t0.AddHours(2);
        var reset2 = reset1.AddHours(5);

        // Initial live render: no animation
        Assert.False(tracker.TryConsumeConfirmedRollover("w1", 1.00d, reset1, t0, isCached: false, out _));

        // Transient null preserves prior history and does not animate
        Assert.False(tracker.TryConsumeConfirmedRollover("w1", null, null, t0.AddMinutes(1), isCached: false, out _));

        // Rollover when already at 100% -> 100% (no increase): no animation
        Assert.False(tracker.TryConsumeConfirmedRollover("w1", 1.00d, reset2, t0.AddHours(2).AddMinutes(1), isCached: false, out _));

        // Reset clears history so next live render acts as initial baseline
        tracker.Reset();
        Assert.False(tracker.TryConsumeConfirmedRollover("w1", 0.50d, reset2, t0.AddHours(3), isCached: false, out _));
        Assert.True(tracker.TryConsumeConfirmedRollover("w1", 1.00d, reset2.AddHours(5), t0.AddHours(7).AddMinutes(1), isCached: false, out var from));
        Assert.Equal(0.50d, from, 3);
    }

    [Fact]
    public void Freshness_state_shows_old_cached_timestamp_only_on_entry_after_absence_until_first_refresh()
    {
        var freshness = new OAuthQuotaFreshnessState();
        var t0 = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
        var oldCached = t0.AddMinutes(-10);

        freshness.OnEntered(t0);
        freshness.RecordCachedSnapshot(oldCached);
        Assert.True(freshness.ShouldShowOldCachedTimestamp(t0, out var shown));
        Assert.Equal(oldCached, shown);
        Assert.False(string.IsNullOrEmpty(freshness.FormatHeaderSuffix(t0)));

        // Recent cached snapshot (< 2 min) is hidden
        freshness.RecordCachedSnapshot(t0.AddSeconds(-45));
        Assert.False(freshness.ShouldShowOldCachedTimestamp(t0, out _));
        Assert.Equal(string.Empty, freshness.FormatHeaderSuffix(t0));

        // Old cached restored, then failed refresh stays cached -> still shown
        freshness.RecordCachedSnapshot(oldCached);
        Assert.True(freshness.ShouldShowOldCachedTimestamp(t0, out _));

        // First current refresh hides timestamp and keeps it hidden while page remains open
        freshness.RecordLiveSnapshot(t0.AddSeconds(1));
        Assert.False(freshness.ShouldShowOldCachedTimestamp(t0.AddHours(1), out _));
        Assert.Equal(string.Empty, freshness.FormatHeaderSuffix(t0.AddHours(1)));

        // Brief leave/re-entry (< 2 min) keeps timestamp hidden
        freshness.OnLeft(t0.AddMinutes(5));
        freshness.OnEntered(t0.AddMinutes(6));
        Assert.False(freshness.ShouldShowOldCachedTimestamp(t0.AddMinutes(6), out _));

        // Long absence (>= 2 min) re-shows old cached timestamp until next live refresh
        freshness.OnLeft(t0.AddMinutes(6));
        var reentered = t0.AddMinutes(10);
        freshness.OnEntered(reentered);
        Assert.True(freshness.ShouldShowOldCachedTimestamp(reentered, out var cachedAfterAbsence));
        Assert.Equal(t0.AddSeconds(1), cachedAfterAbsence);

        freshness.RecordLiveSnapshot(reentered.AddSeconds(2));
        Assert.False(freshness.ShouldShowOldCachedTimestamp(reentered.AddSeconds(2), out _));
    }

    [Fact]
    public void Cached_timestamp_formats_compactly_by_local_calendar_distance()
    {
        var nowLocal = new DateTimeOffset(2026, 12, 12, 18, 30, 0, TimeSpan.FromHours(8));
        var sameDay = new DateTimeOffset(2026, 12, 12, 9, 15, 0, TimeSpan.FromHours(8));
        var sameYearOtherDay = new DateTimeOffset(2026, 12, 10, 21, 5, 0, TimeSpan.FromHours(8));
        var previousYear = new DateTimeOffset(2025, 11, 1, 8, 0, 0, TimeSpan.FromHours(8));

        Assert.Equal("（缓存于 " + sameDay.ToLocalTime().ToString("HH:mm") + "）",
            ProviderQuotaText.CachedTimestamp(sameDay, nowLocal));
        Assert.Equal("（缓存于 " + sameYearOtherDay.ToLocalTime().ToString("MM-dd HH:mm") + "）",
            ProviderQuotaText.CachedTimestamp(sameYearOtherDay, nowLocal));
        Assert.Equal("（缓存于 " + previousYear.ToLocalTime().ToString("yyyy-MM-dd HH:mm") + "）",
            ProviderQuotaText.CachedTimestamp(previousYear, nowLocal));
    }

    [Fact]
    public void Presentation_populates_stable_keys_for_codex_and_antigravity()
    {
        var now = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
        var codex = OAuthQuotaReferencePresentation.FromCodex(
            "OpenAI",
            new CodexOAuthUsageSnapshot(
                now,
                "codex",
                "plus",
                new CodexOAuthUsageWindow(25m, 300, now.AddHours(3)),
                new CodexOAuthUsageWindow(40m, 10_080, now.AddDays(4)),
                null));

        var codexGroup = Assert.Single(codex.Groups);
        Assert.Equal("codex", codexGroup.Key);
        Assert.Equal(["primary", "secondary"], codexGroup.Windows.Select(w => w.Key));

        var ag = OAuthQuotaReferencePresentation.FromAntigravity(
            "Antigravity",
            new AntigravityQuotaSnapshot(
                now,
                AntigravityQuotaSource.OAuth,
                AntigravityQuotaIdentityStatus.Verified,
                null,
                "pro",
                null,
                [
                    new AntigravityQuotaGroup(
                        "gemini-group",
                        "Gemini",
                        null,
                        [
                            new AntigravityQuotaBucket("b-5h", "5h", 0.625m, now.AddHours(2), null, false, "5h")
                        ])
                ]));

        var agGroup = Assert.Single(ag.Groups);
        Assert.Equal("gemini-group", agGroup.Key);
        var agWindow = Assert.Single(agGroup.Windows);
        Assert.Equal("b-5h", agWindow.Key);
        Assert.Equal(0.625d, agWindow.RemainingSweepFraction);
    }
}
