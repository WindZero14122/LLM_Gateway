using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Providers.Codex;

/// <summary>Codex OAuth authorization-code exchange and identity client.</summary>
public sealed class CodexOAuthClient
{
    private readonly HttpClient _httpClient;
    private readonly CodexOAuthOptions _options;

    public CodexOAuthOptions Options => _options;

    public CodexOAuthClient(HttpClient httpClient, CodexOAuthOptions options)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public Uri BuildAuthorizationUri(string state, string codeChallenge, Uri redirectUri)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(codeChallenge);
        ArgumentNullException.ThrowIfNull(redirectUri);

        var query = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = _options.ClientId,
            ["redirect_uri"] = redirectUri.ToString(),
            ["scope"] = _options.Scope,
            ["state"] = state,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256"
        };
        var builder = new UriBuilder(_options.AuthorizationEndpoint)
        {
            Query = string.Join("&", query.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"))
        };
        return builder.Uri;
    }

    public async Task<OAuthTokenSet> ExchangeCodeAsync(string code, string codeVerifier, Uri redirectUri, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(codeVerifier);
        ArgumentNullException.ThrowIfNull(redirectUri);

        using var request = new HttpRequestMessage(HttpMethod.Post, _options.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["client_id"] = _options.ClientId,
                ["redirect_uri"] = redirectUri.ToString(),
                ["code_verifier"] = codeVerifier
            })
        };
        if (!string.IsNullOrWhiteSpace(_options.ClientSecret))
        {
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["client_id"] = _options.ClientId,
                ["client_secret"] = _options.ClientSecret,
                ["redirect_uri"] = redirectUri.ToString(),
                ["code_verifier"] = codeVerifier
            });
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ParseTokenSetAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<OAuthTokenSet> RefreshAsync(string refreshToken, string? scope = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(refreshToken);
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = _options.ClientId
        };
        if (!string.IsNullOrWhiteSpace(_options.ClientSecret)) form["client_secret"] = _options.ClientSecret;
        if (!string.IsNullOrWhiteSpace(scope)) form["scope"] = scope;

        using var response = await _httpClient.PostAsync(_options.TokenEndpoint, new FormUrlEncodedContent(form), cancellationToken).ConfigureAwait(false);
        return await ParseTokenSetAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<OAuthIdentity> GetIdentityAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        if (_options.UserInfoEndpoint is null)
        {
            throw new OAuthTokenException("codex_identity_endpoint_missing", "The Codex identity endpoint is not configured.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, _options.UserInfoEndpoint);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new OAuthTokenException("codex_identity_failed", "The Codex identity request failed.");
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var root = document.RootElement;
        var subject = root.TryGetProperty("sub", out var sub) ? sub.GetString() : null;
        if (string.IsNullOrWhiteSpace(subject)) throw new OAuthTokenException("codex_identity_invalid", "The Codex identity response is invalid.");
        return new OAuthIdentity(subject, GetString(root, "email"), GetString(root, "name"));
    }

    private static async Task<OAuthTokenSet> ParseTokenSetAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var code = TryReadErrorCode(body) ?? $"codex_token_http_{(int)response.StatusCode}";
            throw new OAuthTokenException(code, "The Codex token request failed.");
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var access = GetString(root, "access_token");
            if (string.IsNullOrWhiteSpace(access)) throw new JsonException();
            var expires = root.TryGetProperty("expires_in", out var expiresElement) && expiresElement.TryGetInt64(out var seconds)
                ? DateTimeOffset.UtcNow.AddSeconds(seconds)
                : DateTimeOffset.UtcNow.AddMinutes(30);
            return new OAuthTokenSet(access, GetString(root, "refresh_token"), GetString(root, "id_token"), GetString(root, "token_type") ?? "Bearer", expires, GetString(root, "scope"));
        }
        catch (JsonException exception)
        {
            throw new OAuthTokenException("codex_token_response_invalid", "The Codex token response is invalid.") { Source = exception.Source };
        }
    }

    private static string? TryReadErrorCode(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return GetString(document.RootElement, "error") ?? GetString(document.RootElement, "error_code");
        }
        catch (JsonException) { return null; }
    }

    private static string? GetString(JsonElement root, string property)
        => root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
