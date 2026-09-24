using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LLMGateway.Infrastructure.ToDo;

/// <summary>
/// Optional public-client OAuth 2.0 authorization-code + PKCE flow for Microsoft To Do.
/// Tokens are returned only in memory; this class has no cookie jar, logging, or storage.
/// </summary>
public sealed class MicrosoftToDoOAuthClient : IMicrosoftToDoOAuthClient
{
    private static readonly Uri AuthorizationEndpoint = new(
        "https://login.microsoftonline.com/common/oauth2/v2.0/authorize");
    private static readonly Uri TokenEndpoint = new(
        "https://login.microsoftonline.com/common/oauth2/v2.0/token");
    private static readonly string[] DelegatedScopes = ["offline_access", "User.Read", "Tasks.ReadWrite"];
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultAuthorizationTimeout = TimeSpan.FromMinutes(5);
    private const int MaxResponseBytes = 1024 * 1024;
    private const int MaxCallbackRequestBytes = 16 * 1024;
    private const string CallbackPath = "/oauth/callback/";
    private const int MaxTokenLifetimeSeconds = 365 * 24 * 60 * 60;

    private readonly HttpClient _httpClient;
    private readonly Func<Uri, CancellationToken, Task> _browserLauncher;
    private readonly TimeSpan _requestTimeout;
    private readonly TimeSpan _authorizationTimeout;
    private bool _disposed;

    public MicrosoftToDoOAuthClient(
        HttpMessageHandler? httpMessageHandler = null,
        Func<Uri, CancellationToken, Task>? browserLauncher = null,
        TimeSpan? requestTimeout = null,
        TimeSpan? authorizationTimeout = null)
    {
        _httpClient = new HttpClient(httpMessageHandler ?? new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false
        }, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _browserLauncher = browserLauncher ?? LaunchSystemBrowserAsync;
        _requestTimeout = ValidateTimeout(requestTimeout ?? DefaultRequestTimeout, nameof(requestTimeout));
        _authorizationTimeout = ValidateTimeout(authorizationTimeout ?? DefaultAuthorizationTimeout, nameof(authorizationTimeout));
    }

