using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Inspirations;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class RoutingReasoningDefaultsTests
{
    [Fact]
    public void Unknown_and_invalid_defaults_do_not_change_existing_behavior()
    {
        Assert.Null(ReasoningDefaults.Parse("999"));
        Assert.Null(ReasoningDefaults.Parse("3"));
        Assert.Null(ReasoningDefaults.Parse("none"));
        Assert.Null(ReasoningDefaults.Parse("low,high"));
        Assert.Equal(ReasoningEffort.XHigh, ReasoningDefaults.Parse(" xhigh "));
        var legacy = JsonSerializer.Deserialize<InspirationPriorityDecisionSettings>("""{"Engine":"InternalModel"}""")!;
        Assert.Null(legacy.Normalize().InternalDefaultReasoningEffort);
        var decision = legacy with { InternalDefaultReasoningEffort = ReasoningEffort.High };
        Assert.Equal(ReasoningEffort.High,
            JsonSerializer.Deserialize<InspirationPriorityDecisionSettings>(JsonSerializer.Serialize(decision))!.Normalize().InternalDefaultReasoningEffort);
        var race = new RaceModelConfig([new RaceModelMember("entry")], defaultReasoningEffort: ReasoningEffort.XHigh);
        Assert.Equal(ReasoningEffort.XHigh, GatewayConfigurationJson.DeserializeRace(
            GatewayConfigurationJson.SerializeRace(race)).DefaultReasoningEffort);
    }

    [Fact]
    public void Unsupported_candidates_are_not_forced_into_the_pool_tier()
    {
        var restricted = new ProviderModel("model", "provider", "target",
            CapabilityProfile.FromSupported(Capability.Reasoning), reasoningEfforts: [ReasoningEffort.High]);
        Assert.Null(RequestReasoningDefault.Resolve(ReasoningEffort.Low, restricted, ProviderKind.OpenAiCompatibleApiKey));
        Assert.Equal("high", RequestReasoningDefault.Resolve(ReasoningEffort.High, restricted, ProviderKind.OpenAiCompatibleApiKey));
        Assert.Null(RequestReasoningDefault.Resolve(ReasoningEffort.Max, restricted, ProviderKind.CodexOAuth));
        Assert.Equal("high", RequestReasoningDefault.Resolve(ReasoningEffort.High, restricted, ProviderKind.CodexOAuth));
        var disabled = new ProviderModel("unsupported", "provider", "target", CapabilityProfile.FromStates(
            new Dictionary<Capability, CapabilityState> { [Capability.Reasoning] = CapabilityState.Unsupported }));
        Assert.Null(RequestReasoningDefault.Resolve(ReasoningEffort.Low, disabled, ProviderKind.CodexOAuth));
    }

    [Theory]
    [InlineData("gemini-4-argon", ReasoningEffort.Max, null)]
    [InlineData("antigravity-gemini-4-argon", ReasoningEffort.XHigh, null)]
    [InlineData("gemini-4-argon", ReasoningEffort.High, "high")]
    [InlineData("gemini-4-argon", ReasoningEffort.Medium, "medium")]
    [InlineData("gemini-4-argon", ReasoningEffort.Low, "low")]
    public void Argon_respects_the_native_ladder_without_an_editor_declaration(
        string upstream, ReasoningEffort effort, string? expected)
    {
        var direct = new ProviderModel("model", "provider", upstream);
        var alias = new ProviderModel("alias", "provider", "alternate");
        Assert.Equal(expected, RequestReasoningDefault.Resolve(effort, direct, ProviderKind.AntigravityOAuth));
        Assert.Equal(expected, RequestReasoningDefault.Resolve(effort, alias, ProviderKind.AntigravityOAuth, upstream));
    }

    [Theory]
    [InlineData("""{"reasoning_effort":"none"}""")]
    [InlineData("""{"reasoning":{"effort":"none"}}""")]
    [InlineData("""{"reasoning":{"mode":"persistent"}}""")]
    [InlineData("""{"thinking":{"type":"disabled"}}""")]
    [InlineData("""{"enable_thinking":false}""")]
    public void Explicit_reasoning_is_preserved(string input)
    {
        Assert.Equal(input, RequestReasoningDefault.Apply(input, "high"));
        Assert.Equal(input, RequestReasoningDefault.Apply(input, "high", responses: true));
    }

    [Fact]
    public void Native_configuration_update_prevents_an_additional_request_default()
    {
        const string input = """{"input":[{"type":"configuration_update","reasoning":{"effort":"none"}}]}""";
        Assert.Equal(input, RequestReasoningDefault.Apply(input, "high", responses: true));
    }

    [Fact]
    public void Responses_summary_without_effort_is_preserved()
    {
        const string input = """{"reasoning":{"summary":"auto"}}""";
        using var body = JsonDocument.Parse(RequestReasoningDefault.Apply(input, "high", responses: true));
        var reasoning = body.RootElement.GetProperty("reasoning");
        Assert.Equal("auto", reasoning.GetProperty("summary").GetString());
        Assert.Equal("high", reasoning.GetProperty("effort").GetString());
        Assert.False(body.RootElement.TryGetProperty("reasoning_effort", out _));
    }
}
