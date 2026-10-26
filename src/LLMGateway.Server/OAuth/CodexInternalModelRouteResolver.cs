using LLMGateway.Core;
using System.Text.Json;

namespace LLMGateway.Server.OAuth;

public enum CodexInternalRouteStatus
{
    Available,
    NotAvailable,
    Ambiguous,
    AccountUnavailable,
    ClientIdentityMismatch
}

public sealed record CodexInternalModelRoute(
    ExposedModel ExposedModel,
    ProviderModel ProviderModel,
    Provider Provider,
    string AccountId);

/// <summary>Resolves allowlisted Codex feature routes without publishing them in GatewayCatalog.</summary>
public sealed class CodexInternalModelRouteResolver(IOAuthCredentialRepository credentials)
{
    private readonly IOAuthCredentialRepository _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));

    public Task<(CodexInternalRouteStatus Status, CodexInternalModelRoute? Route)> ResolveAutoReviewAsync(
        GatewayCatalog catalog,
        CodexClientToken? clientToken,
        CancellationToken cancellationToken = default)
        => ResolveAsync(catalog, clientToken, CodexInternalModels.AutoReview, cancellationToken);

    public Task<(CodexInternalRouteStatus Status, CodexInternalModelRoute? Route)> ResolveThreadTitleAsync(
        GatewayCatalog catalog,
        CodexClientToken? clientToken,
        CancellationToken cancellationToken = default)
        => ResolveAsync(catalog, clientToken, CodexInternalModels.ThreadTitle, cancellationToken);

    private async Task<(CodexInternalRouteStatus Status, CodexInternalModelRoute? Route)> ResolveAsync(
        GatewayCatalog catalog,
        CodexClientToken? clientToken,
        string modelId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var candidates = catalog.GetEnabledModels()
            .Where(static exposed => exposed.DirectMapping is { IsEnabled: true })
            .Select(exposed => (Exposed: exposed, Model: catalog.FindById(exposed.DirectMapping!.ProviderModelId)))
            .Where(static item => item.Model is { IsEnabled: true })
            .Select(item => (item.Exposed, Model: item.Model!, Provider: catalog.FindProviderById(item.Model!.ProviderId)))
            .Where(static item => item.Provider is { IsEnabled: true, Kind: ProviderKind.CodexOAuth })
            .GroupBy(static item => item.Provider!.Id, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .ToArray();

        if (candidates.Length == 0)
            return (CodexInternalRouteStatus.NotAvailable, null);
        // A key without a Codex identity cannot choose between accounts implicitly.
        if (clientToken is null && candidates.Length > 1)
            return (CodexInternalRouteStatus.Ambiguous, null);

        var matches = new List<(Provider Provider, OAuthAccount Account)>();
        foreach (var entry in candidates)
        {
            var accountRecord = await _credentials.FindAccountAsync(entry.Provider!.Id, cancellationToken).ConfigureAwait(false);
            if (accountRecord is null || accountRecord.Kind != OAuthProviderKind.Codex ||
                !string.Equals(accountRecord.ProviderId, entry.Provider.Id, StringComparison.Ordinal))
                continue;
            if (clientToken is null || MatchesClientIdentity(accountRecord, clientToken))
                matches.Add((entry.Provider, accountRecord));
        }
        if (matches.Count == 0)
            return (clientToken is null ? CodexInternalRouteStatus.AccountUnavailable : CodexInternalRouteStatus.ClientIdentityMismatch, null);
        if (matches.Count > 1)
            return (CodexInternalRouteStatus.Ambiguous, null);

        var (provider, account) = matches[0];
        if (!account.IsUsable(DateTimeOffset.UtcNow))
            return (CodexInternalRouteStatus.AccountUnavailable, null);
        var credential = await _credentials.GetCredentialAsync(account.Id, cancellationToken).ConfigureAwait(false);
        if (credential is null || credential.AccountId != account.Id ||
            string.IsNullOrWhiteSpace(credential.ProtectedAccessToken) ||
            credential.ExpiresAtUtc <= DateTimeOffset.UtcNow && string.IsNullOrWhiteSpace(credential.ProtectedRefreshToken))
            return (CodexInternalRouteStatus.AccountUnavailable, null);

        var internalModelId = $"codex-internal:{modelId}:{provider.Id}";
        var syntheticModel = new ProviderModel(
            internalModelId,
            provider.Id,
            modelId,
            CapabilityProfile.Empty,
            isEnabled: true,
            displayName: modelId,
            reasoningHandling: ReasoningHandlingPolicy.Passthrough,
            protocolOverride: UpstreamProtocol.Responses,
            contextWindowTokens: ModelContextWindowTiers.DefaultTokenCount);
        var syntheticExposed = ExposedModel.Direct(
            modelId,
            modelId,
            new DirectModelMapping(internalModelId, upstreamModelId: modelId));
        return (CodexInternalRouteStatus.Available,
            new CodexInternalModelRoute(syntheticExposed, syntheticModel, provider, account.Id));
    }

    private static bool MatchesClientIdentity(OAuthAccount account, CodexClientToken token)
    {
        var hasMatchedIdentity = false;
        string? chatGptAccountId = null;
        try
        {
            using var metadata = JsonDocument.Parse(account.MetadataJson);
            if (metadata.RootElement.ValueKind == JsonValueKind.Object &&
                metadata.RootElement.TryGetProperty("chatgptAccountId", out var value) &&
                value.ValueKind == JsonValueKind.String)
                chatGptAccountId = value.GetString();
        }
        catch (JsonException)
        {
            return false;
        }

        // A subject alone cannot distinguish ChatGPT workspaces for the same user.
        if (!string.IsNullOrWhiteSpace(token.AccountId) && string.IsNullOrWhiteSpace(chatGptAccountId))
            return false;

        if (!string.IsNullOrWhiteSpace(chatGptAccountId))
        {
            if (string.IsNullOrWhiteSpace(token.AccountId) ||
                !string.Equals(chatGptAccountId, token.AccountId, StringComparison.OrdinalIgnoreCase))
                return false;
            hasMatchedIdentity = true;
        }

        if (!string.IsNullOrWhiteSpace(account.SubjectId))
        {
            if (string.IsNullOrWhiteSpace(token.SubjectId) ||
                !string.Equals(account.SubjectId, token.SubjectId, StringComparison.Ordinal))
                return false;
            hasMatchedIdentity = true;
        }

        return hasMatchedIdentity;
    }
}
