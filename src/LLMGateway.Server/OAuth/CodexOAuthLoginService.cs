using System.Diagnostics;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers.Codex;
using LLMGateway.Providers.OAuth;

namespace LLMGateway.Server.OAuth;

/// <summary>Orchestrates browser PKCE login and persists the resulting Codex account.</summary>
public sealed class CodexOAuthLoginService
{
    private readonly CodexOAuthProvider _provider;
    private readonly IOAuthCredentialRepository _repository;
    private readonly IOAuthTokenProtector _protector;
    private readonly IOAuthCallbackListenerFactory _listeners;
    private readonly IOAuthBrowserLauncher _browser;

    public CodexOAuthLoginService(CodexOAuthProvider provider, IOAuthCredentialRepository repository,
        IOAuthTokenProtector protector, IOAuthCallbackListenerFactory listeners, IOAuthBrowserLauncher browser)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _listeners = listeners ?? throw new ArgumentNullException(nameof(listeners));
        _browser = browser ?? throw new ArgumentNullException(nameof(browser));
    }

    public async Task<OAuthAccount> LoginAsync(Provider provider, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.Kind != ProviderKind.CodexOAuth)
            throw new InvalidOperationException("Codex OAuth login requires a CodexOAuth provider.");
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));

        var transactionId = Guid.NewGuid().ToString("N");
        await using var listener = _listeners.Start(transactionId);
        OAuthLoginOptionsValidator.ValidateRedirectUri(listener.RedirectUri);
        var pkce = PkceChallenge.Create();
        var state = PkceChallenge.CreateState();
        var start = await _provider.StartLoginAsync(
            new OAuthLoginOptions(transactionId, listener.RedirectUri, pkce.CodeChallenge, state, pkce.CodeVerifier),
            cancellationToken).ConfigureAwait(false);
        await _browser.OpenAsync(start.AuthorizationUri, cancellationToken).ConfigureAwait(false);
        var callback = await listener.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        var result = await _provider.CompleteLoginAsync(callback, cancellationToken).ConfigureAwait(false);
        return await PersistAsync(provider, result, cancellationToken).ConfigureAwait(false);
    }

    private async Task<OAuthAccount> PersistAsync(Provider provider, OAuthLoginResult result, CancellationToken cancellationToken)
    {
        var account = new OAuthAccount(provider.Id, provider.Id, OAuthProviderKind.Codex,
            result.Identity.EffectiveDisplayName, result.Identity.Email, result.Identity.SubjectId,
            true, OAuthAccountState.Ready, result.Tokens.ExpiresAtUtc, null, DateTimeOffset.UtcNow,
            null, null, null, SerializeMetadata(result.Metadata));
        var credential = new OAuthCredential(account.Id, _protector.Protect(result.Tokens.AccessToken),
            result.Tokens.RefreshToken is null ? null : _protector.Protect(result.Tokens.RefreshToken),
            result.Tokens.IdToken is null ? null : _protector.Protect(result.Tokens.IdToken),
            result.Tokens.TokenType, result.Tokens.ExpiresAtUtc, result.Tokens.Scope, 1);
        await _repository.SaveAsync(account, credential, cancellationToken).ConfigureAwait(false);
        return account;
    }

    private static string SerializeMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0) return "{}";
        var safe = metadata.Where(pair => !pair.Key.Contains("token", StringComparison.OrdinalIgnoreCase) &&
                                          !pair.Key.Contains("secret", StringComparison.OrdinalIgnoreCase) &&
                                          !pair.Key.Contains("code", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        return JsonSerializer.Serialize(safe);
    }
}

public interface IOAuthCallbackListenerFactory
{
    IOAuthCallbackListener Start(string transactionId);
}

public sealed class LoopbackOAuthCallbackListenerFactory : IOAuthCallbackListenerFactory
{
    public IOAuthCallbackListener Start(string transactionId) => LoopbackOAuthCallbackListener.Start(transactionId);
}

public interface IOAuthBrowserLauncher
{
    Task OpenAsync(Uri authorizationUri, CancellationToken cancellationToken = default);
}

public sealed class SystemOAuthBrowserLauncher : IOAuthBrowserLauncher
{
    public Task OpenAsync(Uri authorizationUri, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authorizationUri);
        Process.Start(new ProcessStartInfo { FileName = authorizationUri.ToString(), UseShellExecute = true });
        return Task.CompletedTask;
    }
}

public sealed class OAuthLoginOptionsValidator
{
    public static void ValidateRedirectUri(Uri redirectUri)
    {
        ArgumentNullException.ThrowIfNull(redirectUri);
        if (!redirectUri.IsLoopback || !string.Equals(redirectUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("OAuth redirect URI must be an HTTP loopback URI.", nameof(redirectUri));
    }
}

internal sealed class OAuthLoginOptionsValidatorAnchor { }

