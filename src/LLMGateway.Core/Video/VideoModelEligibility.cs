using LLMGateway.Core.Antigravity;

namespace LLMGateway.Core.Video;

/// <summary>Transport eligibility shared by settings and the first-stage analysis service.</summary>
public static class VideoModelEligibility
{
    public static bool Supports(Provider provider, ProviderModel model, string upstreamModelId)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(model);
        if (!provider.IsEnabled || !model.IsEnabled || string.IsNullOrWhiteSpace(upstreamModelId) ||
            !string.Equals(provider.Id, model.ProviderId, StringComparison.OrdinalIgnoreCase) ||
            model.Capabilities.GetState(Capability.Video) == CapabilityState.Unsupported)
            return false;
        return provider.Kind switch
        {
            ProviderKind.AntigravityOAuth => AntigravityModelFamily.FromModelId(upstreamModelId) == AntigravityModelFamily.Gemini,
            ProviderKind.OpenAiCompatibleApiKey => (model.ProtocolOverride ?? provider.Protocol) == UpstreamProtocol.ChatCompletions,
            _ => false
        };
    }

    public static bool SupportsProfile(Provider provider, VideoTransportProfile profile)
        => provider.Kind switch
        {
            ProviderKind.AntigravityOAuth => profile is VideoTransportProfile.Automatic or VideoTransportProfile.GeminiInline,
            ProviderKind.OpenAiCompatibleApiKey => profile is VideoTransportProfile.Automatic or VideoTransportProfile.QwenOmni or VideoTransportProfile.Generic,
            _ => false
        };
}
