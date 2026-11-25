using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

public static class BuiltInProviderCatalog
{
    public const string AntigravityAcpProviderId = "provider-builtin-antigravity-acp";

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
            new("provider-builtin-opencode-zen", "OpenCode Zen", "https://opencode.ai/zen/v1", protectedPlaceholderKey, false, sortOrder, 4, 10, ProviderKind.OpenCodeZenApiKey),
            new("provider-builtin-opencode-go", "OpenCode Go", OpenCodeProviderEndpoints.GoBaseUrl, protectedPlaceholderKey, false, sortOrder + 1, 4, 10, ProviderKind.OpenCodeGoApiKey),
            new("provider-builtin-sensenova-responses", "商汤日日新", "https://token.sensenova.cn/v1", protectedPlaceholderKey, false, sortOrder + 2, 4, null, ProviderKind.SenseNovaResponsesApiKey, Protocol: UpstreamProtocol.Responses),
            new("provider-builtin-commandcode", "CommandCode", "https://api.commandcode.ai/provider/v1", protectedPlaceholderKey, false, sortOrder + 3, 4, null, ProviderKind.CommandCodeApiKey),
            new("provider-builtin-codex-oauth", "OpenAI OAuth", string.Empty, string.Empty, true, sortOrder + 4, 4, null, ProviderKind.CodexOAuth, Protocol: UpstreamProtocol.Responses),
            new("provider-builtin-antigravity-oauth", "Google OAuth", string.Empty, string.Empty, true, sortOrder + 5, 4, null, ProviderKind.AntigravityOAuth),
            new("provider-builtin-workbuddy-oauth", "WorkBuddy", "https://copilot.tencent.com", string.Empty, true, sortOrder + 6, 4, null, ProviderKind.WorkBuddyOAuth),
            new(AntigravityAcpProviderId, "Antigravity ACP", string.Empty, string.Empty, true, sortOrder + 7, 2, null, ProviderKind.AcpAgent)
        ];
    }
}
