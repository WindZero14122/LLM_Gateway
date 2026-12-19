using System.Security.Cryptography;
using LLMGateway.Core;
using LLMGateway.Server.BailianSpecial;
using LLMGateway.Server.Media;

namespace LLMGateway.Server;

public sealed record SpecialApiGrantCandidate(SpecialApiModelGrant Grant, string Label);

/// <summary>Locally configured candidates only; execution revalidates grant and dispatch state.</summary>
public static class SpecialApiGrantCatalog
{
    public static SpecialApiGrantCandidate[] List(GatewayRuntimeConfiguration runtime, string localKeyId)
    {
        var snapshot = runtime.CurrentSnapshot;
        if (!SpecialApiModelGrants.IsCanonicalId(localKeyId) ||
            !snapshot.LocalApiKeys.Any(key => key.Enabled && string.Equals(key.Id, localKeyId, StringComparison.Ordinal)))
            return [];

        var result = new List<SpecialApiGrantCandidate>();
        foreach (var exposed in snapshot.Catalog.ExposedModels)
        {
            if (!exposed.IsEnabled || exposed.DirectMapping is not { IsEnabled: true } mapping ||
                snapshot.Catalog.FindById(mapping.ProviderModelId) is not { IsEnabled: true } model ||
                snapshot.Catalog.FindProviderById(model.ProviderId) is not { IsEnabled: true } provider) continue;

            foreach (var (operation, type, label) in new[] {
                (SpecialApiModelGrants.Embeddings, ModelType.Embedding, "文本向量"),
                (SpecialApiModelGrants.Rerank, ModelType.Rerank, "重排")
            })
            {
                var grant = new SpecialApiModelGrant(localKeyId, exposed.PublicModelId, provider.Id, model.Id, operation);
                if (BailianSpecialTextService.MatchesConfiguredGrant(runtime, snapshot, grant, type))
                    result.Add(new(grant, exposed.PublicModelId + " · " + label + " · " + provider.Name));
            }
        }

        foreach (var provider in snapshot.Providers.Values)
        {
            foreach (var native in BailianNativeModelCatalog.Models)
            {
                var operation = native.ModelType switch
                {
                    ModelType.SpeechRecognition => SpecialApiModelGrants.Transcriptions,
                    ModelType.SpeechSynthesis => SpecialApiModelGrants.Speech,
                    ModelType.ImageGeneration => SpecialApiModelGrants.Images,
                    ModelType.VideoGeneration => SpecialApiModelGrants.Videos,
                    _ => null
                };
                var modelId = native.GetProviderModelId(provider.Id);
                if (operation is null ||
                    !BailianNativeModelResolver.TryResolve(snapshot, provider, native, modelId, out var model) ||
                    model is null || !string.Equals(model.Id, modelId, StringComparison.Ordinal) ||
                    !HasUsableNativeCredential(runtime, provider.Id, provider.Kind)) continue;
                var grant = new SpecialApiModelGrant(localKeyId, native.UpstreamModelId, provider.Id, model.Id, operation);
                result.Add(new(grant, native.UpstreamModelId + " · 百炼原协议 · " + provider.Name));
            }
        }

        return result.Where(row => SpecialApiModelGrants.IsCanonicalId(row.Grant.PublicModelId) &&
            SpecialApiModelGrants.IsCanonicalId(row.Grant.ProviderId) && SpecialApiModelGrants.IsCanonicalId(row.Grant.ProviderModelId))
            .OrderBy(row => row.Label, StringComparer.CurrentCulture).ToArray();
    }

    private static bool HasUsableNativeCredential(GatewayRuntimeConfiguration runtime, string providerId, ProviderKind kind)
    {
        try
        {
            var credential = runtime.SelectProviderCredential(providerId);
            return BailianMediaProvider.HasFixedEndpoint(kind, credential.EndpointBinding) &&
                   BailianMediaProvider.AcceptsApiKey(kind, credential.ApiKey);
        }
        catch (Exception exception) when (exception is CryptographicException or ProviderCredentialUnavailableException or FormatException or ArgumentException)
        {
            return false;
        }
    }
}
