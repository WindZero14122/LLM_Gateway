using LLMGateway.Core.Quota;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class ProviderQuotaJsonTests
{
    [Fact]
    public void Round_trip_preserves_every_field()
    {
        var reference = new ProviderQuotaReference(
            ProviderQuotaReference.CurrentVersion,
            true,
            new ProviderQuotaPlanSet(
                new ProviderQuotaPlan(true, 100.5m,
                    new ProviderQuotaBaseline(
                        new DateTimeOffset(2026, 9, 4, 8, 0, 0, TimeSpan.Zero),
                        35.2m,
                        new DateTimeOffset(2026, 9, 4, 9, 30, 0, TimeSpan.Zero)),
                    new ProviderQuotaCallActivation(true, new DateTimeOffset(2026, 9, 4, 7, 0, 0, TimeSpan.Zero))),
                new ProviderQuotaPlan(true, 500m, null),
                new ProviderQuotaPlan(false, null, null)),
            BalanceEnabled: true,
            CustomBalanceEndpointUrl: "https://balance.example.com/query");

        var json = GatewayConfigurationJson.SerializeQuotaReference(reference);
        var restored = GatewayConfigurationJson.DeserializeQuotaReference(json);

        Assert.Equal(reference.Version, restored.Version);
        Assert.Equal(reference.Enabled, restored.Enabled);
        Assert.Equal(reference.Plans.FiveHour, restored.Plans.FiveHour);
        Assert.Equal(reference.Plans.Weekly, restored.Plans.Weekly);
        Assert.Equal(reference.Plans.Monthly, restored.Plans.Monthly);
        Assert.Equal(reference.BalanceEnabled, restored.BalanceEnabled);
        Assert.Equal(reference.CustomBalanceEndpointUrl, restored.CustomBalanceEndpointUrl);
        Assert.Equal(new DateTimeOffset(2026, 9, 4, 9, 30, 0, TimeSpan.Zero), restored.Plans.FiveHour.Baseline!.CalibratedAtUtc);
        // v0.9.12 起新 JSON 不再包含 cycleAnchorUtc。
        Assert.DoesNotContain("cycleAnchorUtc", json);
    }

    [Fact]
    public void Legacy_balance_fields_default_to_disabled_and_unconfigured()
    {
        var reference = GatewayConfigurationJson.DeserializeQuotaReference(
            """{"version":1,"enabled":true,"plans":{}}""");

        Assert.False(reference.BalanceEnabled);
        Assert.Null(reference.CustomBalanceEndpointUrl);
    }

    [Fact]
    public void Null_empty_or_invalid_json_returns_disabled_default()
    {
        foreach (var json in new[] { null, "", "   ", "{not json", "[1,2,3]" })
        {
            var reference = GatewayConfigurationJson.DeserializeQuotaReference(json);
            Assert.False(reference.Enabled);
            Assert.False(reference.Plans.FiveHour.Enabled);
            Assert.False(reference.Plans.Weekly.Enabled);
            Assert.False(reference.Plans.Monthly.Enabled);
        }
    }

    [Fact]
    public void Missing_plans_are_filled_with_disabled_defaults()
    {
        var reference = GatewayConfigurationJson.DeserializeQuotaReference(
            """{"version":1,"enabled":true,"plans":{"fiveHour":{"enabled":true,"limitCny":100.0,"baseline":null}}}""");

        Assert.True(reference.Enabled);
        Assert.True(reference.Plans.FiveHour.Enabled);
        Assert.Equal(100.0m, reference.Plans.FiveHour.LimitCny);
        Assert.False(reference.Plans.Weekly.Enabled);
        Assert.False(reference.Plans.Monthly.Enabled);
    }

    [Fact]
    public void Legacy_json_with_mode_and_anchor_still_loads()
    {
        // v0.9.10 旧配置：mode 被忽略（一律固定周期）；cycleAnchorUtc 映射为初始额度 0 的校准起点，
        // 保证既有窗口边界与统计行为不变。
        var reference = GatewayConfigurationJson.DeserializeQuotaReference(
            """{"version":1,"enabled":true,"plans":{"weekly":{"enabled":true,"mode":"Rolling","limitCny":10000,"cycleAnchorUtc":"2026-09-03T08:00:00Z","baseline":null}}}""");

        Assert.True(reference.Plans.Weekly.Enabled);
        Assert.Equal(10000m, reference.Plans.Weekly.LimitCny);
        var baseline = Assert.IsType<ProviderQuotaBaseline>(reference.Plans.Weekly.Baseline);
        Assert.Equal(new DateTimeOffset(2026, 9, 3, 8, 0, 0, TimeSpan.Zero), baseline.StartedAtUtc);
        Assert.Equal(0m, baseline.InitialUsedCny);
        Assert.Equal(baseline.StartedAtUtc, baseline.EffectiveCalibratedAtUtc);
    }

    [Fact]
    public void Baseline_takes_precedence_over_legacy_anchor()
    {
        var reference = GatewayConfigurationJson.DeserializeQuotaReference(
            """{"version":1,"enabled":true,"plans":{"monthly":{"enabled":true,"cycleAnchorUtc":"2026-09-01T00:00:00Z","baseline":{"startedAtUtc":"2026-09-04T12:00:00Z","initialUsedCny":52.5}}}}""");

        var baseline = Assert.IsType<ProviderQuotaBaseline>(reference.Plans.Monthly.Baseline);
        Assert.Equal(new DateTimeOffset(2026, 9, 4, 12, 0, 0, TimeSpan.Zero), baseline.StartedAtUtc);
        Assert.Equal(52.5m, baseline.InitialUsedCny);
    }
}
