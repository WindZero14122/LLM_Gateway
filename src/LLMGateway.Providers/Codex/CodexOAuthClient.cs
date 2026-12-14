using System.Net.Http.Headers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Providers.Codex;

/// <summary>Short-lived device authorization material; the device code never leaves the provider layer.</summary>
public sealed record CodexDeviceCodeAuthorization(
    string DeviceCode,
    Uri VerificationUri,
    Uri? VerificationUriComplete,
    string UserCode,
    DateTimeOffset ExpiresAtUtc,
    TimeSpan PollInterval)
{
    public override string ToString() => "[REDACTED CODEX DEVICE AUTHORIZATION]";
}

/// <summary>Codex OAuth authorization-code exchange and identity client.</summary>
public sealed class CodexOAuthClient
{
    private readonly HttpClient _httpClient;
    private readonly ICodexConfigurationAccessor _configuration;

    public CodexOAuthOptions Options => _configuration.OAuthOptions;

    public CodexOAuthClient(HttpClient httpClient, CodexOAuthOptions options)
        : this(httpClient, new FixedCodexConfigurationAccessor(options))
    {
    }

    public CodexOAuthClient(HttpClient httpClient, ICodexConfigurationAccessor configuration)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    }

    public Uri BuildAuthorizationUri(string state, string codeChallenge, Uri redirectUri)
    {
        var options = _configuration.OAuthOptions;
        EnsureConfigured(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(codeChallenge);
        ArgumentNullException.ThrowIfNull(redirectUri);

        var query = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = options.ClientId,
            ["redirect_uri"] = redirectUri.ToString(),
            ["scope"] = options.Scope,
            ["state"] = state,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            // These parameters are part of the official Codex browser login
            // request and are required for the ChatGPT subscription audience.
            ["id_token_add_organizations"] = "true",
            ["codex_cli_simplified_flow"] = "true",
            ["originator"] = CodexOAuthDefaults.Originator
        };
        var builder = new UriBuilder(options.AuthorizationEndpoint)
        {
            Query = string.Join("&", query.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"))
        };
        return builder.Uri;
    }

    public async Task<OAuthTokenSet> ExchangeCodeAsync(string code, string codeVerifier, Uri redirectUri, CancellationToken cancellationToken = default)
    {
        var options = _configuration.OAuthOptions;
        EnsureConfigured(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(codeVerifier);
        ArgumentNullException.ThrowIfNull(redirectUri);

        using var request = new HttpRequestMessage(HttpMethod.Post, options.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["client_id"] = options.ClientId,
                ["redirect_uri"] = redirectUri.ToString(),
                ["code_verifier"] = codeVerifier
            })
        };
        if (!string.IsNullOrWhiteSpace(options.ClientSecret))
        {
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["client_id"] = options.ClientId,
                ["client_secret"] = options.ClientSecret,
                ["redirect_uri"] = redirectUri.ToString(),
                ["code_verifier"] = codeVerifier
            });
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ParseTokenSetAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<OAuthTokenSet> RefreshAsync(string refreshToken, string? scope = null, CancellationToken cancellationToken = default)
    {
        var options = _configuration.OAuthOptions;
        EnsureConfigured(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(refreshToken);
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = options.ClientId
        };
        if (!string.IsNullOrWhiteSpace(options.ClientSecret)) form["client_secret"] = options.ClientSecret;
        if (!string.IsNullOrWhiteSpace(scope)) form["scope"] = scope;

        using var response = await _httpClient.PostAsync(options.TokenEndpoint, new FormUrlEncodedContent(form), cancellationToken).ConfigureAwait(false);
        return await ParseTokenSetAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CodexDeviceCodeAuthorization> StartDeviceAuthorizationAsync(CancellationToken cancellationToken = default)
    {
        var options = _configuration.OAuthOptions;
        EnsureConfigured(options);
        if (options.DeviceAuthorizationEndpoint is null)
        {
            throw new OAuthTokenException("codex_device_code_endpoint_missing", "The Codex device-authorization endpoint is not configured.");
        }

        var form = new Dictionary<string, string>
        {
            ["client_id"] = options.ClientId,
            ["scope"] = options.Scope
        };
        if (!string.IsNullOrWhiteSpace(options.ClientSecret)) form["client_secret"] = options.ClientSecret;

        using var response = await _httpClient.PostAsync(
            options.DeviceAuthorizationEndpoint,
            new FormUrlEncodedContent(form),
            cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var code = TryReadErrorCode(body) ?? $"codex_device_code_http_{(int)response.StatusCode}";
            throw new OAuthTokenException(code, "The Codex device-authorization request failed.");
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var deviceCode = GetString(root, "device_code");
            var userCode = GetString(root, "user_code");
            var verificationUri = GetUri(root, "verification_uri") ?? GetUri(root, "verification_url");
            var verificationUriComplete = GetUri(root, "verification_uri_complete") ?? GetUri(root, "verification_url_complete");
            if (verificationUri is null && verificationUriComplete is not null) verificationUri = verificationUriComplete;
            if (string.IsNullOrWhiteSpace(deviceCode) || string.IsNullOrWhiteSpace(userCode) || verificationUri is null)
            {
                throw new JsonException();
            }

            var expiresIn = GetInt64(root, "expires_in") ?? throw new JsonException();
            if (expiresIn <= 0) throw new JsonException();
            var intervalSeconds = GetInt64(root, "interval") ?? 5;
            if (intervalSeconds < 0) throw new JsonException();
            return new CodexDeviceCodeAuthorization(
                deviceCode,
                verificationUri,
                verificationUriComplete,
                userCode,
                DateTimeOffset.UtcNow.AddSeconds(expiresIn),
                TimeSpan.FromSeconds(intervalSeconds == 0 ? 1 : intervalSeconds));
        }
        catch (JsonException exception)
        {
            throw new OAuthTokenException("codex_device_code_response_invalid", "The Codex device-authorization response is invalid.") { Source = exception.Source };
        }
    }

    public async Task<OAuthTokenSet> PollDeviceCodeAsync(
        CodexDeviceCodeAuthorization authorization,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        var options = _configuration.OAuthOptions;
        EnsureConfigured(options);
        var interval = authorization.PollInterval;
        while (true)
        {
            var remaining = authorization.ExpiresAtUtc - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new OAuthTokenException("expired_token", "The Codex device-code login expired.");
            }

            if (interval > TimeSpan.Zero)
            {
                await Task.Delay(interval > remaining ? remaining : interval, cancellationToken).ConfigureAwait(false);
            }

            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                ["device_code"] = authorization.DeviceCode,
                ["client_id"] = options.ClientId
            };
            if (!string.IsNullOrWhiteSpace(options.ClientSecret)) form["client_secret"] = options.ClientSecret;

            using var response = await _httpClient.PostAsync(options.TokenEndpoint, new FormUrlEncodedContent(form), cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return ParseTokenSetBody(body);
            }

            var code = TryReadErrorCode(body) ?? $"codex_device_code_http_{(int)response.StatusCode}";
            if (string.Equals(code, "authorization_pending", StringComparison.Ordinal))
            {
                continue;
            }
            if (string.Equals(code, "slow_down", StringComparison.Ordinal))
            {
                interval += TimeSpan.FromSeconds(5);
                continue;
            }
            if (string.Equals(code, "access_denied", StringComparison.Ordinal) ||
                string.Equals(code, "expired_token", StringComparison.Ordinal))
            {
                throw new OAuthTokenException(code, "The Codex device-code login was not completed.");
            }

            throw new OAuthTokenException(code, "The Codex device-code token request failed.");
        }
    }

    public async Task<OAuthIdentity> GetIdentityAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        var options = _configuration.OAuthOptions;
        EnsureConfigured(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        if (TryReadJwtIdentity(accessToken) is { } tokenIdentity)
        {
            return tokenIdentity;
        }

        if (options.UserInfoEndpoint is null)
        {
            throw new OAuthTokenException("codex_identity_claims_missing", "The Codex token did not contain readable account identity claims.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, options.UserInfoEndpoint);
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

    /// <summary>
    /// Resolves identity from the ID token first, then the access token, and
    /// only uses the optional user-info endpoint as a compatibility fallback.
    /// OpenAI's Codex login does not require the user to configure a separate
    /// identity endpoint.
    /// </summary>
    public async Task<OAuthIdentity> GetIdentityAsync(
        OAuthTokenSet tokens,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        EnsureConfigured(_configuration.OAuthOptions);

        if (TryReadJwtIdentity(tokens.IdToken) is { } idTokenIdentity)
        {
            return idTokenIdentity;
        }

        return await GetIdentityAsync(tokens.AccessToken, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Fetches the account-scoped Codex model catalog without exposing the access token.</summary>
    public async Task<IReadOnlyList<DiscoveredOAuthModel>> DiscoverModelsAsync(
        OAuthAccountContext account,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        EnsureConfigured(_configuration.OAuthOptions);
        ArgumentException.ThrowIfNullOrWhiteSpace(account.AccessToken);

        using var siwcRequest = new HttpRequestMessage(HttpMethod.Get, CodexOAuthDefaults.ModelsEndpoint);
        siwcRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessToken);
        siwcRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var siwcResponse = await _httpClient.SendAsync(
            siwcRequest,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (siwcResponse.IsSuccessStatusCode)
        {
            var siwcBody = await ReadResponseBodyAsync(siwcResponse.Content, cancellationToken).ConfigureAwait(false);
            return ParseModels(siwcBody);
        }

        if (siwcResponse.StatusCode is not (System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden))
        {
            throw new OAuthTokenException(
                $"codex_models_http_{(int)siwcResponse.StatusCode}",
                "The Codex model catalog request failed.");
        }

        // Existing Codex OAuth credentials may not be accepted by the SIWC
        // public catalog. Use the same current compatibility version as
        // inference so a discovered model is not rejected by an older profile.
        return await DiscoverCodexModelsCoreAsync(
            account,
            CodexOAuthDefaults.ClientVersion,
            CodexOAuthDefaults.UserAgent,
            false,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Fetches only the account-scoped Codex catalog using the supplied legacy OAuth lease.</summary>
    public async Task<IReadOnlyList<DiscoveredOAuthModel>> DiscoverCodexModelsAsync(
        OAuthAccountContext account,
        CancellationToken cancellationToken = default,
        string? detectedClientVersion = null)
        => await DiscoverCodexModelsCoreAsync(
            account,
            CodexOAuthDefaults.ModelsClientVersion,
            "codex_cli_rs/" + CodexOAuthDefaults.ModelsClientVersion,
            true,
            cancellationToken,
            detectedClientVersion).ConfigureAwait(false);

    private async Task<IReadOnlyList<DiscoveredOAuthModel>> DiscoverCodexModelsCoreAsync(
        OAuthAccountContext account,
        string builtInClientVersion,
        string builtInUserAgent,
        bool forAccountImport,
        CancellationToken cancellationToken,
        string? detectedClientVersion = null)
    {
        ArgumentNullException.ThrowIfNull(account);
        EnsureConfigured(_configuration.OAuthOptions);
        ArgumentException.ThrowIfNullOrWhiteSpace(account.AccessToken);

        var profile = forAccountImport
            ? _configuration.ModelCatalogProfile.WithDetectedClientVersion(detectedClientVersion)
            : _configuration.CompatibilityProfile;
        var responsesEndpoint = profile.Enabled ? profile.ResponsesEndpoint : CodexOAuthDefaults.ResponsesEndpoint;
        var originator = profile.Enabled ? profile.Originator : CodexOAuthDefaults.Originator;
        var userAgent = profile.Enabled ? profile.UserAgent : builtInUserAgent;
        var clientVersion = profile.Enabled ? profile.ClientVersion : builtInClientVersion;
        var accountId = TryGetChatGptAccountId(account.Metadata)
                        ?? account.Identity?.AccountId
                        ?? TryReadJwtIdentity(account.AccessToken)?.AccountId;

        using var legacyRequest = new HttpRequestMessage(
            HttpMethod.Get,
            BuildModelsEndpoint(responsesEndpoint, clientVersion));
        legacyRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessToken);
        legacyRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        legacyRequest.Headers.TryAddWithoutValidation("originator", originator);
        legacyRequest.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        legacyRequest.Headers.TryAddWithoutValidation("Version", clientVersion);
        legacyRequest.Headers.TryAddWithoutValidation("OpenAI-Beta", CodexOAuthDefaults.ResponsesBeta);
        legacyRequest.Headers.TryAddWithoutValidation("x-client-request-id", Guid.NewGuid().ToString("D"));
        if (accountId is not null)
        {
            legacyRequest.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", accountId);
        }

        using var legacyResponse = await _httpClient.SendAsync(
            legacyRequest,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (!legacyResponse.IsSuccessStatusCode)
        {
            throw new OAuthTokenException(
                $"codex_models_http_{(int)legacyResponse.StatusCode}",
                "The Codex model catalog request failed.");
        }

        var legacyBody = await ReadResponseBodyAsync(legacyResponse.Content, cancellationToken).ConfigureAwait(false);
        return ParseLegacyModels(legacyBody, forAccountImport);
    }

    /// <summary>
    /// Reads the account-scoped Codex quota snapshot for desktop display and
    /// configured live Responses preflight. This remains separate from model
    /// discovery and does not alter routing or account selection.
    /// </summary>
    public async Task<CodexOAuthUsageSnapshot> GetUsageAsync(
        OAuthAccountContext account,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        EnsureConfigured(_configuration.OAuthOptions);
        ArgumentException.ThrowIfNullOrWhiteSpace(account.AccessToken);

        var chatGptAccountId = TryGetChatGptAccountId(account.Metadata)
                               ?? account.Identity?.AccountId
                               ?? TryReadJwtIdentity(account.AccessToken)?.AccountId;

        using var request = new HttpRequestMessage(HttpMethod.Get, CodexOAuthDefaults.UsageEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("originator", CodexOAuthDefaults.Originator);
        request.Headers.TryAddWithoutValidation("User-Agent", CodexOAuthDefaults.UserAgent);
        request.Headers.TryAddWithoutValidation("Version", CodexOAuthDefaults.ClientVersion);
        request.Headers.TryAddWithoutValidation("OpenAI-Beta", CodexOAuthDefaults.ResponsesBeta);
        request.Headers.TryAddWithoutValidation("x-client-request-id", Guid.NewGuid().ToString("D"));
        if (chatGptAccountId is not null)
        {
            request.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", chatGptAccountId);
        }

        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        var body = await ReadResponseBodyAsync(response.Content, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new OAuthTokenException(
                $"codex_usage_http_{(int)response.StatusCode}",
                "The Codex account usage request failed.");
        }

        return ParseUsage(body);
    }

    private static CodexOAuthUsageSnapshot ParseUsage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException();
            }

            // The current private endpoint has used both rate_limit and
            // rate_limits wrappers over time. The official Codex client uses
            // the same primary/secondary window semantics in either form.
            var rateLimits = GetObjectAny(root, "rate_limits", "rate_limit", "rateLimits") ?? root;
            var primary = ParseUsageWindow(GetObjectAny(rateLimits, "primary", "primary_window", "primaryWindow"));
            var secondary = ParseUsageWindow(GetObjectAny(rateLimits, "secondary", "secondary_window", "secondaryWindow"));
            var credits = ParseCredits(GetObjectAny(rateLimits, "credits") ?? GetObjectAny(root, "credits"));
            var limitId = GetStringAny(rateLimits, "limit_id", "limitId", "metered_limit_name", "meteredLimitName")
                          ?? GetStringAny(root, "limit_id", "limitId", "metered_limit_name", "meteredLimitName");
            var planType = GetStringAny(rateLimits, "plan_type", "planType")
                           ?? GetStringAny(root, "plan_type", "planType");

            if (primary is null && secondary is null && credits is null && limitId is null && planType is null)
            {
                throw new JsonException();
            }

            return new CodexOAuthUsageSnapshot(
                DateTimeOffset.UtcNow,
                limitId,
                planType,
                primary,
                secondary,
                credits);
        }
        catch (JsonException exception)
        {
            throw new OAuthTokenException("codex_usage_response_invalid", "The Codex account usage response is invalid.")
            {
                Source = exception.Source
            };
        }
    }

    private static CodexOAuthUsageWindow? ParseUsageWindow(JsonElement? element)
    {
        if (element is not { ValueKind: JsonValueKind.Object } window)
        {
            return null;
        }

        var usedPercent = GetDecimalAny(window, "used_percent", "usedPercent");
        var windowMinutes = GetInt32Any(window, "window_minutes", "windowDurationMins");
        if (windowMinutes is null && GetDecimalAny(window, "limit_window_seconds", "window_duration_seconds") is { } seconds)
        {
            windowMinutes = (int)Math.Round(seconds / 60m, MidpointRounding.AwayFromZero);
        }

        var resetsAtUtc = GetDateTimeOffsetAny(window, "reset_at", "resets_at", "resetsAt");
        if (usedPercent is null && windowMinutes is null && resetsAtUtc is null)
        {
            return null;
        }

        return new CodexOAuthUsageWindow(
            usedPercent is { } used ? Math.Clamp(used, 0m, 100m) : null,
            windowMinutes,
            resetsAtUtc);
    }

    private static CodexOAuthCreditsSnapshot? ParseCredits(JsonElement? element)
    {
        if (element is not { ValueKind: JsonValueKind.Object } credits)
        {
            return null;
        }

        var hasCredits = GetBooleanAny(credits, "has_credits", "hasCredits");
        var unlimited = GetBooleanAny(credits, "unlimited");
        var balance = GetStringAny(credits, "balance");
        return hasCredits is null && unlimited is null && balance is null
            ? null
            : new CodexOAuthCreditsSnapshot(hasCredits ?? false, unlimited ?? false, balance);
    }

    private static JsonElement? GetObjectAny(JsonElement root, params string[] properties)
    {
        foreach (var property in properties)
        {
            if (root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Object)
            {
                return value;
            }
        }

        return null;
    }

    private static decimal? GetDecimalAny(JsonElement root, params string[] properties)
    {
        foreach (var property in properties)
        {
            if (!root.TryGetProperty(property, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
            {
                return number;
            }

            if (value.ValueKind == JsonValueKind.String &&
                decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            {
                return number;
            }
        }

        return null;
    }

    private static int? GetInt32Any(JsonElement root, params string[] properties)
    {
        var number = GetDecimalAny(root, properties);
        return number is { } value && value >= int.MinValue && value <= int.MaxValue
            ? (int)value
            : null;
    }

    private static bool? GetBooleanAny(JsonElement root, params string[] properties)
    {
        foreach (var property in properties)
        {
            if (!root.TryGetProperty(property, out var value))
            {
                continue;
            }

            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return value.GetBoolean();
            }

            if (value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static DateTimeOffset? GetDateTimeOffsetAny(JsonElement root, params string[] properties)
    {
        foreach (var property in properties)
        {
            if (!root.TryGetProperty(property, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var unixSeconds))
            {
                try
                {
                    return DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
                }
                catch (ArgumentOutOfRangeException)
                {
                    return null;
                }
            }

            if (value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString();
                if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out unixSeconds))
                {
                    try
                    {
                        return DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
                    }
                    catch (ArgumentOutOfRangeException)
                    {
                        return null;
                    }
                }

                if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                {
                    return parsed.ToUniversalTime();
                }
            }
        }

        return null;
    }

    private static Uri BuildModelsEndpoint(Uri responsesEndpoint, string clientVersion)
    {
        var builder = new UriBuilder(responsesEndpoint);
        var path = builder.Path.TrimEnd('/');
        var slash = path.LastIndexOf('/');
        builder.Path = (slash >= 0 ? path[..(slash + 1)] : "/") + "models";
        var query = builder.Query.TrimStart('?');
        var clientVersionQuery = "client_version=" + Uri.EscapeDataString(clientVersion);
        builder.Query = string.IsNullOrWhiteSpace(query) ? clientVersionQuery : query + "&" + clientVersionQuery;
        return builder.Uri;
    }

    // The v0.33.2 Codex catalog used a `models`/`data` collection, tolerated
    // legacy ID/display-name property names and preserved all returned entries.
    // Keep it separate from the SIWC parser, whose contract requires
    // visibility=list and whose ordering follows the server response.
    private static IReadOnlyList<DiscoveredOAuthModel> ParseLegacyModels(string body, bool forAccountImport)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException();
            }

            var modelsElement = root.TryGetProperty("models", out var models)
                ? models
                : root.TryGetProperty("data", out var data) ? data : default;
            if (modelsElement.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException();
            }

            var discovered = new List<DiscoveredOAuthModel>();
            foreach (var model in modelsElement.EnumerateArray())
            {
                if (model.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var modelId = GetStringAny(model, "slug", "id", "name");
                if (string.IsNullOrWhiteSpace(modelId))
                {
                    continue;
                }

                var visibility = GetStringAny(model, "visibility", "model_visibility");
                bool? supportedInApi = model.TryGetProperty("supported_in_api", out var supportedInApiElement)
                    ? supportedInApiElement.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => null
                    }
                    : null;
                // Keep the raw compatibility catalog intact, but never suggest hidden or
                // explicitly unavailable entries in the account import dialog.
                if (forAccountImport && (supportedInApi == false ||
                    (!string.IsNullOrWhiteSpace(visibility) && !string.Equals(visibility, "list", StringComparison.OrdinalIgnoreCase))))
                {
                    continue;
                }
                var reasoningEfforts = ParseReasoningEfforts(model);
                var capabilities = reasoningEfforts is { Count: > 0 }
                    ? CapabilityProfile.FromSupported(Capability.TextGeneration, Capability.Streaming, Capability.Reasoning)
                    : CapabilityProfile.FromSupported(Capability.TextGeneration, Capability.Streaming);
                var displayName = GetStringAny(model, "display_name", "name", "slug", "id") ?? modelId;
                var metadata = JsonSerializer.Serialize(new
                {
                    source = "codex_models",
                    visibility,
                    supportedInApi
                });
                discovered.Add(new DiscoveredOAuthModel(modelId, displayName, capabilities, reasoningEfforts, metadata));
            }

            return discovered
                .GroupBy(model => model.UpstreamModelId, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .OrderBy(model => model.UpstreamModelId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (JsonException exception)
        {
            throw new OAuthTokenException("codex_models_response_invalid", "The Codex model catalog response is invalid.")
            {
                Source = exception.Source
            };
        }
    }

    private static IReadOnlyList<DiscoveredOAuthModel> ParseModels(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException();
            }

            var modelsElement = root.TryGetProperty("models", out var models) ? models : default;
            if (modelsElement.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException();
            }

            var discovered = new List<DiscoveredOAuthModel>();
            foreach (var model in modelsElement.EnumerateArray())
            {
                if (model.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!string.Equals(GetString(model, "visibility"), "list", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var modelId = GetString(model, "slug");
                if (string.IsNullOrWhiteSpace(modelId))
                {
                    continue;
                }

                var visibility = GetString(model, "visibility");
                bool? supportedInApi = model.TryGetProperty("supported_in_api", out var supportedInApiElement)
                    ? supportedInApiElement.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => null
                    }
                    : null;

                var reasoningEfforts = ParseReasoningEfforts(model);
                var capabilities = reasoningEfforts is { Count: > 0 }
                    ? CapabilityProfile.FromSupported(Capability.TextGeneration, Capability.Streaming, Capability.Reasoning)
                    : CapabilityProfile.FromSupported(Capability.TextGeneration, Capability.Streaming);
                var displayName = GetString(model, "display_name");
                if (string.IsNullOrWhiteSpace(displayName))
                {
                    displayName = modelId;
                }
                var metadata = JsonSerializer.Serialize(new
                {
                    source = "codex_models",
                    visibility,
                    supportedInApi
                });
                discovered.Add(new DiscoveredOAuthModel(modelId, displayName, capabilities, reasoningEfforts, metadata));
            }

            return discovered
                .GroupBy(model => model.UpstreamModelId, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToArray();
        }
        catch (JsonException exception)
        {
            throw new OAuthTokenException("codex_models_response_invalid", "The Codex model catalog response is invalid.") { Source = exception.Source };
        }
    }

    private static IReadOnlyList<ReasoningEffort>? ParseReasoningEfforts(JsonElement model)
    {
        var hasLevels = model.TryGetProperty("supported_reasoning_levels", out var levels) && levels.ValueKind == JsonValueKind.Array;
        if (!hasLevels)
        {
            hasLevels = model.TryGetProperty("supported_reasoning_efforts", out levels) && levels.ValueKind == JsonValueKind.Array;
        }
        if (!hasLevels)
        {
            return null;
        }

        var efforts = levels.EnumerateArray()
            .Select(level => level.ValueKind == JsonValueKind.String
                ? level.GetString()
                : GetStringAny(level, "effort", "reasoning_effort", "reasoningEffort"))
            .Select(ParseReasoningEffort)
            .Where(static effort => effort is not null)
            .Select(static effort => effort!.Value)
            .Distinct()
            .ToArray();
        return efforts.Length == 0 ? null : efforts;
    }

    private static ReasoningEffort? ParseReasoningEffort(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            "none" => ReasoningEffort.None,
            "minimal" => ReasoningEffort.Minimal,
            "low" => ReasoningEffort.Low,
            "medium" => ReasoningEffort.Medium,
            "high" => ReasoningEffort.High,
            "xhigh" or "ultra" or "very_high" => ReasoningEffort.XHigh,
            "max" => ReasoningEffort.Max,
            _ => null
        };

    private static string? TryGetChatGptAccountId(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null)
        {
            return null;
        }

        foreach (var key in new[] { "chatgptAccountId", "chatgpt_account_id", "accountId", "account_id" })
        {
            if (metadata.TryGetValue(key, out var accountId) && !string.IsNullOrWhiteSpace(accountId))
            {
                return accountId;
            }
        }

        return null;
    }

    private static async Task<string> ReadResponseBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        const int maxBytes = 2 * 1024 * 1024;
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                throw new OAuthTokenException("codex_models_response_too_large", "The Codex model catalog response is too large.");
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static async Task<OAuthTokenSet> ParseTokenSetAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var code = TryReadErrorCode(body) ?? $"codex_token_http_{(int)response.StatusCode}";
            throw new OAuthTokenException(code, "The Codex token request failed.");
        }

        return ParseTokenSetBody(body);
    }

    private static OAuthTokenSet ParseTokenSetBody(string body)
    {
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

    private static string? GetStringAny(JsonElement root, params string[] properties)
    {
        foreach (var property in properties)
        {
            var value = GetString(root, property);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static long? GetInt64(JsonElement root, string property)
        => root.TryGetProperty(property, out var value) && value.TryGetInt64(out var number) ? number : null;

    private static Uri? GetUri(JsonElement root, string property)
        => Uri.TryCreate(GetString(root, property), UriKind.Absolute, out var uri) &&
           string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            ? uri
            : null;

    private static OAuthIdentity? TryReadJwtIdentity(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var segments = token.Split('.');
        if (segments.Length < 2)
        {
            return null;
        }

        try
        {
            var payload = segments[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + ((4 - payload.Length % 4) % 4), '=');
            using var document = JsonDocument.Parse(Convert.FromBase64String(payload));
            var root = document.RootElement;
            var subject = GetString(root, "sub");
            if (string.IsNullOrWhiteSpace(subject))
            {
                return null;
            }

            var authAccountId = TryReadNestedString(root, "https://api.openai.com/auth", "chatgpt_account_id") ??
                                GetString(root, "chatgpt_account_id") ??
                                TryReadFirstOrganizationId(root);
            return new OAuthIdentity(
                subject,
                GetString(root, "email"),
                GetString(root, "name") ?? GetString(root, "preferred_username"),
                authAccountId);
        }
        catch (FormatException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TryReadNestedString(JsonElement root, string objectProperty, string childProperty)
        => root.TryGetProperty(objectProperty, out var nested) && nested.ValueKind == JsonValueKind.Object
            ? GetString(nested, childProperty)
            : null;

    private static string? TryReadFirstOrganizationId(JsonElement root)
    {
        if (!root.TryGetProperty("organizations", out var organizations) || organizations.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var organization in organizations.EnumerateArray())
        {
            var id = GetString(organization, "id");
            if (!string.IsNullOrWhiteSpace(id))
            {
                return id;
            }
        }

        return null;
    }

    private static void EnsureConfigured(CodexOAuthOptions options)
    {
        if (!options.IsConfigured)
        {
            throw new OAuthTokenException("codex_oauth_not_configured", "Codex OAuth is not configured for this gateway.");
        }
    }
}
