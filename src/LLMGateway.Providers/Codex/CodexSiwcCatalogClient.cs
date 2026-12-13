using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LLMGateway.Providers.Codex;

/// <summary>Standalone Sign in with ChatGPT (SIWC) transport for account-scoped model catalogs.</summary>
public sealed class CodexSiwcCatalogClient
{
    public const string AuthorizationEndpoint = "https://auth.openai.com/api/accounts/authorize";
    public const string TokenEndpoint = "https://auth.openai.com/api/accounts/oauth/token";
    public const string ModelsEndpoint = "https://api.openai.com/v1/models";
    public const string DefaultJwksEndpoint = "https://auth.openai.com/.well-known/jwks.json";
    public const string Resource = "https://api.openai.com/v1";
    public const string RequiredScope = "chatgpt.tokens.use.direct";
    public const string RequestedScope = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
    public const string DynamicRegistrationClientId = "dynamic_agent_client";

    private static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(5);
    private readonly HttpClient _httpClient;
    private readonly Uri _jwksEndpoint;
    private readonly TimeProvider _timeProvider;

    public CodexSiwcCatalogClient(HttpClient httpClient, Uri? jwksEndpoint = null, TimeProvider? timeProvider = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _jwksEndpoint = jwksEndpoint ?? new Uri(DefaultJwksEndpoint);
        if (!_jwksEndpoint.IsAbsoluteUri || _jwksEndpoint.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("The JWKS endpoint must be an absolute HTTPS URI.", nameof(jwksEndpoint));
        }
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Creates a first-registration or returning-registration SIWC authorization URI.</summary>
    public static Uri BuildAuthorizationUri(
        string extAgentHostId,
        Uri redirectUri,
        string state,
        string nonce,
        string codeChallenge,
        string? issuedClientId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extAgentHostId);
        ArgumentNullException.ThrowIfNull(redirectUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(nonce);
        ArgumentException.ThrowIfNullOrWhiteSpace(codeChallenge);

        var firstRegistration = string.IsNullOrWhiteSpace(issuedClientId);
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["client_id"] = firstRegistration ? DynamicRegistrationClientId : issuedClientId!.Trim(),
            ["ext_agent_host_id"] = extAgentHostId,
            ["response_type"] = "code",
            ["redirect_uri"] = redirectUri.AbsoluteUri,
            ["scope"] = RequestedScope,
            ["state"] = state,
            ["nonce"] = nonce,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            ["resource"] = Resource
        };
        if (firstRegistration)
        {
            parameters["agent_name_hint"] = "LLM Gateway";
        }

        var query = string.Join("&", parameters.Select(pair =>
            $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
        return new UriBuilder(AuthorizationEndpoint) { Query = query }.Uri;
    }

    /// <summary>Exchanges a SIWC code and validates the returned direct-use grant and ID token.</summary>
    public async Task<CodexSiwcLoginResult> ExchangeCodeAsync(
        string code,
        string issuedClientId,
        string codeVerifier,
        Uri redirectUri,
        string expectedNonce,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(issuedClientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(codeVerifier);
        ArgumentNullException.ThrowIfNull(redirectUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedNonce);

        var form = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = issuedClientId,
            ["code"] = code,
            ["code_verifier"] = codeVerifier,
            ["redirect_uri"] = redirectUri.AbsoluteUri,
            ["resource"] = Resource
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(form)
        };
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var tokens = await ReadTokenResponseAsync(response, requireDirectScope: true, cancellationToken).ConfigureAwait(false);
        var identity = await ValidateIdTokenAsync(tokens.IdToken!, issuedClientId, expectedNonce, cancellationToken).ConfigureAwait(false);
        return new CodexSiwcLoginResult(issuedClientId, identity, tokens);
    }

    /// <summary>Refreshes a SIWC grant; scope is intentionally omitted to retain the original grant.</summary>
    public async Task<CodexSiwcTokenSet> RefreshAsync(
        string issuedClientId,
        string refreshToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuedClientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(refreshToken);

        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = issuedClientId,
                ["refresh_token"] = refreshToken,
                ["resource"] = Resource
            })
        };
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadTokenResponseAsync(response, requireDirectScope: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the SIWC model catalog using the account's bearer token.</summary>
    public async Task<IReadOnlyList<CodexSiwcModel>> GetModelsAsync(
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, ModelsEndpoint);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw HttpFailure("siwc_models", response.StatusCode);
        }

        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            if (!document.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
            {
                throw new CodexSiwcException("siwc_models_invalid", "The SIWC model catalog response is invalid.");
            }

            var result = new List<CodexSiwcModel>();
            foreach (var model in models.EnumerateArray())
            {
                if (model.ValueKind != JsonValueKind.Object ||
                    !string.Equals(ReadString(model, "visibility"), "list", StringComparison.Ordinal) ||
                    (model.TryGetProperty("supported_in_api", out var supported) && supported.ValueKind == JsonValueKind.False))
                {
                    continue;
                }

                var slug = ReadString(model, "slug");
                if (string.IsNullOrWhiteSpace(slug)) continue;
                var displayName = ReadString(model, "display_name");
                result.Add(new CodexSiwcModel(slug, string.IsNullOrWhiteSpace(displayName) ? slug : displayName));
            }
            return result;
        }
        catch (JsonException)
        {
            throw new CodexSiwcException("siwc_models_invalid", "The SIWC model catalog response is invalid.");
        }
    }

    private async Task<CodexSiwcIdentity> ValidateIdTokenAsync(
        string idToken,
        string expectedAudience,
        string expectedNonce,
        CancellationToken cancellationToken)
    {
        var segments = idToken.Split('.');
        if (segments.Length != 3)
        {
            throw InvalidIdToken();
        }

        try
        {
            using var headerDocument = JsonDocument.Parse(DecodeBase64Url(segments[0]));
            var header = headerDocument.RootElement;
            if (!string.Equals(ReadString(header, "alg"), "RS256", StringComparison.Ordinal))
            {
                throw InvalidIdToken();
            }
            var keyId = ReadString(header, "kid");
            if (string.IsNullOrWhiteSpace(keyId)) throw InvalidIdToken();

            using var payloadDocument = JsonDocument.Parse(DecodeBase64Url(segments[1]));
            var payload = payloadDocument.RootElement;
            var keys = await ReadJwksAsync(cancellationToken).ConfigureAwait(false);
            var key = FindRsaKey(keys, keyId);
            var modulus = ReadString(key, "n");
            var exponent = ReadString(key, "e");
            if (string.IsNullOrWhiteSpace(modulus) || string.IsNullOrWhiteSpace(exponent)) throw InvalidIdToken();

            using var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters
            {
                Modulus = DecodeBase64Url(modulus),
                Exponent = DecodeBase64Url(exponent)
            });
            var signedData = Encoding.ASCII.GetBytes(segments[0] + "." + segments[1]);
            if (!rsa.VerifyData( signedData, DecodeBase64Url(segments[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            {
                throw InvalidIdToken();
            }

            ValidateClaims(payload, expectedAudience, expectedNonce, _timeProvider.GetUtcNow());
            return new CodexSiwcIdentity(
                ReadString(payload, "sub")!,
                ReadString(payload, "email"),
                ReadString(payload, "name"));
        }
        catch (CodexSiwcException)
        {
            throw;
        }
        catch (Exception exception) when (exception is JsonException or FormatException or CryptographicException or ArgumentException or OverflowException)
        {
            throw InvalidIdToken();
        }
    }

    private async Task<JsonElement> ReadJwksAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _jwksEndpoint);
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw HttpFailure("siwc_jwks", response.StatusCode);
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            if (!document.RootElement.TryGetProperty("keys", out var keys) || keys.ValueKind != JsonValueKind.Array)
            {
                throw InvalidIdToken();
            }
            return keys.Clone();
        }
        catch (JsonException)
        {
            throw InvalidIdToken();
        }
    }

    private static JsonElement FindRsaKey(JsonElement keys, string keyId)
    {
        foreach (var key in keys.EnumerateArray())
        {
            if (key.ValueKind != JsonValueKind.Object ||
                !string.Equals(ReadString(key, "kid"), keyId, StringComparison.Ordinal) ||
                !string.Equals(ReadString(key, "kty"), "RSA", StringComparison.Ordinal) ||
                (ReadString(key, "alg") is { } algorithm && !string.Equals(algorithm, "RS256", StringComparison.Ordinal)) ||
                (ReadString(key, "use") is { } usage && !string.Equals(usage, "sig", StringComparison.Ordinal)))
            {
                continue;
            }
            return key;
        }
        throw InvalidIdToken();
    }

    private static void ValidateClaims(JsonElement payload, string expectedAudience, string expectedNonce, DateTimeOffset now)
    {
        var subject = ReadString(payload, "sub");
        var issuer = ReadString(payload, "iss");
        var nonce = ReadString(payload, "nonce");
        if (string.IsNullOrWhiteSpace(subject) ||
            !string.Equals(issuer, "https://auth.openai.com", StringComparison.Ordinal) ||
            !string.Equals(nonce, expectedNonce, StringComparison.Ordinal) ||
            !HasAudience(payload, expectedAudience) ||
            !TryReadUnixTime(payload, "exp", out var expiresAt) ||
            !TryReadUnixTime(payload, "iat", out var issuedAt) ||
            expiresAt <= now - ClockTolerance ||
            issuedAt > now + ClockTolerance ||
            expiresAt <= issuedAt)
        {
            throw InvalidIdToken();
        }

        if (payload.TryGetProperty("nbf", out _) &&
            (!TryReadUnixTime(payload, "nbf", out var notBefore) || notBefore > now + ClockTolerance))
        {
            throw InvalidIdToken();
        }
    }

    private async Task<CodexSiwcTokenSet> ReadTokenResponseAsync(
        HttpResponseMessage response,
        bool requireDirectScope,
        CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode) throw HttpFailure("siwc_token", response.StatusCode);
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var root = document.RootElement;
            var accessToken = ReadString(root, "access_token");
            var refreshToken = ReadString(root, "refresh_token");
            var idToken = ReadString(root, "id_token");
            var tokenType = ReadString(root, "token_type") ?? "Bearer";
            var scope = ReadString(root, "scope");
            var missingDirectScope = (requireDirectScope || scope is not null) && !HasScope(scope, RequiredScope);
            if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(refreshToken) ||
                (requireDirectScope && string.IsNullOrWhiteSpace(idToken)) ||
                !string.Equals(tokenType, "Bearer", StringComparison.OrdinalIgnoreCase) ||
                !root.TryGetProperty("expires_in", out var expiresElement) ||
                !expiresElement.TryGetInt64(out var expiresIn) || expiresIn <= 0 ||
                missingDirectScope)
            {
                throw new CodexSiwcException(
                    missingDirectScope ? "siwc_direct_scope_missing" : "siwc_token_invalid",
                    missingDirectScope
                        ? "The SIWC token response did not grant direct ChatGPT plan usage."
                        : "The SIWC token response is missing required token fields.");
            }

            return new CodexSiwcTokenSet(
                accessToken,
                refreshToken,
                idToken,
                tokenType,
                _timeProvider.GetUtcNow().AddSeconds(expiresIn),
                scope);
        }
        catch (JsonException)
        {
            throw new CodexSiwcException("siwc_token_invalid", "The SIWC token response is invalid.");
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new CodexSiwcException("siwc_token_invalid", "The SIWC token response is invalid.");
        }
    }

    private static bool HasAudience(JsonElement payload, string expectedAudience)
    {
        if (!payload.TryGetProperty("aud", out var audience)) return false;
        var authorizedAudience = audience.ValueKind switch
        {
            JsonValueKind.String => string.Equals(audience.GetString(), expectedAudience, StringComparison.Ordinal),
            JsonValueKind.Array => HasExpectedArrayAudience(payload, audience, expectedAudience),
            _ => false
        };
        if (!authorizedAudience) return false;

        return !payload.TryGetProperty("azp", out var optionalAuthorizedParty) ||
               optionalAuthorizedParty.ValueKind == JsonValueKind.String &&
               string.Equals(optionalAuthorizedParty.GetString(), expectedAudience, StringComparison.Ordinal);
    }

    private static bool HasExpectedArrayAudience(JsonElement payload, JsonElement audience, string expectedAudience)
    {
        var values = audience.EnumerateArray()
            .Where(static value => value.ValueKind == JsonValueKind.String)
            .Select(static value => value.GetString())
            .ToArray();
        if (!values.Contains(expectedAudience, StringComparer.Ordinal)) return false;

        // OIDC requires an authorized-party claim when an ID token has multiple audiences.
        if (values.Length > 1 &&
            (!payload.TryGetProperty("azp", out var authorizedParty) ||
             authorizedParty.ValueKind != JsonValueKind.String ||
             !string.Equals(authorizedParty.GetString(), expectedAudience, StringComparison.Ordinal)))
        {
            return false;
        }

        return true;
    }

    private static bool TryReadUnixTime(JsonElement payload, string name, out DateTimeOffset value)
    {
        value = default;
        return payload.TryGetProperty(name, out var element) && element.TryGetInt64(out var seconds) &&
               TryConvertUnixTime(seconds, out value);
    }

    private static bool TryConvertUnixTime(long seconds, out DateTimeOffset value)
    {
        try
        {
            value = DateTimeOffset.FromUnixTimeSeconds(seconds);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            value = default;
            return false;
        }
    }

    private static bool HasScope(string? scope, string requiredScope)
        => !string.IsNullOrWhiteSpace(scope) &&
           scope.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(requiredScope, StringComparer.Ordinal);

    private static string? ReadString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(property, out var value) &&
           value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static byte[] DecodeBase64Url(string value)
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight(base64.Length + ((4 - base64.Length % 4) % 4), '=');
        return Convert.FromBase64String(base64);
    }

    private static CodexSiwcException HttpFailure(string prefix, HttpStatusCode statusCode)
        => new($"{prefix}_http_{(int)statusCode}", $"The SIWC request failed with HTTP {(int)statusCode}.");

    private static CodexSiwcException InvalidIdToken()
        => new("siwc_id_token_invalid", "The SIWC ID token failed validation.");
}

public sealed record CodexSiwcIdentity(string Subject, string? Email, string? Name);

public sealed record CodexSiwcTokenSet(
    string AccessToken,
    string RefreshToken,
    string? IdToken,
    string TokenType,
    DateTimeOffset ExpiresAtUtc,
    string? Scope)
{
    public override string ToString() => "[REDACTED SIWC TOKEN SET]";
}

public sealed record CodexSiwcLoginResult(string IssuedClientId, CodexSiwcIdentity Identity, CodexSiwcTokenSet Tokens)
{
    public override string ToString() => "[REDACTED SIWC LOGIN RESULT]";
}

public sealed record CodexSiwcModel(string Id, string DisplayName);

public sealed class CodexSiwcException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
