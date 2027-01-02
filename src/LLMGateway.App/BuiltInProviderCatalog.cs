using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

public static class BuiltInProviderCatalog
{
    public const string AntigravityAcpProviderId = "provider-builtin-antigravity-acp";

    // Presets used only by the Add Provider picker, not rows from the saved catalog.
    public static IReadOnlyList<ProviderAddTemplate> AddTemplates { get; } =
        Array.AsReadOnly<ProviderAddTemplate>(
        [
            new("OpenCode Zen", ProviderKind.OpenCodeZenApiKey, "https://opencode.ai/zen/v1", UpstreamProtocol.ChatCompletions, RequiresApiKey: true),
            new("OpenCode Go", ProviderKind.OpenCodeGoApiKey, OpenCodeProviderEndpoints.GoBaseUrl, UpstreamProtocol.ChatCompletions, RequiresApiKey: true),
            new("商汤日日新", ProviderKind.SenseNovaResponsesApiKey, "https://token.sensenova.cn/v1", UpstreamProtocol.Responses, RequiresApiKey: true),
            new("CommandCode", ProviderKind.CommandCodeApiKey, "https://api.commandcode.ai/provider/v1", UpstreamProtocol.ChatCompletions, RequiresApiKey: true),
            new("OpenAI OAuth", ProviderKind.CodexOAuth, string.Empty, UpstreamProtocol.Responses, RequiresApiKey: false),
            new("Google OAuth", ProviderKind.AntigravityOAuth, string.Empty, UpstreamProtocol.ChatCompletions, RequiresApiKey: false),
            new("WorkBuddy", ProviderKind.WorkBuddyOAuth, "https://copilot.tencent.com", UpstreamProtocol.ChatCompletions, RequiresApiKey: false),
            new("Antigravity ACP", ProviderKind.AcpAgent, string.Empty, UpstreamProtocol.ChatCompletions, RequiresApiKey: false, IsAntigravityAcp: true)
        ]);

    public static bool IsBuiltIn(StoredProvider provider)
        => provider.Kind is ProviderKind.OpenCodeZenApiKey or ProviderKind.OpenCodeGoApiKey
            or ProviderKind.SenseNovaApiKey or ProviderKind.SenseNovaLegacyApiKey
            or ProviderKind.SenseNovaResponsesApiKey or ProviderKind.CommandCodeApiKey
            or ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth or ProviderKind.WorkBuddyOAuth
           || string.Equals(provider.Id, AntigravityAcpProviderId, StringComparison.OrdinalIgnoreCase);

    public static string ResolveDisplayName(StoredProvider provider, bool isPersisted)
    {
        if (isPersisted)
        {
            return provider.Name;
        }

        return provider.Kind switch
        {
            ProviderKind.CodexOAuth => "OpenAI OAuth",
            ProviderKind.AntigravityOAuth => "Google OAuth",
            ProviderKind.WorkBuddyOAuth => "WorkBuddy",
            _ => provider.Name
        };
    }

    public static IReadOnlyList<StoredProvider> CreateMissingPlaceholders(
        IReadOnlyCollection<StoredProvider> persistedProviders,
        int sortOrder,
        string protectedPlaceholderKey)
    {
        var persistedIds = persistedProviders
            .Select(static provider => provider.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var persistedKinds = persistedProviders
            .Select(static provider => provider.Kind)
            .ToHashSet();

        return CreatePlaceholders(sortOrder, protectedPlaceholderKey)
            .Where(provider => !persistedIds.Contains(provider.Id)
                && (provider.Kind == ProviderKind.AcpAgent || !persistedKinds.Contains(provider.Kind)))
            .ToArray();
    }

    public static IReadOnlyList<StoredProvider> CreatePlaceholders(int sortOrder, string protectedPlaceholderKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedPlaceholderKey);
        return
        [
            new("provider-builtin-opencode-zen", "OpenCode Zen", "https://opencode.ai/zen/v1", protectedPlaceholderKey, false, sortOrder, 20, 30, ProviderKind.OpenCodeZenApiKey),
            new("provider-builtin-opencode-go", "OpenCode Go", OpenCodeProviderEndpoints.GoBaseUrl, protectedPlaceholderKey, false, sortOrder + 1, 20, 30, ProviderKind.OpenCodeGoApiKey),
            new("provider-builtin-sensenova-responses", "商汤日日新", "https://token.sensenova.cn/v1", protectedPlaceholderKey, false, sortOrder + 2, 20, 300, ProviderKind.SenseNovaResponsesApiKey, Protocol: UpstreamProtocol.Responses),
            new("provider-builtin-commandcode", "CommandCode", "https://api.commandcode.ai/provider/v1", protectedPlaceholderKey, false, sortOrder + 3, 20, 30, ProviderKind.CommandCodeApiKey),
            new("provider-builtin-codex-oauth", "OpenAI OAuth", string.Empty, string.Empty, true, sortOrder + 4, 20, 30, ProviderKind.CodexOAuth, Protocol: UpstreamProtocol.Responses),
            new("provider-builtin-antigravity-oauth", "Google OAuth", string.Empty, string.Empty, true, sortOrder + 5, 20, 30, ProviderKind.AntigravityOAuth),
            new("provider-builtin-workbuddy-oauth", "WorkBuddy", "https://copilot.tencent.com", string.Empty, true, sortOrder + 6, 20, 30, ProviderKind.WorkBuddyOAuth),
            new(AntigravityAcpProviderId, "Antigravity ACP", string.Empty, string.Empty, true, sortOrder + 7, 20, 30, ProviderKind.AcpAgent)
        ];
    }
}

/// <summary>An add-on-demand provider type, independent of any existing configuration.</summary>
public sealed record ProviderAddTemplate(
    string DisplayName,
    ProviderKind Kind,
    string BaseUrl,
    UpstreamProtocol Protocol,
    bool RequiresApiKey,
    bool IsAntigravityAcp = false)
{
    public bool AcceptsApiKey(string key)
        => Kind is not (ProviderKind.OpenCodeZenApiKey or ProviderKind.OpenCodeGoApiKey) || OpenCodeApiKeyFormat.IsSingleToken(key);

    /// <summary>Builds a seed only; does not persist it or create an OAuth/ACP connection.</summary>
    public StoredProvider CreateUnlinked(string generatedProviderId, int sortOrder, string protectedApiKey = "")
    {
        if (!IsAntigravityAcp)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(generatedProviderId);
            if (generatedProviderId.StartsWith("provider-builtin-", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("A new provider must use a generated ID.", nameof(generatedProviderId));
        }

        if (RequiresApiKey)
            ArgumentException.ThrowIfNullOrWhiteSpace(protectedApiKey);
        else if (!string.IsNullOrEmpty(protectedApiKey))
            throw new ArgumentException("This provider type does not accept an API key.", nameof(protectedApiKey));

        return new StoredProvider(
            IsAntigravityAcp ? BuiltInProviderCatalog.AntigravityAcpProviderId : generatedProviderId,
            DisplayName, BaseUrl, RequiresApiKey ? protectedApiKey : string.Empty, true, sortOrder,
            TimeoutSeconds: Kind == ProviderKind.SenseNovaResponsesApiKey ? 300 : 30,
            Kind: Kind, Protocol: Protocol);
    }
}
