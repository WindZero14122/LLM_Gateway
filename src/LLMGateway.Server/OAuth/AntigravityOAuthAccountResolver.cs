using LLMGateway.Core;

namespace LLMGateway.Server.OAuth;

/// <summary>Resolves the Antigravity OAuth account/token pair for a gateway supplier.</summary>
public sealed class AntigravityOAuthAccountResolver(
    IOAuthCredentialRepository credentials,
    IOAuthTokenCoordinator tokenCoordinator)
{
    private readonly IOAuthCredentialRepository _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
    private readonly IOAuthTokenCoordinator _tokenCoordinator = tokenCoordinator ?? throw new ArgumentNullException(nameof(tokenCoordinator));

    public async Task<OAuthAccessTokenLease?> ResolveAsync(Provider provider, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.Kind != ProviderKind.AntigravityOAuth)
        {
            return null;
        }

        var account = await _credentials.FindAccountAsync(provider.Id, cancellationToken).ConfigureAwait(false);
        if (account is null ||
            account.Kind != OAuthProviderKind.Antigravity ||
            !string.Equals(account.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return await _tokenCoordinator.AcquireAsync(account.Id, cancellationToken).ConfigureAwait(false);
    }
}
