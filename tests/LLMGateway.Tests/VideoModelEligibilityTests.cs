using LLMGateway.Core;
using LLMGateway.Core.Video;

namespace LLMGateway.Tests;

public sealed class VideoModelEligibilityTests
{
    [Theory]
    [InlineData(ProviderKind.AntigravityOAuth, "gemini-3.8-flash", true)]
    [InlineData(ProviderKind.AntigravityOAuth, "claude-sonnet-4-6", false)]
    [InlineData(ProviderKind.CodexOAuth, "gpt-model", false)]
    [InlineData(ProviderKind.OpenAiCompatibleApiKey, "qwen3.8-omni-flash", true)]
    public void Eligible_model_families_match_supported_execution_paths(ProviderKind kind, string modelId, bool expected)
    {
        var provider = new Provider("p", "Provider", kind == ProviderKind.OpenAiCompatibleApiKey ? "https://example.invalid/v1" : "", kind);
        var model = new ProviderModel("m", "p", modelId);
        Assert.Equal(expected, VideoModelEligibility.Supports(provider, model, modelId));
    }

    [Theory]
    [InlineData(UpstreamProtocol.ChatCompletions, null, true)]
    [InlineData(UpstreamProtocol.Responses, null, false)]
    [InlineData(UpstreamProtocol.AnthropicMessages, null, false)]
    [InlineData(UpstreamProtocol.Responses, UpstreamProtocol.ChatCompletions, true)]
    [InlineData(UpstreamProtocol.ChatCompletions, UpstreamProtocol.Responses, false)]
    public void Model_protocol_override_takes_precedence(UpstreamProtocol providerProtocol, UpstreamProtocol? modelProtocol, bool expected)
    {
        var provider = new Provider("p", "Provider", "https://example.invalid/v1", protocol: providerProtocol);
        var model = new ProviderModel("m", "p", "video-model", protocolOverride: modelProtocol);
        Assert.Equal(expected, VideoModelEligibility.Supports(provider, model, model.ModelId));
    }

    [Fact]
    public void Disabled_unsupported_and_wrong_owner_models_are_rejected()
    {
        var provider = new Provider("p", "Provider", "https://example.invalid/v1");
        var unsupported = new ProviderModel("m", "p", "video-model", new CapabilityProfile(new Dictionary<Capability, CapabilityState> { [Capability.Video] = CapabilityState.Unsupported }));
        Assert.False(VideoModelEligibility.Supports(provider, unsupported, unsupported.ModelId));
        Assert.False(VideoModelEligibility.Supports(new Provider("p", "Provider", "https://example.invalid/v1", isEnabled: false), new ProviderModel("m", "p", "model"), "model"));
        Assert.False(VideoModelEligibility.Supports(provider, new ProviderModel("m", "p", "model", isEnabled: false), "model"));
        Assert.False(VideoModelEligibility.Supports(provider, new ProviderModel("m", "other", "model"), "model"));
    }

    [Fact]
    public void Provider_profile_options_do_not_cross_protocol_families()
    {
        var gemini = new Provider("g", "Gemini", "", ProviderKind.AntigravityOAuth);
        var api = new Provider("a", "API", "https://example.invalid/v1");
        Assert.True(VideoModelEligibility.SupportsProfile(gemini, VideoTransportProfile.Automatic));
        Assert.True(VideoModelEligibility.SupportsProfile(gemini, VideoTransportProfile.GeminiInline));
        Assert.False(VideoModelEligibility.SupportsProfile(gemini, VideoTransportProfile.QwenOmni));
        Assert.False(VideoModelEligibility.SupportsProfile(gemini, VideoTransportProfile.Generic));
        Assert.True(VideoModelEligibility.SupportsProfile(api, VideoTransportProfile.QwenOmni));
        Assert.True(VideoModelEligibility.SupportsProfile(api, VideoTransportProfile.Generic));
        Assert.False(VideoModelEligibility.SupportsProfile(api, VideoTransportProfile.GeminiInline));
    }
}
