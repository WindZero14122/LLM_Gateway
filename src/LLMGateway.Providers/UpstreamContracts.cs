using LLMGateway.Core;

namespace LLMGateway.Providers;

public enum UpstreamAuthentication
{
    Bearer,
    ApiKeyHeader,
    GoogleApiKeyHeader
}

public sealed record UpstreamTransportAttempt(
    int AttemptIndex,
    int StatusCode,
    long DurationMs,
    string? FailureReason = null,
    string? TraceId = null,
    bool RetryScheduled = false,
    string? OAuthAccountScopeKey = null,
    string? ProviderCredentialId = null);

public sealed class UpstreamAttemptCollector
{
    private readonly List<UpstreamTransportAttempt> _attempts = [];
    private readonly object _sync = new();

    public void Add(UpstreamTransportAttempt attempt)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        lock (_sync)
        {
            _attempts.Add(attempt);
        }
    }

    public IReadOnlyList<UpstreamTransportAttempt> Attempts
    {
        get
        {
            lock (_sync)
            {
                return _attempts.ToArray();
            }
        }
    }
}

public sealed record UpstreamExecutionContext(
    ProviderKind Kind,
    string BaseUrl,
    string? UpstreamModelId = null,
    UpstreamProtocol? Protocol = null,
    bool AllowRetry = true,
    UpstreamAttemptCollector? AttemptCollector = null,
    bool AllowCompactionServerErrorRetry = false,
    ProviderNetworkOptions? NetworkOptions = null,
    bool AllowCompactionRateLimitRetry = false,
    bool AllowDirectResponsesTlsRetry = false,
    bool AllowInferenceRateLimitRetry = false,
    string? ProviderCredentialId = null,
    Func<IReadOnlySet<string>, UpstreamCredential?>? AuthenticationFailoverResolver = null,
    string? ProviderId = null,
    int? ProviderCredentialRevision = null,
    UpstreamProtocol? ProviderProtocol = null);

public sealed record UpstreamCredential(string? CredentialId, string ApiKey);

public interface IProviderCredentialDispatchValidator
{
    ValueTask<string?> ValidateAsync(
        ProviderKind kind,
        string providerId,
        string? credentialId,
        string apiKey,
        string baseUrl,
        UpstreamProtocol protocol,
        int? expectedCredentialRevision,
        CancellationToken cancellationToken = default);
}

public class ProviderCredentialDispatchException(string code, Exception? innerException = null)
    : InvalidOperationException("The provider credential is no longer valid for this request.", innerException)
{
    public string Code { get; } = string.IsNullOrWhiteSpace(code) ? "provider_credential_unavailable" : code;
}

/// <summary>A raw OpenAI-compatible request ready to send upstream.</summary>
public sealed record UpstreamRequest(
    Uri Endpoint,
    string ApiKey,
    string RawJson,
    bool IsStreaming,
    IReadOnlyDictionary<string, string>? Headers = null,
    UpstreamAuthentication Authentication = UpstreamAuthentication.Bearer,
    UpstreamExecutionContext? ExecutionContext = null,
    ReadOnlyMemory<byte>? Utf8Body = null)
{
    private string? _rawJsonBacking = RawJson;

    public string RawJson
    {
        get => !string.IsNullOrEmpty(_rawJsonBacking)
            ? _rawJsonBacking
            : Utf8Body is { } body
                ? System.Text.Encoding.UTF8.GetString(body.Span)
                : _rawJsonBacking ?? string.Empty;
        init => _rawJsonBacking = value;
    }
}

/// <summary>
/// Owns the upstream response. Dispose it when the downstream request ends so
/// cancellation closes the upstream connection quickly.
/// </summary>
public sealed class UpstreamResponse : IAsyncDisposable, IDisposable
{
    private IDisposable? _lifetime;

    public UpstreamResponse(HttpResponseMessage message, IDisposable? lifetime = null)
    {
        Message = message ?? throw new ArgumentNullException(nameof(message));
        _lifetime = lifetime;
    }

    public HttpResponseMessage Message { get; }

    public int StatusCode => (int)Message.StatusCode;

    public bool IsSuccessStatusCode => Message.IsSuccessStatusCode;

    public HttpContent Content => Message.Content;

    public Task<Stream> OpenStreamAsync(CancellationToken cancellationToken = default)
        => Message.Content.ReadAsStreamAsync(cancellationToken);

    public void Dispose()
    {
        try
        {
            Message.Dispose();
        }
        finally
        {
            Interlocked.Exchange(ref _lifetime, null)?.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

public interface IUpstreamClient
{
    Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default);
}
