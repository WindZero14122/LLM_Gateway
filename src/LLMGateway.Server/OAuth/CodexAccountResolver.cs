using LLMGateway.Core;
using System.Text.Json;

namespace LLMGateway.Server.OAuth;

/// <summary>Resolves the OAuth account a Codex OAuth request should be sent with.</summary>
public sealed class CodexAccountResolver(IOAuthCredentialRepository repository)
{
    private readonly IOAuthCredentialRepository _repository = repository ?? throw new ArgumentNullException(nameof(repository));

    public async Task<string?> ResolveAsync(Provider provider, CancellationToken cancellationToken = default)
        => (await ResolveProviderAccountAsync(provider, cancellationToken).ConfigureAwait(false))?.Id;

    // Catalog synchronization uses a local key, not a caller's ChatGPT identity.
    // Include legacy account-keyed registrations only if there is no provider-keyed binding.
    internal async Task<IReadOnlyDictionary<string, OAuthAccount>> GetUsableCatalogAccountsAsync(
        IEnumerable<Provider> providers, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, OAuthAccount>(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;
        if (_repository is ICodexOAuthAccountLookup lookup)
        {
            var registered = await lookup.ListCodexCatalogAccountsAsync(cancellationToken).ConfigureAwait(false);
            foreach (var group in registered.GroupBy(account => account.ProviderId, StringComparer.Ordinal))
            {
                var bound = group.FirstOrDefault(account => account.Id == group.Key);
                var account = bound ?? group.OrderBy(candidate => candidate.Id, StringComparer.Ordinal)
                    .FirstOrDefault(candidate => candidate.IsUsable(now));
                if (account?.IsUsable(now) == true) result.Add(group.Key, account);
            }
        }
        else
        {
            foreach (var provider in providers)
                if (await ResolveProviderAccountAsync(provider, cancellationToken).ConfigureAwait(false) is { } account &&
                    account.IsUsable(now))
                    result.Add(provider.Id, account);
        }
        return result;
    }

    private async Task<OAuthAccount?> ResolveProviderAccountAsync(Provider provider, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.Kind != ProviderKind.CodexOAuth) return null;
        var account = await _repository.FindAccountAsync(provider.Id, cancellationToken).ConfigureAwait(false);
        return account is { ProviderId: var providerId, Kind: OAuthProviderKind.Codex }
            && string.Equals(providerId, provider.Id, StringComparison.Ordinal)
            ? account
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
        => (await ResolveExactAccountAsync(provider, clientToken, cancellationToken).ConfigureAwait(false))?.Id;

    internal async Task<OAuthAccount?> ResolveExactAccountAsync(
        Provider provider,
        CodexClientToken clientToken,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(clientToken);
        if (provider.Kind != ProviderKind.CodexOAuth || !provider.IsEnabled) return null;

        // Login persists this provider's account under provider.Id. The client
        // presents the upstream ChatGPT account ID, stored separately in metadata.
        var account = await _repository.FindAccountAsync(provider.Id, cancellationToken).ConfigureAwait(false);
        // Keep support for older repositories keyed by the upstream account ID.
        account ??= await _repository.FindAccountAsync(clientToken.AccountId, cancellationToken).ConfigureAwait(false);
        if (account is null ||
            !string.Equals(account.ProviderId, provider.Id, StringComparison.Ordinal) ||
            account.Kind != OAuthProviderKind.Codex ||
            !account.Enabled)
        {
            return null;
        }

        return MatchesClientIdentity(account, clientToken) ? account : null;
    }

    internal static bool MatchesClientIdentity(OAuthAccount account, CodexClientToken token)
        => MatchesChatGptAccount(account, token.AccountId) &&
           (account.SubjectId is not { Length: > 0 } subject ||
            string.Equals(subject, token.SubjectId, StringComparison.Ordinal));

    private static bool MatchesChatGptAccount(OAuthAccount account, string accountId)
    {
        try
        {
            using var metadata = JsonDocument.Parse(account.MetadataJson);
            if (metadata.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (metadata.RootElement.TryGetProperty("chatgptAccountId", out var value))
                return value.ValueKind == JsonValueKind.String &&
                    string.Equals(value.GetString(), accountId, StringComparison.Ordinal);
            return string.Equals(account.Id, accountId, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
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
        => (await ResolveBoundAccountAsync(provider, clientToken, cancellationToken).ConfigureAwait(false))?.Id;

    internal async Task<OAuthAccount?> ResolveBoundAccountAsync(
        Provider provider,
        CodexClientToken? clientToken,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.Kind != ProviderKind.CodexOAuth) return null;
        if (clientToken is not null &&
            await ResolveExactAccountAsync(provider, clientToken, cancellationToken).ConfigureAwait(false) is { } exact)
            return exact;

        // An explicit Direct model uses its configured provider account. Only
        // implicit/native pool recovery requires the caller's own account.
        return await ResolveProviderAccountAsync(provider, cancellationToken).ConfigureAwait(false);
    }
}
