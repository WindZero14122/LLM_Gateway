using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;

namespace LLMGateway.Providers.WorkBuddy;

public sealed class WorkBuddyOAuthClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly WorkBuddyOAuthOptions _options;

    public WorkBuddyOAuthOptions Options => _options;

    public WorkBuddyOAuthClient(HttpClient httpClient, WorkBuddyOAuthOptions? options = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? WorkBuddyOAuthOptions.CreateDefault();
    }

    public HttpRequestMessage CreateAuthenticatedRequest(
        HttpMethod method,
        string relativePath,
        string accessToken,
        string? uid = null,
        string? domain = null)
    {
        var uri = new Uri(_options.BaseUrl, relativePath);
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        ApplyCommonHeaders(request, uid, domain);
        return request;
    }

    public void ApplyCommonHeaders(HttpRequestMessage request, string? uid = null, string? domain = null)
    {
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("User-Agent", _options.ClientUserAgent);
        request.Headers.TryAddWithoutValidation("X-Product", _options.Product);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");

        var isGlobal = _options.BaseUrl.Host.Contains("workbuddy.ai", StringComparison.OrdinalIgnoreCase);
        var origin = isGlobal ? "https://www.workbuddy.ai" : "https://www.codebuddy.cn";
        request.Headers.TryAddWithoutValidation("Origin", origin);
        request.Headers.TryAddWithoutValidation("Referer", $"{origin}/");

        if (!string.IsNullOrWhiteSpace(uid))
        {
            request.Headers.TryAddWithoutValidation("X-User-Id", uid);
        }
        else
        {
            request.Headers.TryAddWithoutValidation("X-No-User-Id", "1");
        }

        if (!string.IsNullOrWhiteSpace(domain))
        {
            request.Headers.TryAddWithoutValidation("X-Domain", domain);
        }
        else
        {
            request.Headers.TryAddWithoutValidation("X-No-Department-Info", "1");
        }
    }

    public async Task<OAuthTokenSet> RefreshAsync(
        string refreshToken,
        string? uid = null,
        string? domain = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            throw new OAuthTokenException("refresh_token_missing", "WorkBuddy refresh token is required.");
        }

        var refreshUri = new Uri(_options.BaseUrl, "/v2/plugin/auth/token/refresh");
        using var request = new HttpRequestMessage(HttpMethod.Post, refreshUri);
        ApplyCommonHeaders(request, uid, domain);
        request.Headers.TryAddWithoutValidation("X-Refresh-Token", refreshToken);
        request.Headers.TryAddWithoutValidation("X-Auth-Refresh-Source", "workbuddy");

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new OAuthTokenException("token_refresh_failed", $"WorkBuddy token refresh failed (HTTP {(int)response.StatusCode}).");
        }

        try
        {
            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;
            var code = root.TryGetProperty("code", out var codeEl) ? codeEl.GetInt32() : -1;
            if (code != 0)
            {
                throw new OAuthTokenException("token_refresh_failed", $"WorkBuddy token refresh returned code {code}.");
            }

            if (!root.TryGetProperty("data", out var dataEl))
            {
                throw new OAuthTokenException("token_refresh_failed", "WorkBuddy token refresh response missing data property.");
            }

            var newAccessToken = dataEl.TryGetProperty("accessToken", out var atEl) ? atEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(newAccessToken))
            {
                throw new OAuthTokenException("token_refresh_failed", "WorkBuddy token refresh returned empty accessToken.");
            }

            var newRefreshToken = dataEl.TryGetProperty("refreshToken", out var rtEl) && !string.IsNullOrWhiteSpace(rtEl.GetString())
                ? rtEl.GetString()!
                : refreshToken;

            var expiresInSeconds = dataEl.TryGetProperty("expiresIn", out var expEl) && expEl.TryGetInt64(out var exp) ? exp : 86400L;
            var expiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresInSeconds);

            return new OAuthTokenSet(
                AccessToken: newAccessToken,
                RefreshToken: newRefreshToken,
                IdToken: null,
                TokenType: "Bearer",
                ExpiresAtUtc: expiresAt,
                Scope: "workbuddy");
        }
        catch (JsonException ex)
        {
            throw new OAuthTokenException("token_refresh_failed", "Invalid JSON returned by WorkBuddy refresh endpoint: " + ex.Message);
        }
    }

    public async Task<IReadOnlyList<DiscoveredOAuthModel>> DiscoverModelsAsync(
        OAuthAccountContext account,
        CancellationToken cancellationToken = default)
    {
        using var request = CreateAuthenticatedRequest(HttpMethod.Get, "/v3/config", account.AccessToken);
        request.Headers.Remove("User-Agent");
        request.Headers.TryAddWithoutValidation("User-Agent", _options.ProductUserAgent);
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var root = document.RootElement;
        if (!root.TryGetProperty("code", out var code) || code.GetInt32() != 0 ||
            !root.TryGetProperty("data", out var data) || !data.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
            throw new OAuthTokenException("oauth_models_invalid", "WorkBuddy returned an invalid model catalog.");
        var result = new List<DiscoveredOAuthModel>();
        HashSet<string>? cliModels = null;
        if (data.TryGetProperty("agents", out var agents) && agents.ValueKind == JsonValueKind.Array)
            foreach (var agent in agents.EnumerateArray())
                if (agent.ValueKind == JsonValueKind.Object && agent.TryGetProperty("name", out var agentName) && agentName.ValueKind == JsonValueKind.String && agentName.GetString() == "cli" && agent.TryGetProperty("models", out var ids) && ids.ValueKind == JsonValueKind.Array)
                {
                    cliModels = ids.EnumerateArray().Where(static x => x.ValueKind == JsonValueKind.String).Select(static x => x.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (cliModels.Count == 0) cliModels = null;
                    break;
                }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in models.EnumerateArray())
        {
            if (model.ValueKind != JsonValueKind.Object || !model.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.String) continue;
            var id = idValue.GetString();
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id) || (model.TryGetProperty("disabled", out var disabled) && disabled.ValueKind == JsonValueKind.True)) continue;
            if (model.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array && tags.EnumerateArray().Any(static tag => tag.ValueKind == JsonValueKind.String && tag.GetString() is "text-to-image" or "image-to-image" or "text-to-video" or "image-to-video")) continue;
            // Include the CLI roster and entries that the upstream itself gives
            // a chat-sized output limit; do not invent models missing from it.
            var chatSized = model.TryGetProperty("maxOutputTokens", out var maxOutput) && maxOutput.ValueKind == JsonValueKind.Number && maxOutput.TryGetInt32(out var outputLimit) && outputLimit > 256;
            if (cliModels is not null && !cliModels.Contains(id) && !chatSized) continue;
            var name = model.TryGetProperty("name", out var nameValue) && nameValue.ValueKind == JsonValueKind.String ? nameValue.GetString() : id;
            result.Add(new DiscoveredOAuthModel(id, name ?? id, CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"));
        }
        if (result.Count == 0) throw new OAuthTokenException("oauth_models_invalid", "WorkBuddy returned an empty model catalog.");
        return result;
    }
}
