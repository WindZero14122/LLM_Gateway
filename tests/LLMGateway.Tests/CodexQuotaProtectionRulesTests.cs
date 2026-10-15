using LLMGateway.Core;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexQuotaProtectionRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null, 3)]
    [InlineData("", 3)]
    [InlineData("0", 0)]
    [InlineData("2.5", 2.5)]
    [InlineData("100", 100)]
    public void Threshold_parser_accepts_supported_values(string? value, decimal expected)
    {
        Assert.True(CodexQuotaProtectionSettings.TryParseThreshold(value, out var parsed));
        Assert.Equal(expected, parsed);
    }

    [Theory]
    [InlineData("-0.1")]
    [InlineData("100.1")]
    [InlineData("not-a-number")]
    public void Threshold_parser_rejects_invalid_values(string value)
    {
        Assert.False(CodexQuotaProtectionSettings.TryParseThreshold(value, out _));
    }

    [Fact]
    public void Five_hour_window_uses_its_own_threshold()
    {
        var snapshot = Snapshot(FiveHour(usedPercent: 97.5m), Weekly(usedPercent: 50m));

        var decision = CodexQuotaProtectionRules.Evaluate(
            snapshot,
            new CodexQuotaProtectionSettings(true, 3m, 0m),
            Now);

        Assert.True(decision.Blocked);
        Assert.Equal("5-hour", decision.WindowName);
        Assert.Equal(2.5m, decision.RemainingPercent);
        Assert.Equal(3m, decision.ThresholdPercent);
    }

    [Fact]
    public void Weekly_window_uses_its_own_threshold_and_does_not_depend_on_primary_position()
    {
        var snapshot = Snapshot(Weekly(usedPercent: 96m), FiveHour(usedPercent: 50m));

        var decision = CodexQuotaProtectionRules.Evaluate(
            snapshot,
            new CodexQuotaProtectionSettings(true, 0m, 5m),
            Now);

        Assert.True(decision.Blocked);
        Assert.Equal("weekly", decision.WindowName);
        Assert.Equal(4m, decision.RemainingPercent);
        Assert.Equal(5m, decision.ThresholdPercent);
    }

    [Fact]
    public void Either_window_triggers_the_logical_or_rule()
    {
        var snapshot = Snapshot(FiveHour(usedPercent: 98m), Weekly(usedPercent: 99m));

        var decision = CodexQuotaProtectionRules.Evaluate(
            snapshot,
            new CodexQuotaProtectionSettings(true, 1m, 2m),
            Now);

        Assert.True(decision.Blocked);
        Assert.Equal("weekly", decision.WindowName);
    }

    [Fact]
    public void Threshold_equality_allows_the_request()
    {
        var snapshot = Snapshot(FiveHour(usedPercent: 97m), Weekly(usedPercent: 95m));

        var decision = CodexQuotaProtectionRules.Evaluate(
            snapshot,
            new CodexQuotaProtectionSettings(true, 3m, 5m),
            Now);

        Assert.False(decision.Blocked);
    }

    [Fact]
    public void Expired_window_is_ignored()
    {
        var snapshot = Snapshot(
            new CodexOAuthUsageWindow(99m, 300, Now.AddMinutes(-1)),
            Weekly(usedPercent: 50m));

        var decision = CodexQuotaProtectionRules.Evaluate(
            snapshot,
            new CodexQuotaProtectionSettings(true, 3m, 3m),
            Now);

        Assert.False(decision.Blocked);
    }

    [Fact]
    public void Missing_window_minutes_falls_back_to_primary_and_secondary_positions()
    {
        var snapshot = Snapshot(
            new CodexOAuthUsageWindow(99m, null, Now.AddHours(1)),
            new CodexOAuthUsageWindow(98m, null, Now.AddDays(1)));

        var decision = CodexQuotaProtectionRules.Evaluate(
            snapshot,
            new CodexQuotaProtectionSettings(true, 2m, 3m),
            Now);

        Assert.True(decision.Blocked);
        Assert.Equal("5-hour", decision.WindowName);
        Assert.Equal(1m, decision.RemainingPercent);
    }

    [Fact]
    public void Single_legacy_window_is_not_counted_twice()
    {
        var snapshot = Snapshot(
            new CodexOAuthUsageWindow(50m, null, Now.AddHours(1)),
            null);

        var decision = CodexQuotaProtectionRules.Evaluate(
            snapshot,
            new CodexQuotaProtectionSettings(true, 0m, 3m),
            Now);

        Assert.False(decision.Blocked);
    }

    [Fact]
    public void Zero_threshold_disables_only_that_window()
    {
        var snapshot = Snapshot(FiveHour(usedPercent: 99.9m), Weekly(usedPercent: 99.9m));

        var decision = CodexQuotaProtectionRules.Evaluate(
            snapshot,
            new CodexQuotaProtectionSettings(true, 0m, 0m),
            Now);

        Assert.False(decision.Blocked);
    }

    [Fact]
    public void Global_switch_disables_protection()
    {
        var snapshot = Snapshot(FiveHour(usedPercent: 100m), Weekly(usedPercent: 100m));

        var decision = CodexQuotaProtectionRules.Evaluate(
            snapshot,
            new CodexQuotaProtectionSettings(false, 5m, 5m),
            Now);

        Assert.False(decision.Blocked);
    }

    private static CodexOAuthUsageSnapshot Snapshot(
        CodexOAuthUsageWindow? primary,
        CodexOAuthUsageWindow? secondary)
        => new(Now, "pro", "pro", primary, secondary, null);

    private static CodexOAuthUsageWindow FiveHour(decimal usedPercent)
        => new(usedPercent, CodexQuotaProtectionRules.FiveHourWindowMinutes, Now.AddHours(1));

    private static CodexOAuthUsageWindow Weekly(decimal usedPercent)
        => new(usedPercent, CodexQuotaProtectionRules.WeeklyWindowMinutes, Now.AddDays(1));
}
