namespace LLMGateway.Core.OAuth;

public enum OAuthQuotaPaceStatus
{
    InsufficientData,
    OnTrack,
    NearLimit,
    LikelyExhaustedEarly
}

public readonly record struct OAuthQuotaPace(
    OAuthQuotaPaceStatus Status,
    TimeSpan? ProjectedEarlyBy = null,
    decimal? ExpectedUsedPercent = null,
    decimal? PaceDeltaPercent = null,
    TimeSpan? EstimatedTimeToExhaustion = null);

/// <summary>Display-only estimate from recent official snapshots and window progress of a single account.</summary>
public static class CodexOAuthQuotaPaceCalculator
{
    public static OAuthQuotaPace Estimate(
        IReadOnlyList<CodexOAuthUsageSnapshot> history, bool secondary, DateTimeOffset nowUtc)
    {
        var unknown = new OAuthQuotaPace(OAuthQuotaPaceStatus.InsufficientData);
        var ordered = history.OrderByDescending(x => x.FetchedAtUtc).ToArray();
        if (ordered.Length == 0) return unknown;
        CodexOAuthUsageWindow? Window(CodexOAuthUsageSnapshot row) => secondary ? row.Secondary : row.Primary;

        var latest = ordered[0];
        var window = Window(latest);
        if (latest.FetchedAtUtc > nowUtc || nowUtc - latest.FetchedAtUtc > TimeSpan.FromMinutes(15) ||
            window is not { UsedPercent: >= 0m and <= 100m, WindowMinutes: > 0, ResetsAtUtc: { } reset } ||
            reset <= nowUtc)
        {
            return unknown;
        }

        var windowDuration = TimeSpan.FromMinutes(window.WindowMinutes.Value);
        if (reset - latest.FetchedAtUtc > windowDuration + TimeSpan.FromSeconds(30))
        {
            return unknown;
        }

        decimal latestUsed = window.UsedPercent.Value;
        var windowStart = reset - windowDuration;
        var elapsedRaw = latest.FetchedAtUtc - windowStart;
        var elapsed = elapsedRaw < TimeSpan.Zero
            ? TimeSpan.Zero
            : elapsedRaw > windowDuration
                ? windowDuration
                : elapsedRaw;
        var remainingAtObs = reset - latest.FetchedAtUtc;
        var remainingAtNow = reset - nowUtc;
        var elapsedFraction = windowDuration.TotalSeconds > 0d
            ? elapsed.TotalSeconds / windowDuration.TotalSeconds
            : 0d;
        var expectedUsed = decimal.Round((decimal)(elapsedFraction * 100d), 1, MidpointRounding.AwayFromZero);
        var paceDelta = decimal.Round(latestUsed - expectedUsed, 1, MidpointRounding.AwayFromZero);

        if (latestUsed >= 100m)
        {
            return new(OAuthQuotaPaceStatus.LikelyExhaustedEarly, remainingAtNow, expectedUsed, paceDelta, TimeSpan.Zero);
        }

        bool longWindow = window.WindowMinutes.Value >= 24 * 60;
        var horizon = longWindow ? TimeSpan.FromHours(24) : TimeSpan.FromHours(1);
        var largestGap = longWindow ? TimeSpan.FromHours(18) : TimeSpan.FromMinutes(45);
        var minimumSpan = longWindow ? TimeSpan.FromHours(2) : TimeSpan.FromMinutes(10);
        DateTimeOffset firstTime = latest.FetchedAtUtc;
        decimal firstUsed = latestUsed;
        int observations = 1;

        foreach (var earlier in ordered.Skip(1))
        {
            if (earlier.FetchedAtUtc == firstTime) continue;
            if (latest.FetchedAtUtc - earlier.FetchedAtUtc > horizon || firstTime - earlier.FetchedAtUtc > largestGap ||
                !string.Equals(latest.LimitId, earlier.LimitId, StringComparison.Ordinal) ||
                !string.Equals(latest.PlanType, earlier.PlanType, StringComparison.Ordinal) ||
                Window(earlier) is not { UsedPercent: >= 0m and <= 100m, ResetsAtUtc: { } earlierReset } sample ||
                !OAuthQuotaReferenceCalculator.SameMeasurementEpoch(window.WindowMinutes, reset, sample.WindowMinutes, earlierReset) ||
                earlierReset - earlier.FetchedAtUtc > windowDuration + TimeSpan.FromSeconds(30) ||
                sample.UsedPercent.Value > firstUsed)
            {
                break;
            }

            var increase = firstUsed - sample.UsedPercent.Value;
            // A sudden disproportionate jump over a tiny span is not a reliable recent rate.
            if (increase >= 35m && firstTime - earlier.FetchedAtUtc <= minimumSpan) break;
            observations++;
            firstTime = earlier.FetchedAtUtc;
            firstUsed = sample.UsedPercent.Value;
        }

        var span = latest.FetchedAtUtc - firstTime;
        var delta = latestUsed - firstUsed;
        double? recentRatePerHour = observations >= 2 && span >= minimumSpan && delta >= 1m && span.TotalHours > 0d
            ? (double)delta / span.TotalHours
            : null;

        // Suppress early cold-start noise when very little time and quota have elapsed without recent trend.
        if (elapsedFraction < 0.03d && latestUsed < 15m && recentRatePerHour is null)
        {
            return new(OAuthQuotaPaceStatus.InsufficientData, null, expectedUsed, paceDelta, null);
        }

        if (latestUsed == 0m)
        {
            return new(OAuthQuotaPaceStatus.OnTrack, null, expectedUsed, paceDelta, null);
        }

        double? averageRatePerHour = elapsed.TotalMinutes >= 1d && latestUsed > 0m
            ? (double)latestUsed / elapsed.TotalHours
            : null;

        // Prefer the recent sliding-window rate when available so idle history does not mask active bursts;
        // fall back to window-average pace when only a single snapshot or flat recent history exists.
        double? effectiveRatePerHour = recentRatePerHour ?? averageRatePerHour;
        if (effectiveRatePerHour is not { } rate || rate <= 0d || double.IsNaN(rate) || double.IsInfinity(rate))
        {
            return new(OAuthQuotaPaceStatus.InsufficientData, null, expectedUsed, paceDelta, null);
        }

        var etaHours = (double)(100m - latestUsed) / rate;
        if (double.IsNaN(etaHours) || double.IsInfinity(etaHours) || etaHours <= 0d)
        {
            return new(OAuthQuotaPaceStatus.InsufficientData, null, expectedUsed, paceDelta, null);
        }

        var etaAtObs = etaHours >= 365d * 24d ? TimeSpan.FromDays(365) : TimeSpan.FromHours(etaHours);
        var earlyBy = remainingAtObs - etaAtObs;
        var obsAge = nowUtc - latest.FetchedAtUtc;
        var etaAtNow = etaAtObs > obsAge ? etaAtObs - obsAge : TimeSpan.Zero;
        var margin = longWindow ? TimeSpan.FromHours(3) : TimeSpan.FromMinutes(15);
        if (earlyBy > margin)
        {
            var clampedEarlyBy = earlyBy < remainingAtNow ? earlyBy : remainingAtNow;
            return new(OAuthQuotaPaceStatus.LikelyExhaustedEarly, clampedEarlyBy, expectedUsed, paceDelta, etaAtNow);
        }

        if (earlyBy >= -margin)
        {
            return new(OAuthQuotaPaceStatus.NearLimit, null, expectedUsed, paceDelta, etaAtNow <= remainingAtNow ? etaAtNow : null);
        }

        return new(OAuthQuotaPaceStatus.OnTrack, null, expectedUsed, paceDelta, null);
    }
}
