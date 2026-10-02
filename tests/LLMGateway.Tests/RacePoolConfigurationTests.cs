using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class RacePoolConfigurationTests
{
    [Fact]
    public void Configuration_keeps_both_stages_and_all_new_options()
    {
        var config = new RaceModelConfig(
            [
                new RaceModelMember("fallback", 2, stage: RaceMemberStage.Fallback),
                new RaceModelMember("primary", 1)
            ],
            allowUnknownCapabilities: true,
            fallbackMode: RaceFallbackMode.Race,
            enableInternalReuse: true,
            competitionFirstOutputTimeoutSeconds: 17,
            fallbackFirstOutputTimeoutSeconds: 23);

        Assert.Equal(new[] { "primary" }, config.CompetitionMembers.Select(member => member.ProviderModelId));
        Assert.Equal(new[] { "fallback" }, config.FallbackMembers.Select(member => member.ProviderModelId));
        Assert.Equal(2, config.Members.Count);
        Assert.Equal(RaceFallbackMode.Race, config.FallbackMode);
        Assert.True(config.EnableInternalReuse);
        Assert.Equal(17, config.CompetitionFirstOutputTimeoutSeconds);
        Assert.Equal(23, config.FallbackFirstOutputTimeoutSeconds);

        var restored = GatewayConfigurationJson.DeserializeRace(GatewayConfigurationJson.SerializeRace(config));
        Assert.Equal(config.Members.Select(member => (member.ProviderModelId, member.Priority, member.IsEnabled, member.Name, member.Stage)),
            restored.Members.Select(member => (member.ProviderModelId, member.Priority, member.IsEnabled, member.Name, member.Stage)));
        Assert.Equal(config.AllowUnknownCapabilities, restored.AllowUnknownCapabilities);
        Assert.Equal(config.FallbackMode, restored.FallbackMode);
        Assert.Equal(config.EnableInternalReuse, restored.EnableInternalReuse);
        Assert.Equal(config.CompetitionFirstOutputTimeoutSeconds, restored.CompetitionFirstOutputTimeoutSeconds);
        Assert.Equal(config.FallbackFirstOutputTimeoutSeconds, restored.FallbackFirstOutputTimeoutSeconds);
    }

    [Fact]
    public void Legacy_json_uses_competition_serial_and_default_timeouts()
    {
        var restored = GatewayConfigurationJson.DeserializeRace("""
            {"allowUnknownCapabilities":false,"members":[{"providerModelId":"m1","priority":0,"isEnabled":true,"name":null}]}
            """);

        Assert.Equal(RaceMemberStage.Competition, Assert.Single(restored.Members).Stage);
        Assert.Equal(RaceFallbackMode.Serial, restored.FallbackMode);
        Assert.False(restored.EnableInternalReuse);
        Assert.Equal(30, restored.CompetitionFirstOutputTimeoutSeconds);
        Assert.Equal(30, restored.FallbackFirstOutputTimeoutSeconds);
    }

    [Fact]
    public void Invalid_enum_timeout_and_duplicate_members_are_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RaceModelMember("m", stage: (RaceMemberStage)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RaceModelConfig([new RaceModelMember("m")], fallbackMode: (RaceFallbackMode)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RaceModelConfig([new RaceModelMember("m")], competitionFirstOutputTimeoutSeconds: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RaceModelConfig([new RaceModelMember("m")], fallbackFirstOutputTimeoutSeconds: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RaceModelConfig([new RaceModelMember("m")], competitionFirstOutputTimeoutSeconds: 86_401));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RaceModelConfig([new RaceModelMember("m")], fallbackFirstOutputTimeoutSeconds: 86_401));
        Assert.Equal(86_400, new RaceModelConfig([new RaceModelMember("m")], competitionFirstOutputTimeoutSeconds: 86_400).CompetitionFirstOutputTimeoutSeconds);
        Assert.Throws<ArgumentException>(() => new RaceModelConfig([new RaceModelMember("Model-A"), new RaceModelMember("model-a", stage: RaceMemberStage.Fallback)]));
    }

    [Fact]
    public void Json_rejects_unknown_stage_and_fallback_mode_values()
    {
        Assert.Throws<InvalidDataException>(() => GatewayConfigurationJson.DeserializeRace(
            """{"allowUnknownCapabilities":false,"fallbackMode":"parallelish","members":[]}"""));
        Assert.Throws<InvalidDataException>(() => GatewayConfigurationJson.DeserializeRace(
            """{"allowUnknownCapabilities":false,"members":[{"providerModelId":"m","priority":0,"isEnabled":true,"stage":"later"}]}"""));
    }
}
