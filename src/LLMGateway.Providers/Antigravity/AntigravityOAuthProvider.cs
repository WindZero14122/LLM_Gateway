using LLMGateway.Core;
using LLMGateway.Providers.OAuth;

namespace LLMGateway.Providers.Antigravity;

/// <summary>Antigravity authorization-code OAuth provider with one-shot state validation.</summary>
public sealed class AntigravityOAuthProvider : IOAuthProvider
{
    private readonly AntigravityOAuthClient _client;
    private readonly IOAuthLoginTransactionStore _transactions;
    private readonly TimeSpan _transactionLifetime;

    public AntigravityOAuthProvider(
        AntigravityOAuthClient client,
        IOAuthLoginTransactionStore transactions,
        TimeSpan? transactionLifetime = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _transactions = transactions ?? throw new ArgumentNullException(nameof(transactions));
        _transactionLifetime = transactionLifetime ?? TimeSpan.FromMinutes(10);
        if (_transactionLifetime <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(transactionLifetime));
    }

    public OAuthProviderKind Kind => OAuthProviderKind.Antigravity;

    public Task<OAuthLoginStartResult> StartLoginAsync(OAuthLoginOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        if (options.PreferDeviceCode)
        {
            throw new OAuthTokenException("antigravity_browser_login_required", "Antigravity login requires the browser authorization-code flow.");
        }
        if (string.IsNullOrWhiteSpace(options.CodeVerifier))
        {
            throw new ArgumentException("A PKCE code verifier is required for browser login.", nameof(options));
        }

        var transaction = new OAuthLoginTransaction(
            options.TransactionId,
            Kind,
            PkceChallenge.HashState(options.State),
            options.CodeVerifier,
            options.RedirectUri,
            DateTimeOffset.UtcNow.Add(_transactionLifetime));
        if (!_transactions.TryAdd(transaction))
        {
            throw new OAuthTokenException("oauth_login_transaction_exists", "The OAuth login transaction already exists or is expired.");
        }

        var authorizationUri = _client.BuildAuthorizationUri(options.State, options.CodeChallenge, options.RedirectUri);
        return Task.FromResult(new OAuthLoginStartResult(
            transaction.TransactionId,
            authorizationUri,
            transaction.RedirectUri,
            transaction.ExpiresAtUtc,
            false));
    }

    public async Task<OAuthLoginResult> CompleteLoginAsync(OAuthCallback callback, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (!_transactions.TryTake(callback.TransactionId, out var transaction) || transaction is null || transaction.Kind != Kind)
        {
            throw new OAuthTokenException("oauth_login_transaction_invalid", "The OAuth login transaction is missing, expired, or already used.");
        }
        if (callback.Error is not null)
        {
            throw new OAuthTokenException("oauth_authorization_denied", "Antigravity authorization was not completed.");
        }
        if (!PkceChallenge.VerifyState(callback.State ?? string.Empty, transaction.StateHash))
        {
            throw new OAuthTokenException("oauth_state_mismatch", "The OAuth callback state is invalid.");
        }
        if (string.IsNullOrWhiteSpace(callback.Code))
        {
            throw new OAuthTokenException("oauth_code_missing", "The OAuth callback did not contain an authorization code.");
        }

        var tokens = await _client.ExchangeCodeAsync(callback.Code, transaction.CodeVerifier, transaction.RedirectUri, cancellationToken).ConfigureAwait(false);
        var identity = await _client.GetIdentityAsync(tokens.AccessToken, cancellationToken).ConfigureAwait(false);
        var projectId = await _client.DiscoverProjectIdAsync(tokens.AccessToken, cancellationToken).ConfigureAwait(false);
        return new OAuthLoginResult(identity, tokens, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["authMethod"] = "browser_pkce",
            ["projectId"] = projectId
        });
    }

    public Task<OAuthTokenSet> RefreshAsync(OAuthRefreshContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return _client.RefreshAsync(context.RefreshToken, context.Scope, cancellationToken);
    }

    public Task<OAuthIdentity> GetIdentityAsync(string accessToken, CancellationToken cancellationToken = default)
        => _client.GetIdentityAsync(accessToken, cancellationToken);

    public Task<IReadOnlyList<DiscoveredOAuthModel>> DiscoverModelsAsync(OAuthAccountContext account, CancellationToken cancellationToken = default)
        => _client.DiscoverModelsAsync(account, cancellationToken);
}
