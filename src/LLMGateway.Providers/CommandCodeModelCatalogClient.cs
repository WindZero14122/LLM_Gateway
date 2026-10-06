using System.Net.Http.Headers;
using System.Text.Json;

namespace LLMGateway.Providers;

public sealed record CommandCodeModelCatalogEntry(
    string Id,
    string? Name,
    IReadOnlyList<string> SupportedEndpoints,
    int? ContextLength);

public sealed class CommandCodeModelCatalogClient(HttpClient httpClient)
{
    private readonly HttpClient _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));

    public async Task<IReadOnlyList<CommandCodeModelCatalogEntry>> FetchCatalogAsync(
        Uri baseUri,
        string apiKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        if (!baseUri.IsAbsoluteUri)
        {
            throw new ArgumentException("The model catalog base URI must be absolute.", nameof(baseUri));
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, BuildModelsEndpoint(baseUri));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"CommandCode model catalog returned HTTP {(int)response.StatusCode}.");
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParseCatalog(json);
    }

    public static Uri BuildModelsEndpoint(Uri baseUri)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        var path = baseUri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            path += "/models";
        }
        else
        {
            path += "/v1/models";
        }

        return new UriBuilder(baseUri) { Path = path, Query = string.Empty, Fragment = string.Empty }.Uri;
    }

    public static IReadOnlyList<CommandCodeModelCatalogEntry> ParseCatalog(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var entries = new List<CommandCodeModelCatalogEntry>();
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("id", out var idElement) ||
                    idElement.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(idElement.GetString()))
                {
                    continue;
                }

                var name = item.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                    ? nameElement.GetString()
                    : null;
                var endpoints = item.TryGetProperty("supported_endpoints", out var endpointsElement) &&
                                endpointsElement.ValueKind == JsonValueKind.Array
                    ? endpointsElement.EnumerateArray()
                        .Where(static endpoint => endpoint.ValueKind == JsonValueKind.String)
                        .Select(static endpoint => endpoint.GetString()!)
                        .ToArray()
                    : [];
                int? contextLength = null;
                if (item.TryGetProperty("context_length", out var contextElement) &&
                    contextElement.ValueKind == JsonValueKind.Number &&
                    contextElement.TryGetInt32(out var parsedContextLength) && parsedContextLength > 0)
                {
                    contextLength = parsedContextLength;
                }

                entries.Add(new CommandCodeModelCatalogEntry(idElement.GetString()!.Trim(), name, endpoints, contextLength));
            }

            return entries;
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
