using LLMGateway.Core;
using LLMGateway.Core.OAuth;
using LLMGateway.Providers.Codex;

namespace LLMGateway.Server.OAuth;

/// <summary>Combines the separately authorized SIWC catalog with the legacy Codex account catalog.</summary>
public sealed class CodexAccountModelCatalogService(
    CodexSiwcCatalogService siwcCatalog,
    IOAuthTokenCoordinator tokenCoordinator,
    CodexOAuthClient codexClient)
{
    private readonly CodexSiwcCatalogService _siwcCatalog = siwcCatalog ?? throw new ArgumentNullException(nameof(siwcCatalog));
    private readonly IOAuthTokenCoordinator _tokenCoordinator = tokenCoordinator ?? throw new ArgumentNullException(nameof(tokenCoordinator));
    private readonly CodexOAuthClient _codexClient = codexClient ?? throw new ArgumentNullException(nameof(codexClient));

    public async Task<IReadOnlyList<CodexSiwcModel>> GetModelsAsync(
        string providerId,
        CancellationToken cancellationToken = default,
        string? detectedClientVersion = null) =>
        (await GetModelsAndScopeAsync(providerId, cancellationToken, detectedClientVersion).ConfigureAwait(false)).Models;

    internal async Task<(IReadOnlyList<CodexSiwcModel> Models, string? AccountScope)> GetModelsAndScopeAsync(
        string providerId, CancellationToken cancellationToken, string? detectedClientVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        IReadOnlyList<CodexSiwcModel> models;
        string? scope;
        try
        {
            (models, scope) = await _siwcCatalog.GetModelsAndScopeAsync(providerId, cancellationToken).ConfigureAwait(false);
        }
        catch (OAuthTokenException exception) when (exception.Code == "codex_siwc_catalog_login_required")
        {
            var lease = await _tokenCoordinator.AcquireAsync(providerId, cancellationToken).ConfigureAwait(false);
            var metadata = lease.Metadata is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(lease.Metadata, StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(lease.ChatGptAccountId))
            {
                metadata["chatgptAccountId"] = lease.ChatGptAccountId;
            }

            var discovered = await _codexClient.DiscoverCodexModelsAsync(
                new OAuthAccountContext(lease.AccountId, null, lease.AccessToken, metadata),
                cancellationToken,
                detectedClientVersion).ConfigureAwait(false);
            models = discovered.Select(model => new CodexSiwcModel(model.UpstreamModelId, model.DisplayName)).ToArray();
            scope = OAuthAccountScopeKey.FromCodexIdentity(lease.ChatGptAccountId, lease.AccountSubjectId);
        }

        return (models.Where(static model => !CodexOAuthModelPresets.IsRetired(model.Id)).ToArray(), scope);
    }
}
