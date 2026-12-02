using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

public static class BuiltInProviderCatalog
{
    public const string AntigravityAcpProviderId = "provider-builtin-antigravity-acp";
    public const string BailianProviderId = "provider-builtin-bailian";
    public const string BailianProfilePrefix = "profile-builtin-bailian:";

    public static bool IsBailianEntry(StoredProvider provider)
        => string.Equals(provider.Id, BailianProviderId, StringComparison.OrdinalIgnoreCase);

    public static bool IsBailianSystemOneWorkspace(StoredProvider provider)
        => provider.Protocol == UpstreamProtocol.SystemOne &&
           (provider.Id.StartsWith(BailianProfilePrefix, StringComparison.OrdinalIgnoreCase) ||
            BailianSystemOneProtocol.IsEndpoint(provider.BaseUrl));

    public static IReadOnlyList<StoredProvider> GetBailianSystemOneWorkspaces(IEnumerable<StoredProvider> persistedProviders)
        => persistedProviders.Where(IsBailianSystemOneWorkspace).ToArray();

    public static bool IsBuiltIn(StoredProvider provider)
        => provider.Kind is ProviderKind.OpenCodeZenApiKey or ProviderKind.OpenCodeGoApiKey
            or ProviderKind.SenseNovaApiKey or ProviderKind.SenseNovaLegacyApiKey
            or ProviderKind.SenseNovaResponsesApiKey or ProviderKind.CommandCodeApiKey
            or ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth or ProviderKind.WorkBuddyOAuth
           || string.Equals(provider.Id, AntigravityAcpProviderId, StringComparison.OrdinalIgnoreCase)
           || IsBailianEntry(provider);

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
                && (IsBailianEntry(provider) || provider.Kind == ProviderKind.AcpAgent || !persistedKinds.Contains(provider.Kind)))
            .ToArray();
    }

    public static IReadOnlyList<StoredProvider> CreatePlaceholders(int sortOrder, string protectedPlaceholderKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedPlaceholderKey);
        return
        [
            new("provider-builtin-opencode-zen", "OpenCode Zen", "https://opencode.ai/zen/v1", protectedPlaceholderKey, false, sortOrder, 20, 30, ProviderKind.OpenCodeZenApiKey),
            new("provider-builtin-opencode-go", "OpenCode Go", OpenCodeProviderEndpoints.GoBaseUrl, protectedPlaceholderKey, false, sortOrder + 1, 20, 30, ProviderKind.OpenCodeGoApiKey),
            new("provider-builtin-sensenova-responses", "商汤日日新", "https://token.sensenova.cn/v1", protectedPlaceholderKey, false, sortOrder + 2, 20, 30, ProviderKind.SenseNovaResponsesApiKey, Protocol: UpstreamProtocol.Responses),
            new("provider-builtin-commandcode", "CommandCode", "https://api.commandcode.ai/provider/v1", protectedPlaceholderKey, false, sortOrder + 3, 20, 30, ProviderKind.CommandCodeApiKey),
            new("provider-builtin-codex-oauth", "OpenAI OAuth", string.Empty, string.Empty, true, sortOrder + 4, 20, 30, ProviderKind.CodexOAuth, Protocol: UpstreamProtocol.Responses),
            new("provider-builtin-antigravity-oauth", "Google OAuth", string.Empty, string.Empty, true, sortOrder + 5, 20, 30, ProviderKind.AntigravityOAuth),
            new("provider-builtin-workbuddy-oauth", "WorkBuddy", "https://copilot.tencent.com", string.Empty, true, sortOrder + 6, 20, 30, ProviderKind.WorkBuddyOAuth),
            new(AntigravityAcpProviderId, "Antigravity ACP", string.Empty, string.Empty, true, sortOrder + 7, 20, 30, ProviderKind.AcpAgent),
            new(BailianProviderId, "阿里云百炼", string.Empty, string.Empty, true, sortOrder + 8, 20, 30, ProviderKind.OpenAiCompatibleApiKey)
        ];
    }
}
