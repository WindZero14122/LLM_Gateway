using System.Globalization;
using LLMGateway.Core;

namespace LLMGateway.Server.OAuth;

/// <summary>
/// Runtime settings for the first-party Codex quota reserve. Thresholds are
/// remaining-percent values in the inclusive range 0-100; zero disables a
/// window without turning off the other window. When <paramref name="SmartResetWindowEnabled"/>
/// is true, protection stays active except when any non-expired periodic window
/// resets in less than 10 minutes.
/// </summary>
public readonly record struct CodexQuotaProtectionSettings(
    bool Enabled,
    decimal FiveHourRemainingThresholdPercent,
    decimal WeeklyRemainingThresholdPercent,
    bool SmartResetWindowEnabled = false)
{
    public const decimal DefaultThresholdPercent = 3m;

    public bool IsActive => Enabled || SmartResetWindowEnabled;

    public static CodexQuotaProtectionSettings Default => new(
        Enabled: true,
        FiveHourRemainingThresholdPercent: DefaultThresholdPercent,
        WeeklyRemainingThresholdPercent: DefaultThresholdPercent,
        SmartResetWindowEnabled: true);

    public static bool TryParseThreshold(string? value, out decimal thresholdPercent)
    {
        thresholdPercent = DefaultThresholdPercent;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        if (!decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ||
            parsed is < 0m or > 100m)
        {
            return false;
        }

        thresholdPercent = decimal.Round(parsed, 2, MidpointRounding.AwayFromZero);
        return true;
    }

    public static string FormatThreshold(decimal thresholdPercent)
        => decimal.Round(thresholdPercent, 2, MidpointRounding.AwayFromZero)
            .ToString("0.##", CultureInfo.InvariantCulture);
}

public readonly record struct CodexQuotaProtectionDecision(
    bool Blocked,
    string? WindowName,
    decimal? RemainingPercent,
    decimal? ThresholdPercent)
{
    public static CodexQuotaProtectionDecision Allow => new(false, null, null, null);
}

/// <summary>
/// Pure quota-reserve rule. The five-hour and weekly windows are evaluated
/// independently and combined with logical OR.
/// </summary>
public static class CodexQuotaProtectionRules
{
    public const int FiveHourWindowMinutes = 300;
    public const int WeeklyWindowMinutes = 10_080;
    public static readonly TimeSpan SmartResetDisableLeadTime = TimeSpan.FromMinutes(10);

    public static CodexQuotaProtectionDecision Evaluate(
        CodexOAuthUsageSnapshot? snapshot,
        CodexQuotaProtectionSettings settings,
        DateTimeOffset now)
    {
        if (!settings.IsActive || snapshot is null)
        {
            return CodexQuotaProtectionDecision.Allow;
        }

        if (IsSmartResetBypassActive(snapshot, settings, now))
        {
            return CodexQuotaProtectionDecision.Allow;
        }

        var (fiveHourWindow, weeklyWindow) = ResolveWindows(snapshot);

        var fiveHourTriggered = IsTriggered(
            fiveHourWindow,
            settings.FiveHourRemainingThresholdPercent,
            now);
        var weeklyTriggered = IsTriggered(
            weeklyWindow,
            settings.WeeklyRemainingThresholdPercent,
            now);
        if (!fiveHourTriggered && !weeklyTriggered)
        {
            return CodexQuotaProtectionDecision.Allow;
        }

        if (fiveHourTriggered && weeklyTriggered)
        {
            var fiveHourShortfall = settings.FiveHourRemainingThresholdPercent - fiveHourWindow!.RemainingPercent!.Value;
            var weeklyShortfall = settings.WeeklyRemainingThresholdPercent - weeklyWindow!.RemainingPercent!.Value;
            if (weeklyShortfall > fiveHourShortfall)
            {
                return Blocked("weekly", weeklyWindow.RemainingPercent.Value, settings.WeeklyRemainingThresholdPercent);
            }
        }

        if (fiveHourTriggered)
        {
            return Blocked("5-hour", fiveHourWindow!.RemainingPercent!.Value, settings.FiveHourRemainingThresholdPercent);
        }

        return Blocked("weekly", weeklyWindow!.RemainingPercent!.Value, settings.WeeklyRemainingThresholdPercent);
    }

