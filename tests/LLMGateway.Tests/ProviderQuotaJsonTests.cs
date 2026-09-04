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
                    new DateTimeOffset(2026, 9, 4, 5, 0, 0, TimeSpan.Zero),
                    new ProviderQuotaBaseline(new DateTimeOffset(2026, 9, 4, 8, 0, 0, TimeSpan.Zero), 35.2m)),
                new ProviderQuotaPlan(true, 500m, null, null),
                new ProviderQuotaPlan(false, null, null, null)));

        var json = GatewayConfigurationJson.SerializeQuotaReference(reference);
        var restored = GatewayConfigurationJson.DeserializeQuotaReference(json);

        Assert.Equal(reference.Version, restored.Version);
        Assert.Equal(reference.Enabled, restored.Enabled);
        Assert.Equal(reference.Plans.FiveHour, restored.Plans.FiveHour);
        Assert.Equal(reference.Plans.Weekly, restored.Plans.Weekly);
        Assert.Equal(reference.Plans.Monthly, restored.Plans.Monthly);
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
            """{"version":1,"enabled":true,"plans":{"fiveHour":{"enabled":true,"limitCny":100.0,"cycleAnchorUtc":"2026-09-04T05:00:00Z","baseline":null}}}""");

        Assert.True(reference.Enabled);
        Assert.True(reference.Plans.FiveHour.Enabled);
        Assert.Equal(100.0m, reference.Plans.FiveHour.LimitCny);
        Assert.False(reference.Plans.Weekly.Enabled);
        Assert.False(reference.Plans.Monthly.Enabled);
    }

    [Fact]
    public void Legacy_json_with_mode_field_still_loads_as_fixed()
    {
        // v0.9.10 的旧配置带有 mode 字段；反序列化自动忽略未知字段，周期一律按固定窗口计算。
        var reference = GatewayConfigurationJson.DeserializeQuotaReference(
            """{"version":1,"enabled":true,"plans":{"weekly":{"enabled":true,"mode":"Rolling","limitCny":300,"cycleAnchorUtc":null,"baseline":null}}}""");

        Assert.True(reference.Plans.Weekly.Enabled);
        Assert.Equal(300m, reference.Plans.Weekly.LimitCny);
        Assert.Null(reference.Plans.Weekly.CycleAnchorUtc);
    }
}