    /// <summary>Opens the system browser, receives a loopback callback, and exchanges its code.</summary>
    public async Task<MicrosoftToDoOAuthTokens> AuthorizeAsync(
        string clientId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ValidateClientId(clientId);

        using var callbackListener = LoopbackCallbackListener.Start();
        using var authorizationTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        authorizationTimeout.CancelAfter(_authorizationTimeout);

        var state = CreateRandomUrlSafeValue(32);
        var verifier = CreateCodeVerifier();
        var challenge = CreateCodeChallenge(verifier);
        var authorizationUri = BuildAuthorizationUri(clientId, callbackListener.RedirectUri, state, challenge);

        await _browserLauncher(authorizationUri, authorizationTimeout.Token).ConfigureAwait(false);
        var code = await callbackListener.WaitForAuthorizationCodeAsync(state, authorizationTimeout.Token).ConfigureAwait(false);
        return await ExchangeAuthorizationCodeAsync(
            clientId,
            code,
            verifier,
            callbackListener.RedirectUri,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Exchanges a previously received authorization code using its original PKCE verifier and redirect URI.</summary>
    public Task<MicrosoftToDoOAuthTokens> ExchangeAuthorizationCodeAsync(
        string clientId,
        string authorizationCode,
        string codeVerifier,
        Uri redirectUri,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ValidateClientId(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizationCode);
        ValidateCodeVerifier(codeVerifier);
        ValidateRedirectUri(redirectUri);

        var form = BuildAuthorizationCodeForm(clientId, authorizationCode, redirectUri, codeVerifier);
        return SendTokenRequestAsync(form, previousRefreshToken: null, cancellationToken);
    }

    /// <summary>Exchanges a refresh token. The existing refresh token is retained in the returned value if Microsoft omits rotation.</summary>
    public Task<MicrosoftToDoOAuthTokens> RefreshAsync(
        string clientId,
        string refreshToken,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ValidateClientId(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(refreshToken);
        if (refreshToken.Length > 16 * 1024)
        {
            throw new ArgumentException("The refresh token exceeds the supported size limit.", nameof(refreshToken));
        }

        return SendTokenRequestAsync(BuildRefreshTokenForm(clientId, refreshToken), refreshToken, cancellationToken);
    }

    /// <summary>Creates the authorization URL. Exposed so callers/tests can inspect the public-client request.</summary>
    public static Uri BuildAuthorizationUri(string clientId, Uri redirectUri, string state, string codeChallenge)
    {
        ValidateClientId(clientId);
        ValidateRedirectUri(redirectUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(state);
        ValidateCodeChallenge(codeChallenge);

        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["client_id"] = clientId,
            ["response_type"] = "code",
            ["redirect_uri"] = redirectUri.AbsoluteUri,
            ["response_mode"] = "query",
            ["scope"] = string.Join(' ', DelegatedScopes),
            ["state"] = state,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256"
        };
        return new Uri(AuthorizationEndpoint.AbsoluteUri + "?" + EncodeForm(values), UriKind.Absolute);
    }

    /// <summary>Creates the authorization-code form body; it deliberately has no client_secret.</summary>
    public static FormUrlEncodedContent BuildAuthorizationCodeForm(
        string clientId,
        string authorizationCode,
        Uri redirectUri,
        string codeVerifier)
    {
        ValidateClientId(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizationCode);
        ValidateRedirectUri(redirectUri);
        ValidateCodeVerifier(codeVerifier);

        return new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "authorization_code",
            ["code"] = authorizationCode,
            ["redirect_uri"] = redirectUri.AbsoluteUri,
            ["code_verifier"] = codeVerifier,
            ["scope"] = string.Join(' ', DelegatedScopes)
        });
    }

    /// <summary>Creates the refresh-token form body; it deliberately has no client_secret.</summary>
    public static FormUrlEncodedContent BuildRefreshTokenForm(string clientId, string refreshToken)
    {
        ValidateClientId(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(refreshToken);
        if (refreshToken.Length > 16 * 1024)
        {
            throw new ArgumentException("The refresh token exceeds the supported size limit.", nameof(refreshToken));
        }

        return new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["scope"] = string.Join(' ', DelegatedScopes)
        });
    }

    /// <summary>Creates an RFC 7636 verifier using 32 cryptographically random bytes.</summary>
    public static string CreateCodeVerifier() => CreateRandomUrlSafeValue(32);

    /// <summary>Returns the RFC 7636 S256 challenge for a verifier.</summary>
    public static string CreateCodeChallenge(string verifier)
    {
        ValidateCodeVerifier(verifier);
        var digest = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Base64UrlEncode(digest);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _httpClient.Dispose();
    }

