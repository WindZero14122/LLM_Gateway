using System.Net.Http.Headers;
using System.Text;

namespace LLMGateway.Providers;

/// <summary>
/// Sends raw OpenAI-compatible payloads without converting them to a limited
/// DTO. Unknown client fields therefore remain intact.
/// </summary>
public sealed class OpenAiCompatibleUpstreamClient(HttpClient httpClient) : IUpstreamClient
{
    private readonly HttpClient _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));

    public async Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Endpoint.IsAbsoluteUri)
        {
            throw new ArgumentException("The upstream endpoint must be absolute.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.ApiKey))
        {
            throw new ArgumentException("An upstream API key is required.", nameof(request));
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, request.Endpoint)
        {
            Content = new StringContent(request.RawJson ?? throw new ArgumentNullException(nameof(request.RawJson)), Encoding.UTF8, "application/json")
        };
        if (request.Authentication == UpstreamAuthentication.ApiKeyHeader)
        {
            message.Headers.TryAddWithoutValidation("x-api-key", request.ApiKey);
        }
        else
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", request.ApiKey);
        }
        if (request.IsStreaming)
        {
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        }

        if (request.Headers is not null)
        {
            foreach (var header in request.Headers)
            {
                if (request.Authentication == UpstreamAuthentication.ApiKeyHeader &&
                    string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (request.IsStreaming && string.Equals(header.Key, "Accept", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!message.Headers.TryAddWithoutValidation(header.Key, header.Value))
                {
                    message.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }
        }

        var response = await _httpClient.SendAsync(
            message,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        return new UpstreamResponse(response);
    }
}
