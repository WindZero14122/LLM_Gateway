using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class CoreRoutingTests
{
    [Fact]
    public void Direct_model_resolves_only_the_explicit_mapping()
    {
        var exposed = ExposedModel.Direct(
            "coding-main",
            "Coding main",
            new DirectModelMapping("provider-model-a"));
        var registry = new TestExposedModelRegistry(exposed);
        var result = new FixedModelRouter(registry).Resolve(new RouteRequest("coding-main"));

        Assert.True(result.IsResolved);
        Assert.Equal("provider-model-a", result.ProviderModelId);
    }

    [Fact]
    public void Race_model_is_never_silently_converted_to_a_direct_route()
    {
        var race = ExposedModel.Race(
            "auto-fast-coding",
            "Auto Fast Coding",
            new RaceModelConfig(new RaceModelMember("provider-model-a")));
        var result = new FixedModelRouter(new TestExposedModelRegistry(race))
            .Resolve(new RouteRequest("auto-fast-coding"));

        Assert.False(result.IsResolved);
        Assert.Equal(RoutingFailureReason.ModelIsNotDirect, result.FailureReason);
    }

    [Fact]
    public void Race_selection_excludes_unsupported_capabilities_and_keeps_valid_members()
    {
        var config = new RaceModelConfig(new[]
        {
            new RaceModelMember("text-only", priority: 0),
            new RaceModelMember("vision", priority: 1)
        });
        var models = new[]
        {
            new ProviderModel("text-only", "provider", "text-model", CapabilityProfile.FromStates(new Dictionary<Capability, CapabilityState>
            {
                [Capability.TextGeneration] = CapabilityState.Supported,
                [Capability.Vision] = CapabilityState.Unsupported
            })),
            new ProviderModel("vision", "provider", "vision-model", CapabilityProfile.FromSupported(Capability.TextGeneration, Capability.Vision))
        };

        var result = new RaceCandidateSelector().Select(
            config,
            new CapabilityRequirements(Capability.Vision),
            models);

        var candidate = Assert.Single(result.Candidates);
        Assert.Equal("vision", candidate.ProviderModelId);
        Assert.Equal(RaceCandidateRejectionReason.UnsupportedCapability, Assert.Single(result.Rejected).Reason);
    }

    [Theory]
    [InlineData("data: {\"choices\":[{\"delta\":{\"content\":\"\"}}]}", false)]
    [InlineData("data: {\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}", true)]
    [InlineData("data: [DONE]", false)]
    [InlineData("data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"{}\"}}]}}]}", true)]
    [InlineData("data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call-a\",\"function\":{\"arguments\":\"\"}}]}}]}", false)]
    public void Meaningful_output_detector_ignores_protocol_noise(string eventData, bool expected)
    {
        var result = new MeaningfulOutputDetector().Detect(eventData, OutputFormat.ServerSentEvents).IsMeaningful;

        Assert.Equal(expected, result);
    }

    [Fact]
    public void Complete_tool_only_response_is_meaningful_without_text()
    {
        const string response = """{"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[{"id":"call-a","type":"function","function":{"name":"lookup","arguments":"{}"}}]}}]}""";
        Assert.True(new MeaningfulOutputDetector().Detect(response, OutputFormat.Json).IsMeaningful);
    }

    [Fact]
    public void Race_public_model_id_suggestion_avoids_existing_ids_case_insensitively()
    {
        var suggested = RacePoolIdRules.SuggestPublicModelId([
            "auto-fast-model",
            "auto-fast-model-2",
            "AUTO-FAST-MODEL-3"
        ]);

        Assert.Equal("auto-fast-model-4", suggested);
    }

    [Fact]
    public void Race_public_model_id_validation_allows_current_record_but_rejects_other_record()
    {
        var models = new[]
        {
            (Id: "race-1", PublicModelId: "auto-fast-model"),
            (Id: "race-2", PublicModelId: "other-race")
        };

        Assert.False(RacePoolIdRules.IsUsedByAnother("AUTO-FAST-MODEL", models, "race-1"));
        Assert.True(RacePoolIdRules.IsUsedByAnother("auto-fast-model", models, "race-2"));
    }

    private sealed class TestExposedModelRegistry(params ExposedModel[] models) : IExposedModelRegistry
    {
        private readonly IReadOnlyList<ExposedModel> _models = models;

        public IEnumerable<ExposedModel> EnabledModels => GetEnabledModels();

        public ExposedModel? FindEnabledByPublicModelId(string publicModelId)
            => _models.SingleOrDefault(model => model.IsEnabled &&
                string.Equals(model.PublicModelId, publicModelId, StringComparison.Ordinal));

        public IEnumerable<ExposedModel> GetEnabledModels() => _models.Where(model => model.IsEnabled);
    }
}
