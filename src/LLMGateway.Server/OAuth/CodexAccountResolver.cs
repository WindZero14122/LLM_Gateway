using LLMGateway.Core;

namespace LLMGateway.Server.OAuth;

/// <summary>Resolves the single explicitly bound OAuth account for a provider.</summary>
public sealed class CodexAccountResolver(IOAuthCredentialRepository repository)
{
    private readonly IOAuthCredentialRepository _repository = repository ?? throw new ArgumentNullException(nameof(repository));

    public async Task<string?> ResolveAsync(Provider provider, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.Kind != ProviderKind.CodexOAuth) return null;
        var account = await _repository.FindAccountAsync(provider.Id, cancellationToken).ConfigureAwait(false);
        return account is { ProviderId: var providerId, Kind: OAuthProviderKind.Codex }
            && string.Equals(providerId, provider.Id, StringComparison.Ordinal)
            ? account.Id
            : null;
    }
}
