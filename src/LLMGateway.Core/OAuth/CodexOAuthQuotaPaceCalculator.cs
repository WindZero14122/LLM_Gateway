namespace LLMGateway.Core.OAuth;

public enum OAuthQuotaPaceStatus
{
    InsufficientData,
    OnTrack,
    NearLimit,
    LikelyExhaustedEarly
}

public readonly record struct OAuthQuotaPace(OAuthQuotaPaceStatus Status, TimeSpan? ProjectedEarlyBy = null);

/// <summary>Display-only estimate from recent official snapshots of a single account.</summary>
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
            reset <= nowUtc || reset - latest.FetchedAtUtc > TimeSpan.FromMinutes(window.WindowMinutes.Value) + TimeSpan.FromSeconds(30))
        {
            return unknown;
        }

        decimal latestUsed = window.UsedPercent.Value;
        if (latestUsed == 100m) return new(OAuthQuotaPaceStatus.LikelyExhaustedEarly, reset - nowUtc);

        bool longWindow = window.WindowMinutes.Value >= 24 * 60;
        var horizon = longWindow ? TimeSpan.FromDays(3) : TimeSpan.FromHours(1);
        var largestGap = longWindow ? TimeSpan.FromHours(18) : TimeSpan.FromMinutes(25);
        var minimumSpan = longWindow ? TimeSpan.FromHours(8) : TimeSpan.FromMinutes(12);
        DateTimeOffset firstTime = latest.FetchedAtUtc;
        decimal firstUsed = latestUsed;
        int growthIntervals = 0;
        int observations = 1;

        foreach (var earlier in ordered.Skip(1))
        {
            if (earlier.FetchedAtUtc == firstTime) continue;
            if (latest.FetchedAtUtc - earlier.FetchedAtUtc > horizon || firstTime - earlier.FetchedAtUtc > largestGap ||
                !string.Equals(latest.LimitId, earlier.LimitId, StringComparison.Ordinal) ||
                !string.Equals(latest.PlanType, earlier.PlanType, StringComparison.Ordinal) ||
                Window(earlier) is not { UsedPercent: >= 0m and <= 100m, ResetsAtUtc: { } earlierReset } sample ||
                !OAuthQuotaReferenceCalculator.SameMeasurementEpoch(window.WindowMinutes, reset, sample.WindowMinutes, earlierReset) ||
                earlierReset - earlier.FetchedAtUtc > TimeSpan.FromMinutes(window.WindowMinutes.Value) + TimeSpan.FromSeconds(30) ||
                sample.UsedPercent.Value > firstUsed)
            {
                break;
            }

            var increase = firstUsed - sample.UsedPercent.Value;
            // A sudden disproportionate change is not a stable consumption rate.
            if (increase >= 35m && firstTime - earlier.FetchedAtUtc < minimumSpan) break;
            if (increase > 0m) growthIntervals++;
            observations++;
            firstTime = earlier.FetchedAtUtc;
            firstUsed = sample.UsedPercent.Value;
        }

        var span = latest.FetchedAtUtc - firstTime;
        var delta = latestUsed - firstUsed;
        if (observations < 3 || growthIntervals < 2 || span < minimumSpan || delta < 0.5m)
            return unknown;

        var hoursAtPace = (double)((100m - latestUsed) / delta) * span.TotalHours;
        var untilProjectedAtObservation = TimeSpan.FromHours(hoursAtPace);
        var margin = longWindow ? TimeSpan.FromHours(3) : TimeSpan.FromMinutes(15);
        var earlyBy = (reset - latest.FetchedAtUtc) - untilProjectedAtObservation;
        if (earlyBy > margin) return new(OAuthQuotaPaceStatus.LikelyExhaustedEarly, earlyBy < reset - nowUtc ? earlyBy : reset - nowUtc);
        if (earlyBy >= -margin) return new(OAuthQuotaPaceStatus.NearLimit);
        return new(OAuthQuotaPaceStatus.OnTrack);
    }
}
