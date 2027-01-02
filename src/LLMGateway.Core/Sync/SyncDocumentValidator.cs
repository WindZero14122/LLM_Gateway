namespace LLMGateway.Core.Sync;

using System.Text.Json;
using LLMGateway.Core.Inspirations;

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
            ValidateEndpointWithoutEmbeddedSecret(p.BaseUrl, $"provider/{p.Id}");
        }

        var modelIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in graph.ProviderModels)
        {
            if (string.IsNullOrWhiteSpace(m.Id)) throw new ArgumentException("ProviderModel ID cannot be empty.");
            if (!modelIds.Add(m.Id)) throw new ArgumentException($"Duplicate provider model ID: {m.Id}");
            if (!providerIds.Contains(m.ProviderId)) throw new ArgumentException($"ProviderModel {m.Id} references unknown provider {m.ProviderId}");
            if (m.Protocol is { } protocol && !Enum.IsDefined(protocol))
                throw new ArgumentException($"ProviderModel {m.Id} has an unknown upstream protocol.");
            if (m.PrimaryModelType is { } primary && !Enum.IsDefined(primary))
                throw new ArgumentException($"ProviderModel {m.Id} has an unknown primary model type.");
            if (m.DefaultParametersJson is not null && !VendorProtocolDefaultParameters.TryReadRaw(m.DefaultParametersJson, out _))
                throw new ArgumentException($"ProviderModel {m.Id} has invalid default parameters.");
            if (!string.IsNullOrWhiteSpace(m.ModelTypesJson))
            {
                try
                {
                    var types = JsonSerializer.Deserialize<string[]>(m.ModelTypesJson);
                    if (types is null || types.Any(name => !Enum.TryParse<ModelType>(name, ignoreCase: true, out _)))
                        throw new ArgumentException($"ProviderModel {m.Id} has invalid model types.");
                }
                catch (JsonException exception)
                {
                    throw new ArgumentException($"ProviderModel {m.Id} has invalid model types.", exception);
                }
            }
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

        foreach (var provider in graph.SearchProviders)
        {
            ValidateEndpointWithoutEmbeddedSecret(provider.EndpointUrl, $"search-provider/{provider.Id}");
            ValidateSearchCustomConfig(provider.Id, provider.CustomJsonConfig);
        }
    }

    public static void ValidateInspiration(PortableInspiration item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (string.IsNullOrWhiteSpace(item.Id)) throw new ArgumentException("Inspiration ID cannot be empty.");
        if (item.Id.Any(static ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')))
            throw new ArgumentException("Inspiration ID contains an invalid path character.");
        if (item.Attachments.Count > 4) throw new ArgumentException("Inspiration cannot have more than 4 attachments.");
        if (item.Attachments.Sum(static attachment => attachment.Length) > 20L * 1024 * 1024)
            throw new ArgumentException("Inspiration attachments exceed the allowed total size.");
        foreach (var attachment in item.Attachments)
        {
            if (string.IsNullOrWhiteSpace(attachment.Id) || string.IsNullOrWhiteSpace(attachment.FileName))
                throw new ArgumentException("Inspiration attachment identity cannot be empty.");
            if (attachment.Id.Any(static ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')))
                throw new ArgumentException("Inspiration attachment ID contains an invalid path character.");
            if (attachment.Length is <= 0 or > 8L * 1024 * 1024)
                throw new ArgumentException("Inspiration attachment length is outside allowed bounds.");
            if (attachment.ObjectRefSha256.Length != 64 || attachment.ObjectRefSha256.Any(static ch => !Uri.IsHexDigit(ch)))
                throw new ArgumentException("Inspiration attachment object hash is invalid.");
        }
    }

    public static void ValidateAttachmentBytes(PortableInspirationAttachment attachment, ReadOnlySpan<byte> bytes)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        if (bytes.Length != attachment.Length) throw new InvalidDataException("Attachment byte length does not match its metadata.");
        var valid = attachment.MediaType.ToLowerInvariant() switch
        {
            "image/png" => bytes.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }),
            "image/jpeg" => bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF,
            "image/webp" => bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8),
            "image/gif" => bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8),
            _ => false
        };
        if (!valid) throw new InvalidDataException("Attachment bytes do not match the declared image media type.");
    }

    public static void ValidateSnapshot(
        PortableConfigurationGraph? configurationGraph,
        IReadOnlyList<PortableProject> projects,
        IReadOnlyList<PortableInspiration> inspirations,
        IReadOnlyList<PortableSetting> settings,
        IReadOnlyList<PortableSecret> secrets)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(inspirations);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(secrets);
        if (configurationGraph is { } config) ValidateConfiguration(config);
        ValidateUnique(projects, static item => item.Id, "project");
        ValidateUnique(inspirations, static item => item.Id, "inspiration");
        ValidateUnique(settings, static item => item.Key, "setting");
        ValidateUnique(secrets, static item => item.Key, "secret");
        foreach (var inspiration in inspirations) ValidateInspiration(inspiration);
        foreach (var setting in settings) ValidateSetting(setting);
    }

    private static void ValidateUnique<T>(IReadOnlyList<T> items, Func<T, string> keySelector, string kind)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var key = keySelector(item);
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException($"{kind} key cannot be empty.");
            if (!keys.Add(key)) throw new ArgumentException($"Duplicate {kind} key: {key}");
        }
    }

    private static void ValidateEndpointWithoutEmbeddedSecret(string endpoint, string unit)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)) return;
        if (!string.IsNullOrEmpty(uri.UserInfo) || HasSensitiveQuery(uri.Query))
        {
            throw new ArgumentException($"{unit} endpoint contains embedded credentials; configure the key in the protected key field.");
        }
    }

    private static bool HasSensitiveQuery(string query)
    {
        foreach (var component in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = Uri.UnescapeDataString(component.Split('=', 2)[0]).Replace('-', '_').ToLowerInvariant();
            if (name.Contains("api_key", StringComparison.Ordinal) || name.Contains("apikey", StringComparison.Ordinal) ||
                name.Contains("token", StringComparison.Ordinal) || name.Contains("secret", StringComparison.Ordinal) ||
                name.Contains("password", StringComparison.Ordinal) || name.Contains("authorization", StringComparison.Ordinal) ||
                name.Contains("credential", StringComparison.Ordinal) || name.Contains("bearer", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static void ValidateSearchCustomConfig(string providerId, string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return;
        try
        {
            using var document = JsonDocument.Parse(json);
            ValidateSearchCustomCredentialProperties(document.RootElement, providerId);
        }
        catch (JsonException)
        {
            // Preserve the provider's existing malformed-JSON handling; it has no parseable secret header to sync.
        }
    }

    private static void ValidateSearchCustomCredentialProperties(JsonElement element, string providerId)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (IsSensitiveCredentialName(property.Name) && !IsApiKeyPlaceholder(property.Value))
                {
                    throw new ArgumentException($"search-provider/{providerId} custom configuration contains an embedded credential; store it in the protected key field or use {{apiKey}}.");
                }
                ValidateSearchCustomCredentialProperties(property.Value, providerId);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var value in element.EnumerateArray())
                ValidateSearchCustomCredentialProperties(value, providerId);
        }
    }

    private static bool IsSensitiveCredentialName(string name)
    {
        var normalized = name.Replace('-', '_').ToLowerInvariant();
        return normalized.Equals("key", StringComparison.Ordinal) || normalized.EndsWith("_key", StringComparison.Ordinal) ||
               normalized.Contains("apikey", StringComparison.Ordinal) || normalized.Equals("token", StringComparison.Ordinal) ||
               normalized.EndsWith("_token", StringComparison.Ordinal) ||
               normalized.Contains("secret", StringComparison.Ordinal) || normalized.Contains("password", StringComparison.Ordinal) ||
               normalized.Contains("authorization", StringComparison.Ordinal) || normalized.Contains("credential", StringComparison.Ordinal) ||
               normalized.Contains("bearer", StringComparison.Ordinal);
    }

    private static bool IsApiKeyPlaceholder(JsonElement value)
        => value.ValueKind == JsonValueKind.Null ||
           (value.ValueKind == JsonValueKind.String &&
            (string.IsNullOrWhiteSpace(value.GetString()) || value.GetString()!.Contains("{apiKey}", StringComparison.OrdinalIgnoreCase)));

    private static void ValidateSetting(PortableSetting setting)
    {
        if (setting.IsDeleted || !string.Equals(setting.Key, InspirationPriorityDecisionSettings.SettingKey, StringComparison.Ordinal)) return;
        if (string.IsNullOrWhiteSpace(setting.Value)) return;

        try
        {
            using var document = JsonDocument.Parse(setting.Value);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new ArgumentException("Priority decision settings must be a JSON object.");
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name.Equals(nameof(InspirationPriorityDecisionSettings.OpenAiApiKeyProtected), StringComparison.OrdinalIgnoreCase) ||
                    property.Name.Equals(nameof(InspirationPriorityDecisionSettings.TypeSafeApiKeyProtected), StringComparison.OrdinalIgnoreCase))
                {
                    if (property.Value.ValueKind is not JsonValueKind.Null &&
                        (property.Value.ValueKind != JsonValueKind.String || !string.IsNullOrWhiteSpace(property.Value.GetString())))
                    {
                        throw new ArgumentException("Priority decision API keys must be stored in the encrypted sync secret section.");
                    }
                }
            }
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("Priority decision settings contain invalid JSON.", exception);
        }
    }
}
