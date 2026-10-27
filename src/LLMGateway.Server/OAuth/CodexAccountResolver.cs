using LLMGateway.Core;

namespace LLMGateway.Server.OAuth;

/// <summary>Resolves the OAuth account a Codex OAuth request should be sent with.</summary>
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

    /// <summary>
    /// Resolves only the exact account named by the authenticated client token.
    /// Encrypted first-party replay must never fall back to another account.
    /// </summary>
    public async Task<string?> ResolveExactAsync(
        Provider provider,
        CodexClientToken clientToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(clientToken);
        if (provider.Kind != ProviderKind.CodexOAuth || !provider.IsEnabled) return null;

        var account = await _repository.FindAccountAsync(clientToken.AccountId, cancellationToken).ConfigureAwait(false);
        if (account is null ||
            !string.Equals(account.ProviderId, provider.Id, StringComparison.Ordinal) ||
            account.Kind != OAuthProviderKind.Codex ||
            !account.Enabled)
        {
            return null;
        }

        if (account.SubjectId is { Length: > 0 } subjectId &&
            clientToken.SubjectId is { Length: > 0 } tokenSubject &&
            !string.Equals(subjectId, tokenSubject, StringComparison.Ordinal))
        {
            return null;
        }

        return account.Id;
    }

    /// <summary>
    /// Prefers the account a local Codex client authenticated with. The token's
    /// own account and subject claims are matched against the stored record so
    /// a caller cannot ask the gateway to bill an account it did not present.
    /// </summary>
    public async Task<string?> ResolveAsync(
        Provider provider,
        CodexClientToken? clientToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.Kind != ProviderKind.CodexOAuth) return null;
        if (clientToken is null) return await ResolveAsync(provider, cancellationToken).ConfigureAwait(false);

        var account = await _repository.FindAccountAsync(clientToken.AccountId, cancellationToken).ConfigureAwait(false);
        if (account is null ||
            !string.Equals(account.ProviderId, provider.Id, StringComparison.Ordinal) ||
            account.Kind != OAuthProviderKind.Codex ||
            !account.Enabled)
        {
            return await ResolveAsync(provider, cancellationToken).ConfigureAwait(false);
        }

        if (account.SubjectId is { Length: > 0 } subjectId &&
            clientToken.SubjectId is { Length: > 0 } tokenSubject &&
            !string.Equals(subjectId, tokenSubject, StringComparison.Ordinal))
        {
            return await ResolveAsync(provider, cancellationToken).ConfigureAwait(false);
        }

        return account.Id;
    }
}
