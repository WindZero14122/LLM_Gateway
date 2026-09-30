using System.Net.Http.Headers;
using System.Text.Json;

namespace LLMGateway.Providers;

/// <summary>Discovers model IDs through SenseNova's documented model catalog API.</summary>
public sealed class SenseNovaModelCatalogClient(HttpClient httpClient)
{
    private static readonly Uri OfficialModelManagementEndpoint =
        new("https://api.sensenova.cn/v1/llm/models", UriKind.Absolute);

    private readonly HttpClient _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));

    public async Task<string[]> FetchModelIdsAsync(
        string baseUrl,
        string apiKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        var token = apiKey.Trim();
        if (token.Any(char.IsWhiteSpace))
        {
            throw new InvalidOperationException("商汤 API Key 应只包含单个密钥令牌；请删除密钥前后的“Bearer”字样或额外空白后重新保存。");
        }

        var endpoint = BuildModelsEndpoint(baseUrl);
        using var response = await SendAsync(endpoint, token, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            var preferredJson = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseModelIds(preferredJson);
        }

        if (response.StatusCode is not (System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden) ||
            !IsOfficialDefaultOrigin(baseUrl))
        {
            throw CreateStatusException(response.StatusCode);
        }

        using var fallbackResponse = await SendAsync(OfficialModelManagementEndpoint, token, cancellationToken).ConfigureAwait(false);
        if (!fallbackResponse.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"商汤模型目录请求失败：OpenAI 兼容接口返回 HTTP {(int)response.StatusCode}；官方模型管理接口返回 HTTP {(int)fallbackResponse.StatusCode}。");
        }

        var fallbackJson = await fallbackResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParseModelIds(fallbackJson);
    }

    private async Task<HttpResponseMessage> SendAsync(Uri endpoint, string token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsOfficialDefaultOrigin(string baseUrl)
        => Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var baseUri) &&
           baseUri.Scheme == Uri.UriSchemeHttps &&
           baseUri.Port == 443 &&
           string.Equals(baseUri.IdnHost, "token.sensenova.cn", StringComparison.OrdinalIgnoreCase);

    private static InvalidOperationException CreateStatusException(System.Net.HttpStatusCode statusCode)
        => new($"商汤模型列表接口返回 HTTP {(int)statusCode}。请检查 Base URL 和已保存的商汤 API Key。");

    public static Uri BuildModelsEndpoint(string baseUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var baseUri) ||
            baseUri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(baseUri.UserInfo) || !string.IsNullOrEmpty(baseUri.Query) ||
            !string.IsNullOrEmpty(baseUri.Fragment))
        {
            throw new ArgumentException("商汤模型列表 Base URL 必须是无凭据、无查询参数的 HTTPS 地址。", nameof(baseUrl));
        }

        var path = baseUri.AbsolutePath.TrimEnd('/');
        if (path.Length == 0)
        {
            path = "/v1";
        }
        else if (!path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            path += "/v1";
        }

        var builder = new UriBuilder(baseUri)
        {
            Path = path + "/models",
            Query = string.Empty,
            Fragment = string.Empty
        };
        return builder.Uri;
    }

    public static string[] ParseModelIds(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("商汤模型列表响应不符合官方格式：预期包含 data 模型数组。");
        }

        return data.EnumerateArray()
            .Where(static item => item.ValueKind == JsonValueKind.Object && AllowsChat(item))
            .Select(static item => item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id!.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static id => id, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool AllowsChat(JsonElement model)
    {
        if (!model.TryGetProperty("permission", out var permissions) || permissions.ValueKind != JsonValueKind.Array)
        {
            return true;
        }

        var hasExplicitPermission = false;
        foreach (var permission in permissions.EnumerateArray())
        {
            if (permission.ValueKind != JsonValueKind.Object ||
                !permission.TryGetProperty("allow_chat", out var allowChat) ||
                allowChat.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                continue;
            }

            hasExplicitPermission = true;
            if (allowChat.GetBoolean())
            {
                return true;
            }
        }

        return !hasExplicitPermission;
    }
}
