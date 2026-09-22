using LLMGateway.Core;
using LLMGateway.Providers.OAuth;

namespace LLMGateway.Providers.Codex;

/// <summary>Standalone Codex OAuth adapter; it owns no CPA state or process dependency.</summary>
public sealed class CodexOAuthProvider : IOAuthProvider
{
    private readonly CodexOAuthClient _client;
    private readonly IOAuthLoginTransactionStore _transactions;
    private readonly TimeSpan _transactionLifetime;

    public CodexOAuthProvider(
        CodexOAuthClient client,
        IOAuthLoginTransactionStore transactions,
        TimeSpan? transactionLifetime = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _transactions = transactions ?? throw new ArgumentNullException(nameof(transactions));
        _transactionLifetime = transactionLifetime ?? TimeSpan.FromMinutes(10);
        if (_transactionLifetime <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(transactionLifetime));
    }

    public OAuthProviderKind Kind => OAuthProviderKind.Codex;

    public Task<OAuthLoginStartResult> StartLoginAsync(OAuthLoginOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        EnsureConfigured();
        if (options.PreferDeviceCode)
        {
            throw new OAuthTokenException("codex_device_code_use_dedicated_flow", "Codex device-code login must use the dedicated device-code flow.");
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

        var uri = _client.BuildAuthorizationUri(options.State, options.CodeChallenge, options.RedirectUri);
        return Task.FromResult(new OAuthLoginStartResult(transaction.TransactionId, uri, transaction.RedirectUri, transaction.ExpiresAtUtc, false));
    }

    public async Task<OAuthLoginResult> CompleteLoginAsync(OAuthCallback callback, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (!_transactions.TryTake(callback.TransactionId, out var transaction) || transaction is null)
        {
            throw new OAuthTokenException("oauth_login_transaction_invalid", "The OAuth login transaction is missing, expired, or already used.");
        }
        if (callback.Error is not null)
        {
            throw new OAuthTokenException("oauth_authorization_denied", "The Codex authorization was not completed.");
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
        var identity = await _client.GetIdentityAsync(tokens, cancellationToken).ConfigureAwait(false);
        return new OAuthLoginResult(identity, tokens, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["authMethod"] = "browser_pkce"
        });
    }

    public Task<CodexDeviceCodeAuthorization> StartDeviceCodeLoginAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        return _client.StartDeviceAuthorizationAsync(cancellationToken);
    }

    public async Task<OAuthLoginResult> CompleteDeviceCodeLoginAsync(
        CodexDeviceCodeAuthorization authorization,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        EnsureConfigured();
        var tokens = await _client.PollDeviceCodeAsync(authorization, cancellationToken).ConfigureAwait(false);
        var identity = await _client.GetIdentityAsync(tokens, cancellationToken).ConfigureAwait(false);
        return new OAuthLoginResult(identity, tokens, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["authMethod"] = "device_code"
        });
    }

    public Task<OAuthTokenSet> RefreshAsync(OAuthRefreshContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        EnsureConfigured();
        return _client.RefreshAsync(context.RefreshToken, context.Scope, cancellationToken);
    }

    public Task<OAuthIdentity> GetIdentityAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        return _client.GetIdentityAsync(accessToken, cancellationToken);
    }

    public Task<IReadOnlyList<DiscoveredOAuthModel>> DiscoverModelsAsync(OAuthAccountContext account, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        EnsureConfigured();
        return _client.DiscoverModelsAsync(account, cancellationToken);
    }

    /// <summary>Reads the account-scoped Codex quota without widening the generic OAuth contract.</summary>
    public Task<CodexOAuthUsageSnapshot> GetUsageAsync(OAuthAccountContext account, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        EnsureConfigured();
        return _client.GetUsageAsync(account, cancellationToken);
    }

    private void EnsureConfigured()
    {
        if (!_client.Options.IsConfigured)
        {
            throw new OAuthTokenException("codex_oauth_not_configured", "Codex OAuth is not configured for this gateway.");
        }
    }
}
