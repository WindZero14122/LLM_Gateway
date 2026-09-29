using System.Diagnostics;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers.OAuth;

namespace LLMGateway.Server.OAuth;

/// <summary>Runs the Antigravity browser OAuth flow and persists protected account credentials.</summary>
public sealed class AntigravityOAuthLoginService
{
    private readonly IOAuthProvider _provider;
    private readonly IOAuthCredentialRepository _repository;
    private readonly IOAuthTokenProtector _protector;
    private readonly IOAuthCallbackListenerFactory _listeners;
    private readonly IOAuthBrowserLauncher _browser;

    public AntigravityOAuthLoginService(
        IEnumerable<IOAuthProvider> providers,
        IOAuthCredentialRepository repository,
        IOAuthTokenProtector protector,
        AntigravityOAuthCallbackListenerFactory listeners,
        IOAuthBrowserLauncher browser)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _provider = providers.SingleOrDefault(candidate => candidate.Kind == OAuthProviderKind.Antigravity)
            ?? throw new InvalidOperationException("The Antigravity OAuth provider is not registered.");
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _listeners = listeners ?? throw new ArgumentNullException(nameof(listeners));
        _browser = browser ?? throw new ArgumentNullException(nameof(browser));
    }

    public async Task<CodexOAuthBrowserLoginSession> StartBrowserLoginAsync(
        Provider provider,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.Kind != ProviderKind.AntigravityOAuth)
        {
            throw new InvalidOperationException("Antigravity OAuth login requires an Antigravity OAuth provider.");
        }
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        var transactionId = Guid.NewGuid().ToString("N");
        IOAuthCallbackListener? listener = null;
        CancellationTokenSource? sessionCancellation = null;
        try
        {
            listener = _listeners.Start(transactionId);
            OAuthLoginOptionsValidator.ValidateRedirectUri(listener.RedirectUri);
            var pkce = PkceChallenge.Create();
            var state = PkceChallenge.CreateState();
            var start = await _provider.StartLoginAsync(
                new OAuthLoginOptions(transactionId, listener.RedirectUri, pkce.CodeChallenge, state, pkce.CodeVerifier),
                cancellationToken).ConfigureAwait(false);
            await _browser.OpenAsync(start.AuthorizationUri, cancellationToken).ConfigureAwait(false);

            sessionCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            sessionCancellation.CancelAfter(timeout);
            var completion = CompleteBrowserLoginAsync(provider, listener, timeout, sessionCancellation.Token);
            var session = new CodexOAuthBrowserLoginSession(start, completion, sessionCancellation);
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

    private async Task<OAuthAccount> CompleteBrowserLoginAsync(
        Provider provider,
        IOAuthCallbackListener listener,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            var callback = await listener.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            var result = await _provider.CompleteLoginAsync(callback, cancellationToken).ConfigureAwait(false);
            return await PersistAsync(provider, result, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<OAuthAccount> PersistAsync(
        Provider provider,
        OAuthLoginResult result,
        CancellationToken cancellationToken)
    {
        var account = new OAuthAccount(
            provider.Id,
            provider.Id,
            OAuthProviderKind.Antigravity,
            result.Identity.EffectiveDisplayName,
            result.Identity.Email,
            result.Identity.SubjectId,
            true,
            OAuthAccountState.Ready,
            result.Tokens.ExpiresAtUtc,
            null,
            DateTimeOffset.UtcNow,
            null,
            null,
            null,
            SerializeMetadata(result.Metadata));
        var credential = new OAuthCredential(
            account.Id,
            _protector.Protect(result.Tokens.AccessToken),
            result.Tokens.RefreshToken is null ? null : _protector.Protect(result.Tokens.RefreshToken),
            result.Tokens.IdToken is null ? null : _protector.Protect(result.Tokens.IdToken),
            result.Tokens.TokenType,
            result.Tokens.ExpiresAtUtc,
            result.Tokens.Scope,
            1);
        await _repository.SaveAsync(account, credential, cancellationToken).ConfigureAwait(false);
        return account;
    }

    private static string SerializeMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return "{}";
        }

        // OAuthAccount.MetadataJson is intentionally non-secret account state only.
        var safe = metadata
            .Where(pair => !pair.Key.Contains("token", StringComparison.OrdinalIgnoreCase) &&
                           !pair.Key.Contains("secret", StringComparison.OrdinalIgnoreCase) &&
                           !pair.Key.Contains("code", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        return JsonSerializer.Serialize(safe);
    }
}
