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
                new ProviderQuotaPlan(true, ProviderQuotaWindowMode.Fixed, 100.5m,
                    new DateTimeOffset(2026, 9, 4, 5, 0, 0, TimeSpan.Zero),
                    new ProviderQuotaBaseline(new DateTimeOffset(2026, 9, 4, 8, 0, 0, TimeSpan.Zero), 35.2m)),
                new ProviderQuotaPlan(true, ProviderQuotaWindowMode.Rolling, 500m, null, null),
                new ProviderQuotaPlan(false, ProviderQuotaWindowMode.Fixed, null, null, null)));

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
            """{"version":1,"enabled":true,"plans":{"fiveHour":{"enabled":true,"mode":"Fixed","limitCny":100.0,"cycleAnchorUtc":"2026-09-04T05:00:00Z","baseline":null}}}""");

        Assert.True(reference.Enabled);
        Assert.True(reference.Plans.FiveHour.Enabled);
        Assert.Equal(100.0m, reference.Plans.FiveHour.LimitCny);
        Assert.Equal(ProviderQuotaWindowMode.Fixed, reference.Plans.FiveHour.Mode);
        Assert.False(reference.Plans.Weekly.Enabled);
        Assert.False(reference.Plans.Monthly.Enabled);
    }

    [Fact]
    public void Unknown_mode_falls_back_to_fixed()
    {
        var reference = GatewayConfigurationJson.DeserializeQuotaReference(
            """{"version":1,"enabled":true,"plans":{"weekly":{"enabled":true,"mode":"Whatever","limitCny":1}}}""");

        Assert.Equal(ProviderQuotaWindowMode.Fixed, reference.Plans.Weekly.Mode);
    }
}
