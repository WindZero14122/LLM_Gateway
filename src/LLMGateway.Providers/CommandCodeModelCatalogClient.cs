using System.Net.Http.Headers;
using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Providers;

public sealed record CommandCodeModelCatalogEntry(
    string Id,
    string? Name,
    IReadOnlyList<string> SupportedEndpoints,
    int? ContextLength);

public sealed class CommandCodeModelCatalogClient(HttpClient httpClient, IProviderHttpClientResolver? httpClientResolver = null)
{
    private readonly HttpClient _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    private readonly IProviderHttpClientResolver _httpClientResolver = httpClientResolver ?? ProviderHttpClientResolver.Shared;

    public async Task<IReadOnlyList<CommandCodeModelCatalogEntry>> FetchCatalogAsync(
        Uri baseUri,
        string apiKey,
        CancellationToken cancellationToken = default,
        ProviderNetworkOptions? networkOptions = null)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        if (!baseUri.IsAbsoluteUri)
        {
            throw new ArgumentException("The model catalog base URI must be absolute.", nameof(baseUri));
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, BuildModelsEndpoint(baseUri));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        using var clientLease = networkOptions is null
            ? null
            : _httpClientResolver.AcquireClient(networkOptions, ProviderHttpPurpose.Catalog);
        var client = clientLease?.Client ?? _httpClient;
        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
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
        => TryParseCatalog(json, out var entries) ? entries : [];

    public static bool TryParseCatalog(string json, out IReadOnlyList<CommandCodeModelCatalogEntry> entries)
    {
        entries = [];
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var parsed = new List<CommandCodeModelCatalogEntry>();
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

                parsed.Add(new CommandCodeModelCatalogEntry(idElement.GetString()!.Trim(), name, endpoints, contextLength));
            }

            entries = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
