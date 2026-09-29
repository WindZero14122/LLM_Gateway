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
        await using var session = await StartBrowserLoginAsync(provider, timeout, cancellationToken).ConfigureAwait(false);
        return await session.Completion.ConfigureAwait(false);
    }

    /// <summary>
    /// Starts an authorization-code + PKCE login without blocking the caller
    /// until the browser callback arrives. The returned session owns the
    /// short-lived transaction and can be polled by a local management API.
    /// </summary>
    public async Task<CodexOAuthBrowserLoginSession> StartBrowserLoginAsync(
        Provider provider,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.Kind != ProviderKind.CodexOAuth)
            throw new InvalidOperationException("Codex OAuth login requires a CodexOAuth provider.");
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));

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

    public async Task<CodexOAuthDeviceCodeSession> StartDeviceCodeLoginAsync(
        Provider provider,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.Kind != ProviderKind.CodexOAuth)
            throw new InvalidOperationException("Codex OAuth login requires a CodexOAuth provider.");
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));

        var transactionId = Guid.NewGuid().ToString("N");
        var authorization = await _provider.StartDeviceCodeLoginAsync(cancellationToken).ConfigureAwait(false);
        var verificationUri = authorization.VerificationUriComplete ?? authorization.VerificationUri;
        await _browser.OpenAsync(verificationUri, cancellationToken).ConfigureAwait(false);

        var sessionCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        sessionCancellation.CancelAfter(timeout);
        var instructions = new OAuthDeviceCodeLoginInstructions(
            transactionId,
            authorization.VerificationUri,
            authorization.UserCode,
            authorization.ExpiresAtUtc);
        var completion = CompleteDeviceCodeLoginAsync(provider, authorization, sessionCancellation.Token);
        return new CodexOAuthDeviceCodeSession(instructions, completion, sessionCancellation);
    }

    public async Task<OAuthAccount> LoginWithDeviceCodeAsync(
        Provider provider,
        TimeSpan timeout,
        Action<OAuthDeviceCodeLoginInstructions>? instructionsCallback = null,
        CancellationToken cancellationToken = default)
    {
        await using var session = await StartDeviceCodeLoginAsync(provider, timeout, cancellationToken).ConfigureAwait(false);
        instructionsCallback?.Invoke(session.Instructions);
        return await session.Completion.ConfigureAwait(false);
    }

    private async Task<OAuthAccount> CompleteDeviceCodeLoginAsync(
        Provider provider,
        CodexDeviceCodeAuthorization authorization,
        CancellationToken cancellationToken)
    {
        var result = await _provider.CompleteDeviceCodeLoginAsync(authorization, cancellationToken).ConfigureAwait(false);
        return await PersistAsync(provider, result, cancellationToken).ConfigureAwait(false);
    }

    private async Task<OAuthAccount> PersistAsync(Provider provider, OAuthLoginResult result, CancellationToken cancellationToken)
    {
        var account = new OAuthAccount(provider.Id, provider.Id, OAuthProviderKind.Codex,
            result.Identity.EffectiveDisplayName, result.Identity.Email, result.Identity.SubjectId,
            true, OAuthAccountState.Ready, result.Tokens.ExpiresAtUtc, null, DateTimeOffset.UtcNow,
            null, null, null, SerializeMetadata(result.Metadata, result.Identity.AccountId));
        var credential = new OAuthCredential(account.Id, _protector.Protect(result.Tokens.AccessToken),
            result.Tokens.RefreshToken is null ? null : _protector.Protect(result.Tokens.RefreshToken),
            result.Tokens.IdToken is null ? null : _protector.Protect(result.Tokens.IdToken),
            result.Tokens.TokenType, result.Tokens.ExpiresAtUtc, result.Tokens.Scope, 1);
        await _repository.SaveAsync(account, credential, cancellationToken).ConfigureAwait(false);
        return account;
    }

    private static string SerializeMetadata(
        IReadOnlyDictionary<string, string>? metadata,
        string? chatGptAccountId = null)
    {
        var values = metadata is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(chatGptAccountId))
        {
            values["chatgptAccountId"] = chatGptAccountId;
        }

        if (values.Count == 0) return "{}";
        var safe = values.Where(pair => !pair.Key.Contains("token", StringComparison.OrdinalIgnoreCase) &&
                                        !pair.Key.Contains("secret", StringComparison.OrdinalIgnoreCase) &&
                                        !pair.Key.Contains("code", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        return JsonSerializer.Serialize(safe);
    }
}

/// <summary>Owns a cancellable device-code login until it completes or expires.</summary>
public sealed class CodexOAuthDeviceCodeSession : IAsyncDisposable
{
    private readonly CancellationTokenSource _cancellation;

    internal CodexOAuthDeviceCodeSession(
        OAuthDeviceCodeLoginInstructions instructions,
        Task<OAuthAccount> completion,
        CancellationTokenSource cancellation)
    {
        Instructions = instructions ?? throw new ArgumentNullException(nameof(instructions));
        Completion = completion ?? throw new ArgumentNullException(nameof(completion));
        _cancellation = cancellation ?? throw new ArgumentNullException(nameof(cancellation));
    }

    public OAuthDeviceCodeLoginInstructions Instructions { get; }

    public Task<OAuthAccount> Completion { get; }

    public void Cancel() => _cancellation.Cancel();

    public ValueTask DisposeAsync()
    {
        _cancellation.Cancel();
        _cancellation.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Owns a cancellable browser PKCE login until its loopback callback completes.</summary>
public sealed class CodexOAuthBrowserLoginSession : IAsyncDisposable
{
    private readonly CancellationTokenSource _cancellation;
    private int _disposed;

    internal CodexOAuthBrowserLoginSession(
        OAuthLoginStartResult instructions,
        Task<OAuthAccount> completion,
        CancellationTokenSource cancellation)
    {
        Instructions = instructions ?? throw new ArgumentNullException(nameof(instructions));
        Completion = completion ?? throw new ArgumentNullException(nameof(completion));
        _cancellation = cancellation ?? throw new ArgumentNullException(nameof(cancellation));
    }

    public OAuthLoginStartResult Instructions { get; }

    public Task<OAuthAccount> Completion { get; }

    public void Cancel()
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            _cancellation.Cancel();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cancellation.Cancel();
        try
        {
            await Completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancellation is the expected cleanup path for a dismissed dialog.
        }
        catch
        {
            // The status endpoint exposes the original failure; disposal must not mask it.
        }
        finally
        {
            _cancellation.Dispose();
        }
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

/// <summary>CPA-compatible loopback callback on Antigravity's installed-app port/path.</summary>
public sealed class AntigravityOAuthCallbackListenerFactory : IOAuthCallbackListenerFactory
{
    public const int CallbackPort = 51121;
    public const string CallbackPath = "/oauth-callback";

    public IOAuthCallbackListener Start(string transactionId)
        => LoopbackOAuthCallbackListener.Start(transactionId, CallbackPort, CallbackPath);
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
