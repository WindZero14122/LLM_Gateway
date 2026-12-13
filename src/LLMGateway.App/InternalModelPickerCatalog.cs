using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;

namespace LLMGateway.App;

internal static class InternalModelPickerCatalog
{
    // Match GatewayRuntimeConfiguration: native media has a separate execution path,
    // and the empty System One placeholder isn't a valid Provider endpoint yet.
    public static bool Includes(StoredProvider provider)
        => !RacePoolPickerCatalog.IsRetiredSenseNovaBuiltIn(provider.Id) &&
           !BailianMediaProvider.IsNativeMedia(provider.Kind) &&
           !(provider.Kind == ProviderKind.OpenAiCompatibleApiKey &&
             provider.Protocol == UpstreamProtocol.SystemOne && string.IsNullOrWhiteSpace(provider.BaseUrl));

    public static bool CanSelectForVision(ExposedModel exposed, GatewayCatalog catalog)
    {
        if (!exposed.IsEnabled) return false;
        if (exposed.DirectMapping is { IsEnabled: true } mapping)
            return Eligible(mapping.ProviderModelId, manual: true, allowUnknown: false);

        return exposed.RaceConfig is { EnableInternalReuse: true } race &&
               race.Members.Any(member => member.IsEnabled &&
                   Eligible(member.ProviderModelId, manual: false, allowUnknown: race.AllowUnknownCapabilities));

        bool Eligible(string modelId, bool manual, bool allowUnknown)
        {
            if (catalog.FindById(modelId) is not { IsEnabled: true } model ||
                catalog.FindProviderById(model.ProviderId) is not { IsEnabled: true } provider ||
                provider.Kind == ProviderKind.AcpAgent || BailianMediaProvider.IsNativeMedia(provider.Kind) ||
                BailianSystemOneProtocol.IsRoute(provider, model) ||
                !model.ModelTypes.Contains(ModelType.TextGeneration))
                return false;

            // The editor defaults an untested image switch to On. Manual describe_image
            // accepts this; race members must still satisfy their own pool's policy.
            return manual
                ? ModelCapabilityEditorDefaults.IsEnabled(Capability.Vision, model.Capabilities.GetState(Capability.Vision))
                : model.Capabilities.IsCompatibleWith(Capability.Vision, allowUnknown);
        }
    }
}
