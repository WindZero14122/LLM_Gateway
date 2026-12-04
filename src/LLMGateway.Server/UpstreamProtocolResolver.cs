using LLMGateway.Core;

namespace LLMGateway.Server;

/// <summary>Resolves the effective upstream protocol for a provider/model pair.</summary>
internal static class UpstreamProtocolResolver
{
    public static UpstreamProtocol Resolve(Provider provider, ProviderModel providerModel)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(providerModel);

        return provider.Kind switch
        {
            ProviderKind.AcpAgent => UpstreamProtocol.ChatCompletions,
            ProviderKind.SenseNovaLegacyApiKey => UpstreamProtocol.ChatCompletions,
            ProviderKind.SenseNovaResponsesApiKey => UpstreamProtocol.Responses,
            _ => providerModel.ProtocolOverride ?? provider.Protocol
        };
    }
}
