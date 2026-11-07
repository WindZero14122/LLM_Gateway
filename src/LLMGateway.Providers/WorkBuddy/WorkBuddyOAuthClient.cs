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

    public static IReadOnlyList<DiscoveredOAuthModel> DefaultKnownModels { get; } = new DiscoveredOAuthModel[]
    {
        new("auto", "Auto (自动推荐)", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("deepseek-v4.1-flash", "DeepSeek-V4.1-Flash", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("deepseek-v4-pro", "DeepSeek-V4-Pro", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("deepseek-v4", "DeepSeek-V4", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("deepseek-r1", "DeepSeek-R1", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("deepseek-v3", "DeepSeek-V3", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("hy4-preview", "混元-4-Preview", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("hy4", "混元-4", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("hy3", "混元-3", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("hunyuan-standard", "混元-Standard", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("hunyuan-turbo", "混元-Turbo", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("glm-5.3", "GLM-5.3", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("glm-5.3-flash", "GLM-5.3-Flash", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("glm-5.2", "GLM-5.2", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("glm-4-plus", "GLM-4-Plus", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("kimi-k3-1", "Kimi-K3-1", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("kimi-k2.5", "Kimi-K2.5", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("minimax-m3", "MiniMax-M3", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("minimax-text-01", "MiniMax-Text-01", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("qwen-2.5-coder-32b", "Qwen-2.5-Coder-32B", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}"),
        new("qwen-2.5-72b", "Qwen-2.5-72B", CapabilityProfile.FromSupported(Capability.TextGeneration), null, "{}")
    };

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
            throw new OAuthTokenException("token_refresh_failed", $"WorkBuddy token refresh HTTP {response.StatusCode}: {content}");
        }

        try
        {
            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;
            var code = root.TryGetProperty("code", out var codeEl) ? codeEl.GetInt32() : -1;
            if (code != 0)
            {
                var msg = root.TryGetProperty("message", out var msgEl) ? msgEl.GetString() : "Unknown error";
                throw new OAuthTokenException("token_refresh_failed", $"WorkBuddy token refresh returned code {code}: {msg}");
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

    public Task<IReadOnlyList<DiscoveredOAuthModel>> DiscoverModelsAsync(
        OAuthAccountContext account,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(DefaultKnownModels);
    }
}
