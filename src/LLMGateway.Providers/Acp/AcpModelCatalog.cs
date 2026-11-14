using System.Text.Json;

namespace LLMGateway.Providers.Acp;

/// <summary>Models advertised by ACP session/new. Discovery never starts a prompt.</summary>
public sealed record AcpModelCatalogEntry(string ModelId, string? DisplayName);

public static class AcpModelCatalog
{
    public static IReadOnlyList<AcpModelCatalogEntry> Parse(JsonElement session)
    {
        if (session.ValueKind != JsonValueKind.Object)
        {
            throw new AcpProtocolException("acp_catalog_invalid", "The ACP session model catalog is invalid.");
        }

        var models = new List<AcpModelCatalogEntry>();
        if (session.TryGetProperty("models", out var modelState) &&
            modelState.ValueKind == JsonValueKind.Object &&
            modelState.TryGetProperty("availableModels", out var available) &&
            available.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in available.EnumerateArray())
            {
                Add(models, item, "modelId", "name");
            }
        }

        if (session.TryGetProperty("configOptions", out var configs) && configs.ValueKind == JsonValueKind.Array)
        {
            foreach (var option in configs.EnumerateArray())
            {
                if (option.ValueKind != JsonValueKind.Object ||
                    !option.TryGetProperty("category", out var category) ||
                    category.ValueKind != JsonValueKind.String ||
                    category.GetString() != "model" ||
                    !option.TryGetProperty("options", out var choices) ||
                    choices.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var choice in choices.EnumerateArray())
                {
                    Add(models, choice, "value", "name");
                }
            }
        }

        return models
            .GroupBy(static model => model.ModelId, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .ToArray();
    }

    private static void Add(List<AcpModelCatalogEntry> models, JsonElement item, string idProperty, string nameProperty)
    {
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty(idProperty, out var idValue) ||
            idValue.ValueKind != JsonValueKind.String)
        {
            return;
        }

        var id = idValue.GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(id) || id.Length > 512 || id.Contains('\0'))
        {
            return;
        }

        string? name = null;
        if (item.TryGetProperty(nameProperty, out var nameValue) && nameValue.ValueKind == JsonValueKind.String)
        {
            name = nameValue.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 512 || name.Contains('\0'))
            {
                name = null;
            }
        }

        models.Add(new AcpModelCatalogEntry(id, name));
    }
}
