using System.Net;
using System.Net.Http.Headers;
using LLMGateway.Core;

namespace LLMGateway.Providers.Antigravity;

/// <summary>
/// Safe feasibility probe for Antigravity OAuth. It does not read CPA/agy state,
/// extract client secrets, or attempt an authenticated request.
/// </summary>
public sealed class AntigravityOAuthProbe
{
    private readonly HttpClient _httpClient;

    public AntigravityOAuthProbe(HttpClient httpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public async Task<AntigravityProbeResult> ProbeAsync(Uri metadataEndpoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadataEndpoint);
        if (!metadataEndpoint.IsAbsoluteUri || metadataEndpoint.Scheme is not ("https" or "http"))
        {
            throw new ArgumentException("The probe endpoint must be an absolute HTTP(S) URI.", nameof(metadataEndpoint));
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, metadataEndpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new AntigravityProbeResult(false, "authentication_required", null);
        }
        if (!response.IsSuccessStatusCode)
        {
            return new AntigravityProbeResult(false, $"http_{(int)response.StatusCode}", null);
        }

        var contentType = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(contentType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            return new AntigravityProbeResult(false, "not_json", contentType);
        }

        return new AntigravityProbeResult(true, "metadata_endpoint_reachable", contentType);
    }
}

public sealed record AntigravityProbeResult(bool IsReachable, string Code, string? ContentType);