    private async Task<MicrosoftToDoOAuthTokens> SendTokenRequestAsync(
        FormUrlEncodedContent form,
        string? previousRefreshToken,
        CancellationToken cancellationToken)
    {
        using (form)
        using (var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint) { Content = form })
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(_requestTimeout);
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            var payload = await ReadBoundedResponseAsync(response, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"Microsoft identity token request failed with HTTP {(int)response.StatusCode}.",
                    null,
                    response.StatusCode);
            }

            return ParseTokenResponse(payload, previousRefreshToken);
        }
    }

    private static async Task<byte[]> ReadBoundedResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > MaxResponseBytes)
        {
            throw new InvalidDataException($"Microsoft identity response exceeded the {MaxResponseBytes}-byte limit.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var remaining = MaxResponseBytes + 1 - (int)output.Length;
            if (remaining <= 0)
            {
                throw new InvalidDataException($"Microsoft identity response exceeded the {MaxResponseBytes}-byte limit.");
            }

            var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return output.ToArray();
            }

            output.Write(buffer, 0, read);
            if (output.Length > MaxResponseBytes)
            {
                throw new InvalidDataException($"Microsoft identity response exceeded the {MaxResponseBytes}-byte limit.");
            }
        }
    }

    private static MicrosoftToDoOAuthTokens ParseTokenResponse(byte[] payload, string? previousRefreshToken)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            var accessToken = GetString(root, "access_token");
            var returnedRefreshToken = GetString(root, "refresh_token");
            var refreshToken = string.IsNullOrWhiteSpace(returnedRefreshToken) ? previousRefreshToken : returnedRefreshToken;
            var tokenType = GetString(root, "token_type");
            var scope = GetString(root, "scope");
            if (string.IsNullOrWhiteSpace(accessToken)
                || string.IsNullOrWhiteSpace(refreshToken)
                || !string.Equals(tokenType, "Bearer", StringComparison.OrdinalIgnoreCase)
                || !root.TryGetProperty("expires_in", out var expiresElement)
                || !expiresElement.TryGetInt32(out var expiresIn)
                || expiresIn is <= 0 or > MaxTokenLifetimeSeconds)
            {
                throw new InvalidDataException("Microsoft identity returned an incomplete or invalid token response.");
            }

            return new MicrosoftToDoOAuthTokens(
                accessToken,
                refreshToken,
                DateTimeOffset.UtcNow.AddSeconds(expiresIn),
                scope);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Microsoft identity returned an invalid token response.", exception);
        }
    }

    private static string? GetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string CreateRandomUrlSafeValue(int byteCount)
    {
        var random = RandomNumberGenerator.GetBytes(byteCount);
        return Base64UrlEncode(random);
    }

    private static string Base64UrlEncode(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static async Task LaunchSystemBrowserAsync(Uri uri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static string EncodeForm(IEnumerable<KeyValuePair<string, string>> values) =>
        string.Join('&', values.Select(pair =>
            $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));

    private static void ValidateClientId(string clientId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        if (clientId.Length > 256 || clientId.Any(char.IsControl))
        {
            throw new ArgumentException("The Microsoft public-client ID is invalid.", nameof(clientId));
        }
    }

    private static void ValidateRedirectUri(Uri redirectUri)
    {
        ArgumentNullException.ThrowIfNull(redirectUri);
        var loopbackHost = string.Equals(redirectUri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
                           || IPAddress.TryParse(redirectUri.Host, out var address) && IPAddress.IsLoopback(address);
        if (!loopbackHost
            || redirectUri.Scheme != Uri.UriSchemeHttp
            || redirectUri.IsDefaultPort
            || redirectUri.Port is < 1 or > 65535
            || !string.Equals(redirectUri.AbsolutePath, CallbackPath, StringComparison.Ordinal)
            || !string.IsNullOrEmpty(redirectUri.UserInfo)
            || !string.IsNullOrEmpty(redirectUri.Query)
            || !string.IsNullOrEmpty(redirectUri.Fragment))
        {
            throw new ArgumentException("The redirect URI must be an HTTP loopback callback at /oauth/callback/.", nameof(redirectUri));
        }
    }

    private static void ValidateCodeVerifier(string verifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verifier);
        if (verifier.Length is < 43 or > 128
            || verifier.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '.' or '_' or '~')))
        {
            throw new ArgumentException("The PKCE code verifier is invalid.", nameof(verifier));
        }
    }

    private static void ValidateCodeChallenge(string challenge)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(challenge);
        if (challenge.Length != 43 || challenge.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_')))
        {
            throw new ArgumentException("The PKCE code challenge is invalid.", nameof(challenge));
        }
    }

    private static TimeSpan ValidateTimeout(TimeSpan timeout, string parameterName)
    {
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromHours(1))
        {
            throw new ArgumentOutOfRangeException(parameterName, "Timeout must be greater than zero and no longer than one hour.");
        }

        return timeout;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private sealed class LoopbackCallbackListener : IDisposable
    {
        private readonly TcpListener _ipv4;
        private readonly TcpListener _ipv6;

        private LoopbackCallbackListener(TcpListener ipv4, TcpListener ipv6, Uri redirectUri)
        {
            _ipv4 = ipv4;
            _ipv6 = ipv6;
            RedirectUri = redirectUri;
        }

        public Uri RedirectUri { get; }

        public static LoopbackCallbackListener Start()
        {
            for (var attempt = 0; attempt < 8; attempt++)
            {
                TcpListener? ipv6 = null;
                TcpListener? ipv4 = null;
                try
                {
                    ipv6 = new TcpListener(IPAddress.IPv6Loopback, 0);
                    ipv6.Server.DualMode = false;
                    ipv6.Start(1);
                    var port = ((IPEndPoint)ipv6.LocalEndpoint).Port;

                    ipv4 = new TcpListener(IPAddress.Loopback, port);
                    ipv4.Start(1);
                    var redirect = new UriBuilder(Uri.UriSchemeHttp, "localhost", port, CallbackPath).Uri;
                    return new LoopbackCallbackListener(ipv4, ipv6, redirect);
                }
                catch (SocketException)
                {
                    ipv4?.Stop();
                    ipv6?.Stop();
                }
                catch
                {
                    ipv4?.Stop();
                    ipv6?.Stop();
                    throw;
                }
            }

            throw new IOException("Could not reserve a dynamic localhost callback port.");
        }

        public async Task<string> WaitForAuthorizationCodeAsync(string expectedState, CancellationToken cancellationToken)
        {
            var acceptIpv4 = _ipv4.AcceptTcpClientAsync(cancellationToken).AsTask();
            var acceptIpv6 = _ipv6.AcceptTcpClientAsync(cancellationToken).AsTask();
            while (true)
            {
                var accepted = await Task.WhenAny(acceptIpv4, acceptIpv6).ConfigureAwait(false);
                using var client = await accepted.ConfigureAwait(false);

                var callback = await ReadCallbackAsync(client, cancellationToken).ConfigureAwait(false);
                if (callback is null)
                {
                    WriteCallbackResponse(client, HttpStatusCode.BadRequest, "Sign-in response not accepted", "This sign-in response was not accepted. You can close this tab.");
                    // A malformed or forged request must not consume the real callback opportunity.
                    if (ReferenceEquals(accepted, acceptIpv4))
                    {
                        acceptIpv4 = _ipv4.AcceptTcpClientAsync(cancellationToken).AsTask();
                    }
                    else
                    {
                        acceptIpv6 = _ipv6.AcceptTcpClientAsync(cancellationToken).AsTask();
                    }

                    continue;
                }

                if (!TryGetSingle(callback.Query, "state", out var suppliedState)
                    || !FixedTimeEquals(expectedState, suppliedState))
                {
                    WriteCallbackResponse(client, HttpStatusCode.BadRequest, "Sign-in response not accepted", "The sign-in response could not be verified. You can close this tab.");
                    if (ReferenceEquals(accepted, acceptIpv4))
                    {
                        acceptIpv4 = _ipv4.AcceptTcpClientAsync(cancellationToken).AsTask();
                    }
                    else
                    {
                        acceptIpv6 = _ipv6.AcceptTcpClientAsync(cancellationToken).AsTask();
                    }

                    continue;
                }

                if (TryGetSingle(callback.Query, "error", out _))
                {
                    WriteCallbackResponse(client, HttpStatusCode.OK, "Sign-in cancelled", "Sign-in was not completed. You can close this tab and return to the app.");
                    throw new InvalidOperationException("Microsoft account sign-in was not completed.");
                }

                if (!TryGetSingle(callback.Query, "code", out var code) || string.IsNullOrWhiteSpace(code) || code.Length > 8192)
                {
                    WriteCallbackResponse(client, HttpStatusCode.BadRequest, "Sign-in response not accepted", "The sign-in response was incomplete. You can close this tab.");
                    if (ReferenceEquals(accepted, acceptIpv4))
                    {
                        acceptIpv4 = _ipv4.AcceptTcpClientAsync(cancellationToken).AsTask();
                    }
                    else
                    {
                        acceptIpv6 = _ipv6.AcceptTcpClientAsync(cancellationToken).AsTask();
                    }

                    continue;
                }

                WriteCallbackResponse(client, HttpStatusCode.OK, "Sign-in complete", "Sign-in completed. You can close this tab and return to the app.");
                Dispose();
                return code;
            }
        }

        public void Dispose()
        {
            _ipv4.Stop();
            _ipv6.Stop();
        }

        private static async Task<CallbackRequest?> ReadCallbackAsync(TcpClient client, CancellationToken cancellationToken)
        {
            var stream = client.GetStream();
            var bytes = new byte[MaxCallbackRequestBytes];
            var length = 0;
            using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                while (length < bytes.Length)
                {
                    var read = await stream.ReadAsync(bytes.AsMemory(length, Math.Min(1024, bytes.Length - length)), requestTimeout.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        return null;
                    }

                    length += read;
                    var headerEnd = FindHeaderEnd(bytes.AsSpan(0, length));
                    if (headerEnd < 0)
                    {
                        continue;
                    }

                    var headerText = Encoding.ASCII.GetString(bytes, 0, headerEnd);
                    var requestLineEnd = headerText.IndexOf("\r\n", StringComparison.Ordinal);
                    if (requestLineEnd <= 0)
                    {
                        return null;
                    }

                    var requestLine = headerText[..requestLineEnd].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (requestLine.Length != 3 || !string.Equals(requestLine[0], "GET", StringComparison.Ordinal))
                    {
                        return null;
                    }

                    if (!Uri.TryCreate(new Uri("http://localhost/"), requestLine[1], out var target)
                        || !string.Equals(target.AbsolutePath, CallbackPath, StringComparison.Ordinal)
                        || target.UserInfo.Length != 0)
                    {
                        return null;
                    }

                    return new CallbackRequest(target.Query);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            return null;
        }

        private static int FindHeaderEnd(ReadOnlySpan<byte> bytes)
        {
            for (var index = 3; index < bytes.Length; index++)
            {
                if (bytes[index - 3] == '\r' && bytes[index - 2] == '\n' && bytes[index - 1] == '\r' && bytes[index] == '\n')
                {
                    return index - 3;
                }
            }

            return -1;
        }

        private static void WriteCallbackResponse(TcpClient client, HttpStatusCode statusCode, string title, string message)
        {
            var body = Encoding.UTF8.GetBytes(
                "<!doctype html><html><head><meta charset=\"utf-8\"><title>" + title +
                "</title></head><body><h1>" + title + "</h1><p>" + message + "</p></body></html>");
            var header = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {(int)statusCode} {ReasonPhrase(statusCode)}\r\n" +
                "Content-Type: text/html; charset=utf-8\r\n" +
                "Cache-Control: no-store\r\n" +
                "Pragma: no-cache\r\n" +
                "X-Content-Type-Options: nosniff\r\n" +
                "Content-Security-Policy: default-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'\r\n" +
                "Referrer-Policy: no-referrer\r\n" +
                "Connection: close\r\n" +
                $"Content-Length: {body.Length}\r\n\r\n");
            try
            {
                var stream = client.GetStream();
                stream.Write(header);
                stream.Write(body);
                stream.Flush();
            }
            catch (IOException)
            {
                // The browser may close before the short, static completion page is written.
            }
            catch (SocketException)
            {
                // No authorization data is included in this response.
            }
        }

        private static string ReasonPhrase(HttpStatusCode statusCode) => statusCode switch
        {
            HttpStatusCode.OK => "OK",
            HttpStatusCode.BadRequest => "Bad Request",
            _ => "Error"
        };

        private static bool TryGetSingle(string query, string name, out string value)
        {
            value = string.Empty;
            if (query.Length < 2 || query[0] != '?')
            {
                return false;
            }

            var matches = 0;
            foreach (var pair in query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = pair.IndexOf('=');
                var key = DecodeQueryPart(separator < 0 ? pair : pair[..separator]);
                if (!string.Equals(key, name, StringComparison.Ordinal))
                {
                    continue;
                }

                if (++matches != 1)
                {
                    return false;
                }

                value = DecodeQueryPart(separator < 0 ? string.Empty : pair[(separator + 1)..]);
            }

            return matches == 1;
        }

        private static string DecodeQueryPart(string value) =>
            Uri.UnescapeDataString(value.Replace('+', ' '));

        private static bool FixedTimeEquals(string expected, string actual)
        {
            var expectedBytes = Encoding.UTF8.GetBytes(expected);
            var actualBytes = Encoding.UTF8.GetBytes(actual);
            return expectedBytes.Length == actualBytes.Length
                   && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
        }

        private sealed record CallbackRequest(string Query);
    }
}
