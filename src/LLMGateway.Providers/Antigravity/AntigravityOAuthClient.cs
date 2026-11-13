using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Antigravity;

namespace LLMGateway.Providers.Antigravity;

/// <summary>Google OAuth, Antigravity account bootstrap, and model-catalog client.</summary>
public sealed class AntigravityOAuthClient
{
    private const int MaxResponseBytes = 2 * 1024 * 1024;
    private readonly HttpClient _httpClient;
    private readonly AntigravityClientVersionProvider? _clientVersionProvider;

    public AntigravityOAuthClient(
        HttpClient httpClient,
        AntigravityOAuthOptions options,
        AntigravityClientVersionProvider? clientVersionProvider = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        Options = options ?? throw new ArgumentNullException(nameof(options));
        _clientVersionProvider = clientVersionProvider;
        ValidateOptions(options);
    }

    public AntigravityOAuthOptions Options { get; }

    public Uri BuildAuthorizationUri(string state, string codeChallenge, Uri redirectUri)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(codeChallenge);
        ArgumentNullException.ThrowIfNull(redirectUri);

        var query = new Dictionary<string, string>
        {
            ["access_type"] = "offline",
            ["client_id"] = Options.ClientId,
            ["prompt"] = "consent",
            ["redirect_uri"] = redirectUri.ToString(),
            ["response_type"] = "code",
            ["scope"] = Options.Scope,
            ["state"] = state,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256"
        };
        var builder = new UriBuilder(Options.AuthorizationEndpoint)
        {
            Query = string.Join("&", query.Select(pair =>
                $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"))
        };
        return builder.Uri;
    }

    public async Task<OAuthTokenSet> ExchangeCodeAsync(
        string code,
        string codeVerifier,
        Uri redirectUri,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(codeVerifier);
        ArgumentNullException.ThrowIfNull(redirectUri);
        using var request = new HttpRequestMessage(HttpMethod.Post, Options.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(TokenForm(
                ("grant_type", "authorization_code"),
                ("code", code),
                ("client_id", Options.ClientId),
                ("client_secret", Options.ClientSecret),
                ("redirect_uri", redirectUri.ToString()),
                ("code_verifier", codeVerifier)))
        };
        return await SendTokenRequestAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<OAuthTokenSet> RefreshAsync(
        string refreshToken,
        string? scope = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(refreshToken);
        var values = TokenForm(
            ("grant_type", "refresh_token"),
            ("refresh_token", refreshToken),
            ("client_id", Options.ClientId),
            ("client_secret", Options.ClientSecret));
        if (!string.IsNullOrWhiteSpace(scope)) values["scope"] = scope;

        using var request = new HttpRequestMessage(HttpMethod.Post, Options.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(values)
        };
        var refreshed = await SendTokenRequestAsync(request, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(refreshed.RefreshToken)
            ? refreshed with { RefreshToken = refreshToken }
            : refreshed;
    }

    public async Task<OAuthIdentity> GetIdentityAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        using var request = CreateAuthorizedRequest(HttpMethod.Get, Options.UserInfoEndpoint, accessToken);
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response, "antigravity_identity");

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var email = GetString(root, "email");
            var subject = GetString(root, "id") ?? GetString(root, "sub") ?? email;
            if (string.IsNullOrWhiteSpace(subject))
            {
                throw new OAuthTokenException("antigravity_identity_invalid", "Google returned no account identity.");
            }
            return new OAuthIdentity(subject, email, GetString(root, "name"));
        }
        catch (JsonException exception)
        {
            throw InvalidResponse("antigravity_identity_invalid", "Google returned an invalid account identity.", exception);
        }
    }

