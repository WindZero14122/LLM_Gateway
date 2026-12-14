using LLMGateway.Core;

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
    string AccountId)
{
    internal CodexReplayAccountBinding? AccountBinding { get; init; }
}

/// <summary>
/// Resolves hidden Codex feature models to the exact authenticated first-party
/// OAuth account. Synthetic routes stay private and never become catalog entries.
/// </summary>
public sealed class CodexInternalModelRouteResolver(IOAuthCredentialRepository credentials)
{
    private readonly IOAuthCredentialRepository _credentials = credentials ??
        throw new ArgumentNullException(nameof(credentials));

    public async Task<(CodexInternalRouteStatus Status, CodexInternalModelRoute? Route)> ResolveThreadTitleAsync(
        GatewayCatalog catalog,
        CodexClientToken? clientToken,
        CancellationToken cancellationToken = default)
        => await ResolveAsync(CodexInternalModels.ThreadTitle, catalog, clientToken, cancellationToken).ConfigureAwait(false);

    public async Task<(CodexInternalRouteStatus Status, CodexInternalModelRoute? Route)> ResolveAutoReviewAsync(
        GatewayCatalog catalog,
        CodexClientToken? clientToken,
        CancellationToken cancellationToken = default)
        => await ResolveAsync(CodexInternalModels.AutoReview, catalog, clientToken, cancellationToken).ConfigureAwait(false);

    public Task<(CodexInternalRouteStatus Status, CodexInternalModelRoute? Route)> ResolveThreadTitleAsync(
        GatewayCatalog catalog, string modelId, CodexClientToken? clientToken, CancellationToken cancellationToken = default)
        => CodexInternalModels.IsThreadTitleModel(modelId)
            ? ResolveAsync(modelId, catalog, clientToken, cancellationToken)
            : Task.FromResult<(CodexInternalRouteStatus, CodexInternalModelRoute?)>((CodexInternalRouteStatus.NotAvailable, null));

    internal Task<(CodexInternalRouteStatus Status, CodexInternalModelRoute? Route)> ResolveStatisticsFeatureAsync(
        string modelId, GatewayCatalog catalog, GatewayCatalogSnapshot snapshot,
        CodexClientToken clientToken, CancellationToken cancellationToken) =>
        ResolveAsync(modelId, catalog, clientToken, cancellationToken, CodexStatisticsCatalog.FeatureProviders(snapshot));

    private async Task<(CodexInternalRouteStatus Status, CodexInternalModelRoute? Route)> ResolveAsync(
        string modelId,
        GatewayCatalog catalog,
        CodexClientToken? clientToken,
        CancellationToken cancellationToken,
        IEnumerable<Provider>? statisticsProviders = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (!CodexInternalModels.IsInternalModel(modelId))
        {
            return (CodexInternalRouteStatus.NotAvailable, null);
        }

        var providers = statisticsProviders?.ToArray() ?? catalog.GetEnabledModels()
            .Where(static exposed => exposed.DirectMapping is { IsEnabled: true } && exposed.IsEnabled)
            .Select(exposed => catalog.FindById(exposed.DirectMapping!.ProviderModelId))
            .Where(static model => model is { IsEnabled: true })
            .Select(model => catalog.FindProviderById(model!.ProviderId))
            .Where(static provider => provider is { IsEnabled: true, Kind: ProviderKind.CodexOAuth })
            .GroupBy(static provider => provider!.Id, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First()!)
            .ToArray();

        if (providers.Length == 0)
        {
            return (CodexInternalRouteStatus.NotAvailable, null);
        }

        // Without authenticated client identity an implicit route must be
        // unique; otherwise it could bill an arbitrary OAuth account.
        if (clientToken is null && providers.Length > 1)
        {
            return (CodexInternalRouteStatus.Ambiguous, null);
        }

        var matches = new List<(Provider Provider, OAuthAccount Account)>();
        var statisticsAccounts = statisticsProviders is null ? null : new CodexAccountResolver(_credentials);
        foreach (var provider in providers)
        {
            var account = statisticsAccounts is not null
                ? await statisticsAccounts.ResolveExactAccountAsync(provider, clientToken!, cancellationToken).ConfigureAwait(false)
                : await _credentials.FindAccountAsync(provider.Id, cancellationToken).ConfigureAwait(false);
            if (account is null ||
                account.Kind != OAuthProviderKind.Codex ||
                !string.Equals(account.ProviderId, provider.Id, StringComparison.Ordinal))
            {
                continue;
            }

            if (statisticsAccounts is not null || clientToken is null || MatchesClientIdentity(account, clientToken))
            {
                matches.Add((provider, account));
            }
        }

        if (matches.Count == 0)
        {
            return (clientToken is null
                ? CodexInternalRouteStatus.AccountUnavailable
                : CodexInternalRouteStatus.ClientIdentityMismatch, null);
        }

        if (matches.Count > 1)
        {
            return (CodexInternalRouteStatus.Ambiguous, null);
        }

        var (selectedProvider, accountRecord) = matches[0];
        if (!accountRecord.IsUsable(DateTimeOffset.UtcNow))
        {
            return (CodexInternalRouteStatus.AccountUnavailable, null);
        }

        var credential = await _credentials.GetCredentialAsync(accountRecord.Id, cancellationToken).ConfigureAwait(false);
        if (credential is null ||
            credential.AccountId != accountRecord.Id ||
            string.IsNullOrWhiteSpace(credential.ProtectedAccessToken) ||
            (credential.ExpiresAtUtc <= DateTimeOffset.UtcNow &&
             string.IsNullOrWhiteSpace(credential.ProtectedRefreshToken)))
        {
            return (CodexInternalRouteStatus.AccountUnavailable, null);
        }

        var routeKind = CodexInternalModels.IsAutoReviewModel(modelId) ? "auto-review" : "thread-title";
        var routeModelId = $"codex-internal:{routeKind}:{selectedProvider.Id}";
        var syntheticModel = new ProviderModel(
            routeModelId,
            selectedProvider.Id,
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
            new DirectModelMapping(routeModelId, upstreamModelId: modelId));
        return (CodexInternalRouteStatus.Available,
            new CodexInternalModelRoute(syntheticExposed, syntheticModel, selectedProvider, accountRecord.Id)
            {
                AccountBinding = CodexReplayAccountBinding.FromAccount(accountRecord)
            });
    }

    private static bool MatchesClientIdentity(OAuthAccount account, CodexClientToken token)
    {
        string? chatGptAccountId = null;
        try
        {
            using var metadata = System.Text.Json.JsonDocument.Parse(account.MetadataJson);
            if (metadata.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                metadata.RootElement.TryGetProperty("chatgptAccountId", out var value) &&
                value.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                chatGptAccountId = value.GetString();
            }
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(token.AccountId) && string.IsNullOrWhiteSpace(chatGptAccountId))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(chatGptAccountId) &&
            (string.IsNullOrWhiteSpace(token.AccountId) ||
             !string.Equals(chatGptAccountId, token.AccountId, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (account.SubjectId is { Length: > 0 } subjectId &&
            (string.IsNullOrWhiteSpace(token.SubjectId) ||
             !string.Equals(subjectId, token.SubjectId, StringComparison.Ordinal)))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(chatGptAccountId) ||
               account.SubjectId is { Length: > 0 };
    }
}
