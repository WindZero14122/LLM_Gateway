using System.Net;
using System.Text.Json;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private static async Task<string[]> FetchGeminiModelIdsAsync(string baseUrl, string apiKey)
    {
        if (!GeminiTextProtocolAdapter.IsOfficialEndpoint(baseUrl))
            throw new InvalidOperationException("请选择 Google 官方 Gemini Developer API 地址。");
        var sample = GeminiTextProtocolAdapter.CreateEndpoint(new Uri(baseUrl), "placeholder", streaming: false);
        var root = new Uri(sample.GetLeftPart(UriPartial.Authority) + sample.AbsolutePath[..sample.AbsolutePath.LastIndexOf('/')]);
        using var http = new HttpClient(ProviderHttpTransportDefaults.CreateSocketsHttpHandler(
            useProxy: false, automaticDecompression: DecompressionMethods.All));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = new HashSet<string>(StringComparer.Ordinal);
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        string? pageToken = null;
        for (var page = 0; page < 20; page++)
        {
            var builder = new UriBuilder(root) { Query = "pageSize=100" +
                (pageToken is null ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken)) };
            using var request = new HttpRequestMessage(HttpMethod.Get, builder.Uri);
            request.Headers.Add("x-goog-api-key", apiKey);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"Gemini 模型列表请求失败（HTTP {(int)response.StatusCode}）。");
            await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false),
                cancellationToken: timeout.Token).ConfigureAwait(false);
            var payload = document.RootElement;
            if (payload.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
            {
                foreach (var model in models.EnumerateArray())
                {
                    if (model.TryGetProperty("supportedGenerationMethods", out var methods) && methods.ValueKind == JsonValueKind.Array &&
                        methods.EnumerateArray().Any(method => method.ValueKind == JsonValueKind.String && method.GetString() == "generateContent") &&
                        model.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
                        name.GetString() is { } modelName && modelName.StartsWith("models/", StringComparison.Ordinal))
                        result.Add(modelName["models/".Length..]);
                }
            }
            if (!payload.TryGetProperty("nextPageToken", out var next) || next.ValueKind != JsonValueKind.String ||
                string.IsNullOrEmpty(pageToken = next.GetString()))
                return result.Order(StringComparer.Ordinal).ToArray();
            if (pageToken.Length > 4096 || !tokens.Add(pageToken))
                break;
        }
        throw new InvalidOperationException("Gemini 模型列表分页未完成，请重试或手动添加模型 ID。");
    }
}