    public async Task<string> DiscoverProjectIdAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        using var request = CreateAuthorizedRequest(HttpMethod.Post, Options.LoadCodeAssistEndpoint, accessToken);
        request.Content = JsonContent(new { metadata = new { ideType = "ANTIGRAVITY" } });

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response, "antigravity_load_code_assist");
        using var document = ParseJson(body, "antigravity_load_code_assist_invalid", "Antigravity returned invalid project information.");
        var root = document.RootElement;
        var projectId = GetProjectId(root);
        if (projectId is not null) return projectId;

        var tierId = GetDefaultTierId(root);
        return await OnboardUserAsync(accessToken, tierId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DiscoveredOAuthModel>> DiscoverModelsAsync(
        OAuthAccountContext account,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(account.AccessToken);
        var projectId = GetMetadataValue(account.Metadata, "projectId");
        if (string.IsNullOrWhiteSpace(projectId))
        {
            projectId = await DiscoverProjectIdAsync(account.AccessToken, cancellationToken).ConfigureAwait(false);
        }

        // Upstream decides which model series this account may see partly from the client version in
        // the fingerprint, so discovery advertises the current version. Refreshing it is best effort;
        // a failure just reuses the last known version instead of blocking the catalog.
        if (_clientVersionProvider is { } provider)
        {
            await provider.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }

        using var request = CreateAuthorizedRequest(
            HttpMethod.Post,
            Options.ModelCatalogEndpoint,
            account.AccessToken,
            CatalogUserAgent());
        request.Content = JsonContent(new { project = projectId });
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response, "antigravity_models");
        return ParseModels(body);
    }

    /// <summary>The catalog fingerprint, carrying the live client version when one has been resolved.</summary>
    private string CatalogUserAgent()
        => _clientVersionProvider is { } provider
            ? Options.WithCatalogClientVersion(provider.CurrentVersion).CatalogUserAgent
            : Options.CatalogUserAgent;

    public async Task<AntigravityQuotaSnapshot> RetrieveQuotaSummaryAsync(
        string accessToken,
        string projectId,
        string? accountDisplayName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        var endpoint = Options.QuotaSummaryEndpoint
            ?? new Uri("https://cloudcode-pa.googleapis.com/v1internal:retrieveUserQuotaSummary");
        using var request = CreateAuthorizedRequest(HttpMethod.Post, endpoint, accessToken);
        request.Content = JsonContent(new { project = projectId });
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response, "antigravity_quota_summary");
        return AntigravityQuotaSummaryParser.Parse(body, accountDisplayName, DateTimeOffset.UtcNow);
    }

    private async Task<string> OnboardUserAsync(string accessToken, string tierId, CancellationToken cancellationToken)
    {
        var userAgent = Options.OnboardUserAgent;
        for (var attempt = 0; attempt < Options.OnboardMaxAttempts; attempt++)
        {
            using var request = CreateAuthorizedRequest(HttpMethod.Post, Options.OnboardUserEndpoint, accessToken);
            request.Content = JsonContent(new
            {
                tier_id = tierId,
                metadata = new
                {
                    ide_type = "ANTIGRAVITY",
                    ide_version = ExtractAntigravityVersion(userAgent),
                    ide_name = "antigravity"
                }
            });
            request.Headers.Remove("User-Agent");
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            request.Headers.TryAddWithoutValidation("X-Goog-Api-Client", Options.GoogleApiClient);

            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
            EnsureSuccess(response, "antigravity_onboard_user");
            using var document = ParseJson(body, "antigravity_onboard_invalid", "Antigravity returned invalid account setup information.");
            var root = document.RootElement;
            if (root.TryGetProperty("done", out var done) && done.ValueKind == JsonValueKind.True)
            {
                if (root.TryGetProperty("response", out var result) && GetProjectId(result) is { } projectId)
                {
                    return projectId;
                }
                throw new OAuthTokenException("antigravity_project_missing", "Antigravity setup completed without a project identifier.");
            }

            if (attempt + 1 < Options.OnboardMaxAttempts)
            {
                await Task.Delay(Options.OnboardPollInterval, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new OAuthTokenException("antigravity_onboard_timeout", "Antigravity account setup did not complete in time.");
    }

    private async Task<OAuthTokenSet> SendTokenRequestAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response, "antigravity_token");
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var accessToken = GetString(root, "access_token");
            var expiresIn = GetInt64(root, "expires_in");
            if (string.IsNullOrWhiteSpace(accessToken) || expiresIn is null or <= 0)
            {
                throw new OAuthTokenException("antigravity_token_invalid", "Google returned an invalid token response.");
            }
            return new OAuthTokenSet(
                accessToken,
                GetString(root, "refresh_token"),
                GetString(root, "id_token"),
                GetString(root, "token_type") ?? "Bearer",
                DateTimeOffset.UtcNow.AddSeconds(expiresIn.Value),
                GetString(root, "scope"));
        }
        catch (JsonException exception)
        {
            throw InvalidResponse("antigravity_token_invalid", "Google returned an invalid token response.", exception);
        }
    }

    private static IReadOnlyList<DiscoveredOAuthModel> ParseModels(string body)
    {
        using var document = ParseJson(body, "antigravity_models_invalid", "Antigravity returned an invalid model catalog.");
        var root = document.RootElement;
        JsonElement models = default;
        foreach (var property in new[] { "models", "availableModels", "modelInfos" })
        {
            if (root.TryGetProperty(property, out models) && models.ValueKind is JsonValueKind.Object or JsonValueKind.Array) break;
            models = default;
        }

        if (models.ValueKind == JsonValueKind.Undefined)
        {
            // Some service variants return a model map directly.
            if (root.ValueKind == JsonValueKind.Object &&
                (root.TryGetProperty("webSearchModelIds", out _) || root.TryGetProperty("currentTier", out _)))
            {
                return Array.Empty<DiscoveredOAuthModel>();
            }
            models = root;
        }

        var discovered = new Dictionary<string, DiscoveredOAuthModel>(StringComparer.OrdinalIgnoreCase);
        if (models.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in models.EnumerateObject())
            {
                AddModel(discovered, property.Name, property.Value);
            }
        }
        else if (models.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in models.EnumerateArray())
            {
                AddModel(discovered, null, item);
            }
        }
        // Nothing is merged in here on purpose. The catalog upstream returns for this account and
        // client fingerprint is the whole answer, so a model can never appear in the gateway UI
        // unless the account can actually request it.
        return discovered.Values.OrderBy(static model => model.UpstreamModelId, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void AddModel(Dictionary<string, DiscoveredOAuthModel> discovered, string? mapKey, JsonElement item)
    {
        string? id = item.ValueKind == JsonValueKind.String
            ? item.GetString()
            : GetString(item, "modelId") ?? GetString(item, "id") ?? GetString(item, "name") ?? mapKey;
        id = NormalizeModelId(id);
        if (id is null) return;
        var displayName = item.ValueKind == JsonValueKind.Object
            ? GetString(item, "displayName") ?? GetString(item, "display_name") ?? id
            : id;

        // Every field below comes from the catalog entry itself. Nothing is inferred from the model
        // name, so a model can never claim a capability upstream did not grant this account.
        var capabilities = new Dictionary<Capability, CapabilityState>
        {
            [Capability.TextGeneration] = CapabilityState.Supported
        };
        IReadOnlyList<ReasoningEffort>? reasoningEfforts = null;
        string? metadataJson = null;

        if (item.ValueKind == JsonValueKind.Object)
        {
            if (IsTrue(item, "supportsImages")) capabilities[Capability.Vision] = CapabilityState.Supported;
            if (IsTrue(item, "supportsVideo")) capabilities[Capability.Video] = CapabilityState.Supported;

            if (IsTrue(item, "supportsThinking"))
            {
                capabilities[Capability.Reasoning] = CapabilityState.Supported;

                // Upstream ships each reasoning strength as its own requestable id (for example
                // gemini-4-argon-high) rather than one id plus a thinking parameter, so this entry
                // supports exactly the tier its id carries. Models without a tier suffix, such as
                // gemini-2.5-pro, think by default and stay without an explicit effort list.
                if (TryGetReasoningEffort(id, out var effort))
                {
                    reasoningEfforts = [effort];
                }
            }

            metadataJson = BuildMetadata(item);
        }

        discovered[id] = new DiscoveredOAuthModel(
            id,
            displayName,
            CapabilityProfile.FromStates(capabilities),
            reasoningEfforts,
            metadataJson ?? "{}");
    }

    private static bool IsTrue(JsonElement item, string name)
        => item.ValueKind == JsonValueKind.Object &&
           item.TryGetProperty(name, out var property) &&
           property.ValueKind == JsonValueKind.True;

    /// <summary>Reads the trailing reasoning tier from a catalog id, when one is present.</summary>
    private static bool TryGetReasoningEffort(string id, out ReasoningEffort effort)
    {
        foreach (var (suffix, value) in ReasoningEffortSuffixes)
        {
            if (id.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                effort = value;
                return true;
            }
        }

        effort = ReasoningEffort.None;
        return false;
    }

    private static readonly (string Suffix, ReasoningEffort Effort)[] ReasoningEffortSuffixes =
    [
        ("-minimal", ReasoningEffort.Minimal),
        ("-low", ReasoningEffort.Low),
        ("-medium", ReasoningEffort.Medium),
        ("-high", ReasoningEffort.High),
        ("-xhigh", ReasoningEffort.XHigh),
        ("-max", ReasoningEffort.Max)
    ];

    /// <summary>
    /// Keeps the small non-secret limits the gateway needs later. The full catalog entry is not
    /// stored because upstream embeds experiment payloads and large MIME maps in it.
    /// </summary>
    private static string BuildMetadata(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return "{}";

        var metadata = new Dictionary<string, object>(StringComparer.Ordinal);
        if (GetInt64(item, "maxTokens") is { } maxTokens) metadata["maxTokens"] = maxTokens;
        if (GetInt64(item, "maxOutputTokens") is { } maxOutputTokens) metadata["maxOutputTokens"] = maxOutputTokens;
        if (GetString(item, "apiProvider") is { } apiProvider) metadata["apiProvider"] = apiProvider;

        return metadata.Count == 0
            ? "{}"
            : JsonSerializer.Serialize(metadata);
    }

    private static string? NormalizeModelId(string? value)
    {
        var id = value?.Trim();
        if (string.IsNullOrWhiteSpace(id)) return null;
        return id.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? id[7..] : id;
    }

    private static string? GetProjectId(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in new[] { "cloudaicompanionProject", "projectId", "project" })
        {
            if (!element.TryGetProperty(name, out var property)) continue;
            var value = property.ValueKind == JsonValueKind.Object ? GetString(property, "id") : property.ValueKind == JsonValueKind.String ? property.GetString() : null;
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        return null;
    }

    private static string GetDefaultTierId(JsonElement root)
    {
        if (root.TryGetProperty("allowedTiers", out var tiers) && tiers.ValueKind == JsonValueKind.Array)
        {
            foreach (var tier in tiers.EnumerateArray())
            {
                if (tier.ValueKind == JsonValueKind.Object &&
                    tier.TryGetProperty("isDefault", out var isDefault) && isDefault.ValueKind == JsonValueKind.True &&
                    !string.IsNullOrWhiteSpace(GetString(tier, "id")))
                {
                    return GetString(tier, "id")!;
                }
            }
        }
        if (root.TryGetProperty("currentTier", out var currentTier) && !string.IsNullOrWhiteSpace(GetString(currentTier, "id")))
        {
            return GetString(currentTier, "id")!;
        }
        return "free-tier";
    }

    private HttpRequestMessage CreateAuthorizedRequest(
        HttpMethod method,
        Uri endpoint,
        string accessToken,
        string? userAgent = null)
    {
        var request = new HttpRequestMessage(method, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent ?? Options.UserAgent);
        return request;
    }

    private static Dictionary<string, string> TokenForm(params (string Key, string Value)[] values)
        => values.Where(static item => !string.IsNullOrWhiteSpace(item.Value))
            .ToDictionary(static item => item.Key, static item => item.Value, StringComparer.Ordinal);

    private static StringContent JsonContent(object value)
        => new(JsonSerializer.Serialize(value), System.Text.Encoding.UTF8, "application/json");

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var limited = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (limited.Length + read > MaxResponseBytes)
            {
                throw new OAuthTokenException("antigravity_response_too_large", "Antigravity returned an oversized response.");
            }
            limited.Write(buffer, 0, read);
        }
        return System.Text.Encoding.UTF8.GetString(limited.ToArray());
    }

    private static void EnsureSuccess(HttpResponseMessage response, string codePrefix)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new OAuthTokenException($"{codePrefix}_http_{(int)response.StatusCode}", "The Antigravity request failed.");
        }
    }

    private static JsonDocument ParseJson(string body, string code, string message)
    {
        try { return JsonDocument.Parse(body); }
        catch (JsonException exception) { throw InvalidResponse(code, message, exception); }
    }

    private static OAuthTokenException InvalidResponse(string code, string message, JsonException exception)
        => new(code, message) { Source = exception.Source };

    private static string? GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static long? GetInt64(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var property)) return null;
        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out var value)) return value;
        if (property.ValueKind == JsonValueKind.String && long.TryParse(property.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return value;
        return null;
    }

    private static string? GetMetadataValue(IReadOnlyDictionary<string, string>? metadata, string key)
        => metadata is not null && metadata.TryGetValue(key, out var value) ? value : null;

    private static string ExtractAntigravityVersion(string userAgent)
    {
        const string marker = "antigravity/hub/";
        var start = userAgent.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return "2.9.1";
        start += marker.Length;
        var end = userAgent.IndexOfAny([' ', '\t'], start);
        return end < 0 ? userAgent[start..] : userAgent[start..end];
    }

    private static void ValidateOptions(AntigravityOAuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(options.AuthorizationEndpoint);
        ArgumentNullException.ThrowIfNull(options.TokenEndpoint);
        ArgumentNullException.ThrowIfNull(options.UserInfoEndpoint);
        ArgumentNullException.ThrowIfNull(options.LoadCodeAssistEndpoint);
        ArgumentNullException.ThrowIfNull(options.OnboardUserEndpoint);
        ArgumentNullException.ThrowIfNull(options.ModelCatalogEndpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ClientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.UserAgent);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.OnboardUserAgent);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.GoogleApiClient);
        if (options.OnboardPollInterval < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.OnboardMaxAttempts < 1) throw new ArgumentOutOfRangeException(nameof(options));
    }
}
