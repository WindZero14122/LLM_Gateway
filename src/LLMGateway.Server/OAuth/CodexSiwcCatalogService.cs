using LLMGateway.Core;
using LLMGateway.Core.OAuth;
using LLMGateway.Providers.Codex;
using LLMGateway.Providers.OAuth;

namespace LLMGateway.Server.OAuth;

/// <summary>
/// Owns the separate SIWC grant used only to read the OpenAI account model catalog.
/// The existing Codex OAuth credential remains exclusively on its inference path.
/// </summary>
public sealed class CodexSiwcCatalogService(
    CodexSiwcCatalogClient client,
    CodexSiwcCatalogCredentialStore credentialStore,
    IOAuthCredentialRepository accountRepository,
    IOAuthBrowserLauncher browser,
    TimeProvider? timeProvider = null,
    Func<string, IOAuthCallbackListener>? callbackListenerFactory = null)
{
    private static readonly TimeSpan RefreshWindow = TimeSpan.FromMinutes(2);
    private readonly CodexSiwcCatalogClient _client = client ?? throw new ArgumentNullException(nameof(client));
    private readonly CodexSiwcCatalogCredentialStore _credentialStore = credentialStore ?? throw new ArgumentNullException(nameof(credentialStore));
    private readonly IOAuthCredentialRepository _accountRepository = accountRepository ?? throw new ArgumentNullException(nameof(accountRepository));
    private readonly IOAuthBrowserLauncher _browser = browser ?? throw new ArgumentNullException(nameof(browser));
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Func<string, IOAuthCallbackListener> _callbackListenerFactory = callbackListenerFactory ??
        (transactionId => LoopbackOAuthCallbackListener.Start(transactionId, callbackHost: "127.0.0.1"));
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    public async Task<CodexOAuthBrowserLoginSession> StartBrowserLoginAsync(
        Provider provider,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.Kind != ProviderKind.CodexOAuth || !provider.IsEnabled)
        {
            throw new OAuthTokenException("oauth_provider_missing", "An enabled OpenAI OAuth provider is required.");
        }
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));

        var account = await _accountRepository.FindAccountAsync(provider.Id, cancellationToken).ConfigureAwait(false);
        if (account is null ||
            !string.Equals(account.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase) ||
            account.Kind != OAuthProviderKind.Codex)
        {
            throw new OAuthTokenException(
                "codex_siwc_catalog_login_required",
                "Complete OpenAI OAuth login before authorizing the separate OpenAI model catalog.");
        }
        if (!account.IsUsable(_timeProvider.GetUtcNow()))
        {
            throw new OAuthTokenException(account is { Enabled: true, State: OAuthAccountState.TemporarilyUnavailable }
                ? "oauth_account_unavailable" : "oauth_account_disabled", "The OpenAI OAuth account is disabled or unavailable.");
        }

        CodexSiwcCatalogCredential? savedCatalogCredential;
        try
        {
            savedCatalogCredential = await _credentialStore.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OAuthTokenException exception) when (exception.Code == "codex_siwc_catalog_credential_invalid")
        {
            // Permit a fresh user-authorized login to replace an unreadable prior grant.
            savedCatalogCredential = null;
        }
        var hostId = savedCatalogCredential?.ExtAgentHostId ??
                     await _credentialStore.GetOrCreateHostIdAsync(cancellationToken).ConfigureAwait(false);
        await _credentialStore.SetHostIdAsync(hostId, cancellationToken).ConfigureAwait(false);

        var transactionId = Guid.NewGuid().ToString("N");
        IOAuthCallbackListener? listener = null;
        CancellationTokenSource? sessionCancellation = null;
        try
        {
            listener = _callbackListenerFactory(transactionId);
            OAuthLoginOptionsValidator.ValidateRedirectUri(listener.RedirectUri);
            var pkce = PkceChallenge.Create();
            var state = PkceChallenge.CreateState();
            var nonce = PkceChallenge.CreateState();
            var authorizationUri = CodexSiwcCatalogClient.BuildAuthorizationUri(
                hostId,
                listener.RedirectUri,
                state,
                nonce,
                pkce.CodeChallenge,
                savedCatalogCredential?.ClientId);
            var instructions = new OAuthLoginStartResult(
                transactionId,
                authorizationUri,
                listener.RedirectUri,
                _timeProvider.GetUtcNow().Add(timeout),
                false);
            await _browser.OpenAsync(authorizationUri, cancellationToken).ConfigureAwait(false);

            sessionCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            sessionCancellation.CancelAfter(timeout);
            var completion = CompleteBrowserLoginAsync(
                account,
                listener,
                savedCatalogCredential,
                pkce.CodeVerifier,
                state,
                nonce,
                hostId,
                timeout,
                sessionCancellation.Token);
            var session = new CodexOAuthBrowserLoginSession(instructions, completion, sessionCancellation);
            listener = null;
            sessionCancellation = null;
            return session;
        }
        catch
        {
            if (sessionCancellation is not null)
            {
                sessionCancellation.Cancel();
                sessionCancellation.Dispose();
            }
            if (listener is not null)
            {
                await listener.DisposeAsync().ConfigureAwait(false);
            }
            throw;
        }
    }

    public async Task<IReadOnlyList<CodexSiwcModel>> GetModelsAsync(
        string providerId,
        CancellationToken cancellationToken = default) =>
        (await GetModelsAndScopeAsync(providerId, cancellationToken).ConfigureAwait(false)).Models;

    internal async Task<(IReadOnlyList<CodexSiwcModel> Models, string? AccountScope)> GetModelsAndScopeAsync(
        string providerId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(providerId)) throw new ArgumentException("A provider ID is required.", nameof(providerId));
        var account = await _accountRepository.FindAccountAsync(providerId, cancellationToken).ConfigureAwait(false);
        if (account is null ||
            !string.Equals(account.ProviderId, providerId, StringComparison.OrdinalIgnoreCase) ||
            account.Kind != OAuthProviderKind.Codex)
        {
            throw new OAuthTokenException("oauth_account_missing", "The OpenAI OAuth account has not completed login.");
        }
        if (!account.IsUsable(_timeProvider.GetUtcNow()))
        {
            throw new OAuthTokenException(account is { Enabled: true, State: OAuthAccountState.TemporarilyUnavailable }
                ? "oauth_account_unavailable" : "oauth_account_disabled", "The OpenAI OAuth account is disabled or unavailable.");
        }

        var catalogCredential = await GetUsableCatalogCredentialAsync(account, cancellationToken).ConfigureAwait(false);
        try
        {
            var models = await _client.GetModelsAsync(catalogCredential.AccessToken, cancellationToken).ConfigureAwait(false);
            return (models, OAuthAccountScopeKey.FromCodexAccount(account));
        }
        catch (CodexSiwcException exception)
        {
            throw Translate(exception, forModelRequest: true);
        }
    }

    private async Task<CodexSiwcCatalogCredential> GetUsableCatalogCredentialAsync(
        OAuthAccount account,
        CancellationToken cancellationToken)
    {
        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var saved = await _credentialStore.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (saved is null)
            {
                throw new OAuthTokenException(
                    "codex_siwc_catalog_login_required",
                    "Authorize the separate OpenAI model-list permission from the OpenAI OAuth provider details.");
            }
            if (!string.IsNullOrWhiteSpace(account.SubjectId) &&
                !string.Equals(account.SubjectId, saved.SubjectId, StringComparison.Ordinal))
            {
                throw new OAuthTokenException(
                    "codex_siwc_account_mismatch",
                    "The OpenAI model-list grant belongs to a different account than the current OpenAI OAuth account.");
            }
            if (!HasDirectScope(saved.Scope))
            {
                throw new OAuthTokenException(
                    "codex_siwc_permission_missing",
                    "The OpenAI model-list grant does not include the required direct-use permission.");
            }

            if (saved.ExpiresAtUtc > _timeProvider.GetUtcNow().Add(RefreshWindow))
            {
                return saved;
            }
            if (string.IsNullOrWhiteSpace(saved.RefreshToken))
            {
                throw new OAuthTokenException(
                    "codex_siwc_catalog_login_required",
                    "The OpenAI model-list authorization expired. Reauthorize model-list access.");
            }

            CodexSiwcTokenSet refreshed;
            try
            {
                refreshed = await _client.RefreshAsync(saved.ClientId, saved.RefreshToken, cancellationToken).ConfigureAwait(false);
            }
            catch (CodexSiwcException exception)
            {
                throw Translate(exception, forModelRequest: false);
            }
            var scope = string.IsNullOrWhiteSpace(refreshed.Scope) ? saved.Scope : refreshed.Scope;
            if (!HasDirectScope(scope))
            {
                throw new OAuthTokenException(
                    "codex_siwc_permission_missing",
                    "The refreshed OpenAI model-list grant no longer includes the required direct-use permission.");
            }

            var updated = saved with
            {
                AccessToken = refreshed.AccessToken,
                RefreshToken = refreshed.RefreshToken,
                IdToken = string.IsNullOrWhiteSpace(refreshed.IdToken) ? saved.IdToken : refreshed.IdToken,
                ExpiresAtUtc = refreshed.ExpiresAtUtc,
                Scope = scope
            };
            await _credentialStore.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
            return updated;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task<OAuthAccount> CompleteBrowserLoginAsync(
        OAuthAccount account,
        IOAuthCallbackListener listener,
        CodexSiwcCatalogCredential? previousCredential,
        string codeVerifier,
        string expectedState,
        string expectedNonce,
        string hostId,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            var callback = await listener.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            if (!PkceChallenge.VerifyState(callback.State ?? string.Empty, PkceChallenge.HashState(expectedState)))
            {
                throw new OAuthTokenException("codex_siwc_state_invalid", "The OpenAI authorization callback could not be verified.");
            }
            if (!string.IsNullOrWhiteSpace(callback.Error) || string.IsNullOrWhiteSpace(callback.Code))
            {
                throw new OAuthTokenException(
                    "codex_siwc_authorization_failed",
                    "OpenAI model-list authorization was not completed.");
            }

            var issuedClientId = ResolveIssuedClientId(previousCredential?.ClientId, callback.ClientId);
            CodexSiwcLoginResult result;
            try
            {
                result = await _client.ExchangeCodeAsync(
                    callback.Code ?? string.Empty,
                    issuedClientId,
                    codeVerifier,
                    listener.RedirectUri,
                    expectedNonce,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (CodexSiwcException exception)
            {
                throw Translate(exception, forModelRequest: false);
            }

            if (!string.IsNullOrWhiteSpace(account.SubjectId) &&
                !string.Equals(account.SubjectId, result.Identity.Subject, StringComparison.Ordinal))
            {
                throw new OAuthTokenException(
                    "codex_siwc_account_mismatch",
                    "The browser authorized a different OpenAI account than the current OpenAI OAuth account. No catalog credential was saved.");
            }

            var tokens = result.Tokens;
            await _credentialStore.SaveAsync(
                new CodexSiwcCatalogCredential(
                    result.IssuedClientId,
                    hostId,
                    result.Identity.Subject,
                    result.Identity.Email,
                    result.Identity.Name ?? result.Identity.Email ?? "OpenAI 账号",
                    tokens.AccessToken,
                    tokens.RefreshToken,
                    tokens.IdToken,
                    tokens.ExpiresAtUtc,
                    tokens.Scope ?? string.Empty,
                    previousCredential?.Revision ?? 0),
                cancellationToken).ConfigureAwait(false);
            return account;
        }
        finally
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static string ResolveIssuedClientId(string? registeredClientId, string? callbackClientId)
    {
        if (!string.IsNullOrWhiteSpace(registeredClientId))
        {
            if (!string.IsNullOrWhiteSpace(callbackClientId) &&
                !string.Equals(registeredClientId, callbackClientId, StringComparison.Ordinal))
            {
                throw new OAuthTokenException(
                    "codex_siwc_client_id_mismatch",
                    "OpenAI returned a different model-catalog client registration. No credential was saved.");
            }
            return registeredClientId;
        }

        var issued = callbackClientId?.Trim();
        if (string.IsNullOrWhiteSpace(issued) ||
            string.Equals(issued, CodexSiwcCatalogClient.DynamicRegistrationClientId, StringComparison.Ordinal) ||
            issued.Length > 512 || issued.Any(char.IsControl) || issued.Any(char.IsWhiteSpace))
        {
            throw new OAuthTokenException(
                "codex_siwc_client_id_missing",
                "OpenAI did not return a valid issued client ID. No catalog credential was saved.");
        }
        return issued;
    }

    private static bool HasDirectScope(string? scope)
        => !string.IsNullOrWhiteSpace(scope) &&
           scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
               .Contains(CodexSiwcCatalogClient.RequiredScope, StringComparer.Ordinal);

    private static OAuthTokenException Translate(CodexSiwcException exception, bool forModelRequest)
    {
        var code = exception.Code switch
        {
            "siwc_direct_scope_missing" or "siwc_models_http_403" or "siwc_token_http_403" => "codex_siwc_permission_missing",
            "siwc_models_http_401" or "siwc_token_http_400" or "siwc_token_http_401" => "codex_siwc_catalog_login_required",
            _ => "codex_siwc_" + exception.Code["siwc_".Length..]
        };
        var message = code switch
        {
            "codex_siwc_permission_missing" => "OpenAI did not grant or no longer accepts the required model-list permission.",
            "codex_siwc_catalog_login_required" => forModelRequest
                ? "The OpenAI model-list authorization expired or was revoked. Reauthorize model-list access."
                : "The OpenAI model-list refresh authorization expired or was revoked. Reauthorize model-list access.",
            _ => exception.Message
        };
        return new OAuthTokenException(code, message);
    }
}
