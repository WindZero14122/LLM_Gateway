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

    public const string VoiceInputModelSettingKey = "Inspiration.VoiceInputModel";

    public static bool CanSelectForSpeechRecognition(ExposedModel exposed, GatewayCatalog catalog)
    {
        if (!exposed.IsEnabled || exposed.DirectMapping is not { IsEnabled: true } mapping)
            return false;

        if (catalog.FindById(mapping.ProviderModelId) is not { IsEnabled: true } model ||
            catalog.FindProviderById(model.ProviderId) is not { IsEnabled: true } provider ||
            provider.Kind == ProviderKind.AcpAgent ||
            BailianMediaProvider.IsNativeMedia(provider.Kind) ||
            BailianSystemOneProtocol.IsRoute(provider, model))
            return false;

        return model.PrimaryModelType == ModelType.SpeechRecognition ||
               model.ModelTypes.Contains(ModelType.SpeechRecognition);
    }

    public static IReadOnlyList<AsrModelOption> ListSpeechRecognitionOptions(StoredGatewaySnapshot snapshot, GatewayCatalog catalog)
    {
        var options = new List<AsrModelOption>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var exposed in catalog.GetInternalModels())
        {
            if (!CanSelectForSpeechRecognition(exposed, catalog))
                continue;
            if (seen.Add(exposed.PublicModelId))
                options.Add(new AsrModelOption(exposed.PublicModelId, exposed.PublicModelId));
        }

        var nativeMediaProviders = snapshot.Providers
            .Where(static provider => provider.Enabled &&
                                      !RacePoolPickerCatalog.IsRetiredSenseNovaBuiltIn(provider.Id) &&
                                      BailianMediaProvider.IsNativeMedia(provider.Kind))
            .ToDictionary(static provider => provider.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var model in snapshot.ProviderModels)
        {
            if (!model.Enabled || model.CustomConnectionJson is not null)
                continue;
            if (!nativeMediaProviders.TryGetValue(model.ProviderId, out var provider))
                continue;
            if (model.PrimaryModelType != ModelType.SpeechRecognition &&
                !GatewayConfigurationJson.DeserializeModelTypes(model.ModelTypesJson).Contains(ModelType.SpeechRecognition))
                continue;

            var label = string.IsNullOrWhiteSpace(model.DisplayName) ? model.UpstreamModelId : model.DisplayName;
            var displayText = string.IsNullOrWhiteSpace(provider.Name) ? label : $"{label} · {provider.Name}";
            if (seen.Add(model.Id))
                options.Add(new AsrModelOption(model.Id, displayText));
        }

        return options
            .OrderBy(static option => option.DisplayText, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}

internal sealed record AsrModelOption(string SettingValue, string DisplayText, bool IsAvailable = true)
{
    public override string ToString() => DisplayText;
}
