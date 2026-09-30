using System.Net.Http.Headers;
using System.Text.Json;

namespace LLMGateway.Providers;

/// <summary>Discovers model IDs through SenseNova's documented model catalog API.</summary>
public sealed class SenseNovaModelCatalogClient(HttpClient httpClient)
{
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
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException(
                $"商汤模型列表接口返回 HTTP {(int)response.StatusCode}。官方接口使用 GET https://token.sensenova.cn/v1/models 并通过 Bearer API Key 鉴权；请检查 Base URL 和是否已保存有效的商汤 API Key。密钥应为控制台生成的单个令牌，不要包含“Bearer”前缀。");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"商汤模型列表接口返回 HTTP {(int)response.StatusCode}。请确认 Base URL 为 HTTPS 并可访问。");
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParseModelIds(json);
    }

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
            .Where(static item => item.ValueKind == JsonValueKind.Object)
            .Select(static item => item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id!.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static id => id, StringComparer.Ordinal)
            .ToArray();
    }
}
