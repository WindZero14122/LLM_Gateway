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

    public Task<UpstreamResponse> SendAsync(
        string accessToken,
        string rawJson,
        bool streaming,
        CancellationToken cancellationToken = default,
        string? chatGptAccountId = null,
        string? sessionId = null,
        IReadOnlyDictionary<string, string>? forwardedHeaders = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);
        return SendCoreAsync(accessToken, new StringContent(rawJson, Encoding.UTF8, "application/json"),
            rawJson, default, streaming, cancellationToken, chatGptAccountId,
            CodexRoutingHeaders.ResolveSessionId(rawJson, sessionId), forwardedHeaders);
    }

    public Task<UpstreamResponse> SendAsync(
        string accessToken,
        ReadOnlyMemory<byte> utf8Json,
        bool streaming,
        CancellationToken cancellationToken,
        string? chatGptAccountId,
        string resolvedSessionId,
        IReadOnlyDictionary<string, string>? forwardedHeaders)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        var content = new ReadOnlyMemoryContent(utf8Json);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return SendCoreAsync(accessToken, content, null, utf8Json,
            streaming, cancellationToken, chatGptAccountId, resolvedSessionId, forwardedHeaders);
    }

    private async Task<UpstreamResponse> SendCoreAsync(
        string accessToken,
        HttpContent content,
        string? diagnosticJson,
        ReadOnlyMemory<byte> diagnosticUtf8,
        bool streaming,
        CancellationToken cancellationToken,
        string? chatGptAccountId,
        string resolvedSessionId,
        IReadOnlyDictionary<string, string>? forwardedHeaders)
    {
        using var requestContent = content;
        var profile = _configuration.CompatibilityProfile;
        if (!profile.Enabled)
        {
            throw new OAuthTokenException("codex_protocol_profile_unconfigured", "The Codex execution protocol profile is not configured.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, profile.ResponsesEndpoint)
        {
            Content = requestContent
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.TryAddWithoutValidation("originator", profile.Originator);
        request.Headers.TryAddWithoutValidation("User-Agent", profile.UserAgent);
        request.Headers.TryAddWithoutValidation("Version", profile.ClientVersion);
        request.Headers.TryAddWithoutValidation("OpenAI-Beta", CodexOAuthDefaults.ResponsesBeta);
        request.Headers.TryAddWithoutValidation("session-id", resolvedSessionId);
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

        var diagnostics = LLMGateway.Core.Diagnostics.DiagnosticExecution.Current;
        var observer = diagnosticJson is null
            ? diagnostics?.BeginAttempt("CodexOAuth", profile.ResponsesEndpoint.ToString(), null, "Responses", diagnosticUtf8)
            : diagnostics?.BeginAttempt("CodexOAuth", profile.ResponsesEndpoint.ToString(), null, "Responses", diagnosticJson);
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
