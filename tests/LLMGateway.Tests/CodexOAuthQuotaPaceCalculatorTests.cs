using LLMGateway.Core;
using LLMGateway.Core.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexOAuthQuotaPaceCalculatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 1, 15, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(10, 12, 14, OAuthQuotaPaceStatus.OnTrack)]
    [InlineData(40, 50, 60, OAuthQuotaPaceStatus.NearLimit)]
    [InlineData(20, 40, 60, OAuthQuotaPaceStatus.LikelyExhaustedEarly)]
    public void Short_window_estimates_early_near_and_on_track(int a, int b, int c, OAuthQuotaPaceStatus expected)
    {
        var result = Estimate([Short(-20, a), Short(-10, b), Short(0, c)]);
        Assert.Equal(expected, result.Status);
        Assert.Equal(expected == OAuthQuotaPaceStatus.LikelyExhaustedEarly, result.ProjectedEarlyBy > TimeSpan.Zero);
        Assert.NotNull(result.ExpectedUsedPercent);
        Assert.NotNull(result.PaceDeltaPercent);
    }

    [Fact]
    public void Single_snapshot_uses_window_average_baseline_instead_of_insufficient_data()
    {
        // 5h window with 2h24m remaining -> 2h36m elapsed (52%), 78% used -> +26% ahead, ETA ~44m.
        var reset = Now.AddHours(2).AddMinutes(24);
        var snapshot = new CodexOAuthUsageSnapshot(Now, "codex", "plus", new(78m, 300, reset), null, null);

        var result = CodexOAuthQuotaPaceCalculator.Estimate([snapshot], false, Now);

        Assert.Equal(OAuthQuotaPaceStatus.LikelyExhaustedEarly, result.Status);
        Assert.Equal(52.0m, result.ExpectedUsedPercent);
        Assert.Equal(26.0m, result.PaceDeltaPercent);
        Assert.True(result.EstimatedTimeToExhaustion > TimeSpan.FromMinutes(40) &&
                    result.EstimatedTimeToExhaustion < TimeSpan.FromMinutes(48));
        Assert.True(result.ProjectedEarlyBy > TimeSpan.FromHours(1));
    }

    [Fact]
    public void Cold_start_and_stale_observations_suppress_noisy_extrapolation()
    {
        // First 6 minutes of a 5h window (2% elapsed) with 5% used -> suppress noise.
        var freshStart = new CodexOAuthUsageSnapshot(Now, "codex", "plus", new(5m, 300, Now.AddMinutes(294)), null, null);
        var cold = CodexOAuthQuotaPaceCalculator.Estimate([freshStart], false, Now);
        Assert.Equal(OAuthQuotaPaceStatus.InsufficientData, cold.Status);
        Assert.Equal(2.0m, cold.ExpectedUsedPercent);

        // Early heavy burst (>= 15%) still alerts immediately.
        var heavyBurst = new CodexOAuthUsageSnapshot(Now, "codex", "plus", new(20m, 300, Now.AddMinutes(294)), null, null);
        Assert.Equal(OAuthQuotaPaceStatus.LikelyExhaustedEarly,
            CodexOAuthQuotaPaceCalculator.Estimate([heavyBurst], false, Now).Status);

        // Stale snapshot (> 15m old) returns InsufficientData.
        Assert.Equal(OAuthQuotaPaceStatus.InsufficientData,
            Estimate([Short(-46, 20), Short(-36, 25), Short(-16, 30)]).Status);
    }

    [Fact]
    public void Boundary_zero_and_hundred_percent_behave_accurately()
    {
        var zero = Estimate([Short(0, 0)]);
        Assert.Equal(OAuthQuotaPaceStatus.OnTrack, zero.Status);
        Assert.Null(zero.EstimatedTimeToExhaustion);

        var exhausted = Estimate([Short(0, 100)]);
        Assert.Equal(OAuthQuotaPaceStatus.LikelyExhaustedEarly, exhausted.Status);
        Assert.Equal(TimeSpan.Zero, exhausted.EstimatedTimeToExhaustion);
        Assert.Equal(TimeSpan.FromMinutes(40), exhausted.ProjectedEarlyBy);
    }

    [Fact]
    public void Two_point_recent_trend_and_jump_protection_work_as_designed()
    {
        // 2 observations spanning 20m (+30%) -> valid recent rate 90%/h, ETA 33.3m vs 40m left -> NearLimit.
        Assert.Equal(OAuthQuotaPaceStatus.NearLimit, Estimate([Short(-20, 20), Short(0, 50)]).Status);

        // Disproportionate +50% jump over 10m stops recent scan and falls back to window average (61% / 4.33h) -> OnTrack.
        var jumped = Estimate([Short(-20, 10), Short(-10, 11), Short(0, 61)]);
        Assert.Equal(OAuthQuotaPaceStatus.OnTrack, jumped.Status);
    }

    [Fact]
    public void A_reset_or_changed_pool_does_not_borrow_history()
    {
        // With single-snapshot fallback, Short(0, 50) at 86.7% elapsed is OnTrack and does NOT borrow prior history.
        var prior = Short(-10, 30);
        var fromPreviousCycle = prior with { Primary = prior.Primary! with { ResetsAtUtc = Now.AddMinutes(-5) } };
        Assert.Equal(OAuthQuotaPaceStatus.OnTrack, Estimate([Short(-20, 20), fromPreviousCycle, Short(0, 50)]).Status);
        Assert.Equal(OAuthQuotaPaceStatus.OnTrack, Estimate([Short(-20, 20), prior with { LimitId = "other" }, Short(0, 50)]).Status);
        Assert.Equal(OAuthQuotaPaceStatus.OnTrack, Estimate([Short(-20, 20), prior, Short(0, 5)]).Status);
    }

    [Fact]
    public void Secondary_long_window_is_independent_and_uses_multi_day_data()
    {
        var samples = Enumerable.Range(0, 4).Select(i =>
            Short(-3 + i, 5) with
            {
                FetchedAtUtc = Now.AddHours(-12 * (3 - i)),
                Secondary = new(30m + 15m * i, 7 * 24 * 60, Now.AddDays(2))
            }).ToArray();
        Assert.Equal(OAuthQuotaPaceStatus.LikelyExhaustedEarly, CodexOAuthQuotaPaceCalculator.Estimate(samples, true, Now).Status);
        // Primary only has 5% used at 86.7% elapsed, independent of secondary's burn.
        Assert.Equal(OAuthQuotaPaceStatus.OnTrack, Estimate(samples).Status);
    }

    private static OAuthQuotaPace Estimate(IReadOnlyList<CodexOAuthUsageSnapshot> samples)
        => CodexOAuthQuotaPaceCalculator.Estimate(samples, false, Now);

    private static CodexOAuthUsageSnapshot Short(int minutes, decimal used)
        => new(Now.AddMinutes(minutes), "codex", "plus", new(used, 300, Now.AddMinutes(40)), null, null);
}
