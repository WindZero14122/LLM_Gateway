using System.Net.Http.Headers;
using System.Text;
using LLMGateway.Core;

namespace LLMGateway.Providers.Codex;

/// <summary>Raw Codex Responses client. It intentionally does not translate JSON.</summary>
public sealed class CodexResponsesClient
{
    private readonly HttpClient _httpClient;
    private readonly ICodexConfigurationAccessor _configuration;

    public CodexResponsesClient(HttpClient httpClient, CodexCompatibilityProfile profile)
        : this(httpClient, new FixedCodexConfigurationAccessor(CodexOAuthOptions.Unconfigured(), profile))
    {
    }

    public CodexResponsesClient(HttpClient httpClient, ICodexConfigurationAccessor configuration)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    }

    public async Task<UpstreamResponse> SendAsync(
        string accessToken,
        string rawJson,
        bool streaming,
        CancellationToken cancellationToken = default,
        string? chatGptAccountId = null,
        string? sessionId = null,
        IReadOnlyDictionary<string, string>? forwardedHeaders = null,
        bool preserveNativeSessionId = false,
        string? detectedClientVersion = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);
        var profile = _configuration.CompatibilityProfile.WithDetectedClientVersion(detectedClientVersion);
        if (!profile.Enabled)
        {
            throw new OAuthTokenException("codex_protocol_profile_unconfigured", "The Codex execution protocol profile is not configured.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, profile.ResponsesEndpoint)
        {
            Content = new StringContent(rawJson, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.TryAddWithoutValidation("originator", profile.Originator);
        request.Headers.TryAddWithoutValidation("User-Agent", profile.UserAgent);
        request.Headers.TryAddWithoutValidation("Version", profile.ClientVersion);
        request.Headers.TryAddWithoutValidation("OpenAI-Beta", CodexOAuthDefaults.ResponsesBeta);
        if (!preserveNativeSessionId)
            request.Headers.TryAddWithoutValidation("session-id", CodexRoutingHeaders.ResolveSessionId(rawJson, sessionId));
        else if (CodexRoutingHeaders.IsValidValue(sessionId) && sessionId!.Length <= 512)
            request.Headers.TryAddWithoutValidation("session-id", sessionId);
        if (forwardedHeaders is not null)
        {
            foreach (var (name, value) in forwardedHeaders)
            {
                if (CodexRoutingHeaders.IsAllowed(name) && CodexRoutingHeaders.IsValidValue(value))
                    request.Headers.TryAddWithoutValidation(name, value);
            }
        }
        if (!string.IsNullOrWhiteSpace(chatGptAccountId))
        {
            request.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", chatGptAccountId);
        }
        if (streaming)
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        }

        var observer = LLMGateway.Core.Diagnostics.DiagnosticExecution.Current?.BeginAttempt(
            "CodexOAuth", profile.ResponsesEndpoint.ToString(), null, "Responses", rawJson);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            observer?.Invoke((int)response.StatusCode, stopwatch.ElapsedMilliseconds, null,
                response.Headers.TryGetValues("x-request-id", out var ids) ? ids.FirstOrDefault() : null);
            return new UpstreamResponse(response);
        }
        catch (Exception exception)
        {
            observer?.Invoke(0, stopwatch.ElapsedMilliseconds, exception.GetType().Name, null);
            throw;
        }
    }
}
