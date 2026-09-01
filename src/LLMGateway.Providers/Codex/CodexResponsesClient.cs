using System.Net.Http.Headers;
using System.Text;
using LLMGateway.Core;

namespace LLMGateway.Providers.Codex;

/// <summary>Raw Codex Responses client. It intentionally does not translate JSON.</summary>
public sealed class CodexResponsesClient
{
    private readonly HttpClient _httpClient;
    private readonly CodexCompatibilityProfile _profile;

    public CodexResponsesClient(HttpClient httpClient, CodexCompatibilityProfile profile)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
    }

    public async Task<UpstreamResponse> SendAsync(
        string accessToken,
        string rawJson,
        bool streaming,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);

        using var request = new HttpRequestMessage(HttpMethod.Post, _profile.ResponsesEndpoint)
        {
            Content = new StringContent(rawJson, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.TryAddWithoutValidation("originator", _profile.Originator);
        request.Headers.TryAddWithoutValidation("User-Agent", _profile.UserAgent);
        if (streaming)
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        }

        var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        return new UpstreamResponse(response);
    }
}
