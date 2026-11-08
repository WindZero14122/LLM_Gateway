namespace LLMGateway.Core.Sync;

public static class SyncDocumentValidator
{
    public static void ValidateConfiguration(PortableConfigurationGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var providerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in graph.Providers)
        {
            if (string.IsNullOrWhiteSpace(p.Id)) throw new ArgumentException("Provider ID cannot be empty.");
            if (!providerIds.Add(p.Id)) throw new ArgumentException($"Duplicate provider ID: {p.Id}");
        }

        var modelIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in graph.ProviderModels)
        {
            if (string.IsNullOrWhiteSpace(m.Id)) throw new ArgumentException("ProviderModel ID cannot be empty.");
            if (!modelIds.Add(m.Id)) throw new ArgumentException($"Duplicate provider model ID: {m.Id}");
            if (!providerIds.Contains(m.ProviderId)) throw new ArgumentException($"ProviderModel {m.Id} references unknown provider {m.ProviderId}");
        }

        foreach (var pool in graph.RacePools)
        {
            foreach (var member in pool.Members)
            {
                if (!modelIds.Contains(member.ProviderModelId))
                {
                    throw new ArgumentException($"RacePool {pool.Id} member {member.Id} references unknown provider model {member.ProviderModelId}");
                }
            }
        }
    }

    public static void ValidateInspiration(PortableInspiration item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (string.IsNullOrWhiteSpace(item.Id)) throw new ArgumentException("Inspiration ID cannot be empty.");
        if (item.Attachments.Count > 4) throw new ArgumentException("Inspiration cannot have more than 4 attachments.");
    }
}
