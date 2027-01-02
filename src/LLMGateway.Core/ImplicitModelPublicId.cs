namespace LLMGateway.Core;

/// <summary>Allocates the friendly public ID shared by the gateway catalog and its editor preview.</summary>
public static class ImplicitModelPublicId
{
    public static string Allocate(
        ISet<string> usedIds, string providerId, string providerName, string modelId, string modelDisplayName) =>
        Allocate(usedIds, providerId, providerName, modelId, modelDisplayName, applySmartFormatting: false);

    public static string Allocate(
        ISet<string> usedIds,
        string providerId,
        string providerName,
        string modelId,
        string modelDisplayName,
        bool applySmartFormatting)
    {
        if (applySmartFormatting)
        {
            modelDisplayName = ModelNameFormatter.Format(modelDisplayName) ?? modelDisplayName;
        }

        var baseId = $"{providerName}/{modelDisplayName}";
        if (usedIds.Add(baseId))
        {
            return baseId;
        }

        // Database IDs keep the suffix stable even when duplicate display names are present.
        var id = $"{baseId} [{providerId}/{modelId}]";
        var suffix = 2;
        while (!usedIds.Add(id))
        {
            id = $"{baseId} [{providerId}/{modelId}-{suffix++}]";
        }

        return id;
    }
}
