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
    }

    [Fact]
    public void Sparse_stale_or_single_jump_are_not_extrapolated()
    {
        Assert.Equal(OAuthQuotaPaceStatus.InsufficientData, Estimate([Short(-20, 20), Short(0, 50)]).Status);
        Assert.Equal(OAuthQuotaPaceStatus.InsufficientData, Estimate([Short(-46, 20), Short(-36, 25), Short(-16, 30)]).Status);
        Assert.Equal(OAuthQuotaPaceStatus.InsufficientData, Estimate([Short(-20, 10), Short(-10, 11), Short(0, 61)]).Status);
        Assert.Equal(OAuthQuotaPaceStatus.InsufficientData, Estimate([Short(-20, 10), Short(-10, 10), Short(0, 20)]).Status);
    }

    [Fact]
    public void A_reset_or_changed_pool_does_not_borrow_history()
    {
        var prior = Short(-10, 30);
        var fromPreviousCycle = prior with { Primary = prior.Primary! with { ResetsAtUtc = Now.AddMinutes(-5) } };
        Assert.Equal(OAuthQuotaPaceStatus.InsufficientData, Estimate([Short(-20, 20), fromPreviousCycle, Short(0, 50)]).Status);
        Assert.Equal(OAuthQuotaPaceStatus.InsufficientData, Estimate([Short(-20, 20), prior with { LimitId = "other" }, Short(0, 50)]).Status);
        Assert.Equal(OAuthQuotaPaceStatus.InsufficientData, Estimate([Short(-20, 20), prior, Short(0, 5)]).Status);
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
        Assert.Equal(OAuthQuotaPaceStatus.InsufficientData, Estimate(samples).Status);
    }

    private static OAuthQuotaPace Estimate(IReadOnlyList<CodexOAuthUsageSnapshot> samples)
        => CodexOAuthQuotaPaceCalculator.Estimate(samples, false, Now);

    private static CodexOAuthUsageSnapshot Short(int minutes, decimal used)
        => new(Now.AddMinutes(minutes), "codex", "plus", new(used, 300, Now.AddMinutes(40)), null, null);
}