    public static bool HasUsableWindow(
        CodexOAuthUsageSnapshot? snapshot,
        CodexQuotaProtectionSettings settings,
        DateTimeOffset now)
    {
        if (!settings.IsActive || snapshot is null)
        {
            return false;
        }

        var (fiveHourWindow, weeklyWindow) = ResolveWindows(snapshot);
        return (settings.FiveHourRemainingThresholdPercent > 0m && IsUsable(fiveHourWindow, now)) ||
               (settings.WeeklyRemainingThresholdPercent > 0m && IsUsable(weeklyWindow, now)) ||
               (settings.SmartResetWindowEnabled &&
                (IsResetWithinLeadTime(fiveHourWindow, now) || IsResetWithinLeadTime(weeklyWindow, now)));
    }

    public static bool IsSmartResetBypassActive(
        CodexOAuthUsageSnapshot? snapshot,
        CodexQuotaProtectionSettings settings,
        DateTimeOffset now)
        => settings.SmartResetWindowEnabled && IsSmartResetBypassActive(snapshot, now);

    public static bool IsSmartResetBypassActive(
        CodexOAuthUsageSnapshot? snapshot,
        DateTimeOffset now)
    {
        if (snapshot is null)
        {
            return false;
        }

        var (fiveHourWindow, weeklyWindow) = ResolveWindows(snapshot);
        return IsResetWithinLeadTime(fiveHourWindow, now) ||
               IsResetWithinLeadTime(weeklyWindow, now);
    }

    private static bool IsResetWithinLeadTime(CodexOAuthUsageWindow? window, DateTimeOffset now)
        => window is { ResetsAtUtc: { } resetsAt } &&
           resetsAt > now &&
           resetsAt - now < SmartResetDisableLeadTime;

    private static bool IsUsable(CodexOAuthUsageWindow? window, DateTimeOffset now)
        => window is not null &&
           (window.ResetsAtUtc is null || window.ResetsAtUtc > now) &&
           window.RemainingPercent is not null;

    private static bool IsTriggered(
        CodexOAuthUsageWindow? window,
        decimal thresholdPercent,
        DateTimeOffset now)
        => window is not null &&
           (window.ResetsAtUtc is null || window.ResetsAtUtc > now) &&
           window.RemainingPercent is { } remaining &&
           remaining < thresholdPercent;

    private static (CodexOAuthUsageWindow? FiveHour, CodexOAuthUsageWindow? Weekly) ResolveWindows(
        CodexOAuthUsageSnapshot snapshot)
    {
        var fiveHour = snapshot.Primary?.WindowMinutes == FiveHourWindowMinutes
            ? snapshot.Primary
            : snapshot.Secondary?.WindowMinutes == FiveHourWindowMinutes
                ? snapshot.Secondary
                : null;
        var weekly = snapshot.Secondary?.WindowMinutes == WeeklyWindowMinutes
            ? snapshot.Secondary
            : snapshot.Primary?.WindowMinutes == WeeklyWindowMinutes
                ? snapshot.Primary
                : null;

        // Legacy snapshots may omit windowMinutes. Assign each position at most
        // once to avoid counting the same window as both five-hour and weekly.
        var primaryClaimed = ReferenceEquals(fiveHour, snapshot.Primary) || ReferenceEquals(weekly, snapshot.Primary);
        var secondaryClaimed = ReferenceEquals(fiveHour, snapshot.Secondary) || ReferenceEquals(weekly, snapshot.Secondary);

        if (fiveHour is null)
        {
            if (snapshot.Primary is { WindowMinutes: null } primary && !primaryClaimed)
            {
                fiveHour = primary;
                primaryClaimed = true;
            }
            else if (snapshot.Secondary is { WindowMinutes: null } secondary && !secondaryClaimed)
            {
                fiveHour = secondary;
                secondaryClaimed = true;
            }
        }

        if (weekly is null)
        {
            if (snapshot.Secondary is { WindowMinutes: null } secondary && !secondaryClaimed)
            {
                weekly = secondary;
            }
            else if (snapshot.Primary is { WindowMinutes: null } primary && !primaryClaimed)
            {
                weekly = primary;
            }
        }

        return (fiveHour, weekly);
    }

    private static CodexQuotaProtectionDecision Blocked(
        string windowName,
        decimal remainingPercent,
        decimal thresholdPercent)
        => new(true, windowName, remainingPercent, thresholdPercent);
}
