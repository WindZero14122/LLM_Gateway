namespace LLMGateway.Providers;

public enum UpstreamAuthentication
{
    Bearer,
    ApiKeyHeader
}

/// <summary>A raw OpenAI-compatible request ready to send upstream.</summary>
public sealed record UpstreamRequest(
    Uri Endpoint,
    string ApiKey,
    string RawJson,
    bool IsStreaming,
    IReadOnlyDictionary<string, string>? Headers = null,
    UpstreamAuthentication Authentication = UpstreamAuthentication.Bearer);

/// <summary>
/// Owns the upstream response. Dispose it when the downstream request ends so
/// cancellation closes the upstream connection quickly.
/// </summary>
public sealed class UpstreamResponse : IAsyncDisposable, IDisposable
{
    public UpstreamResponse(HttpResponseMessage message)
    {
        Message = message ?? throw new ArgumentNullException(nameof(message));
    }

    public HttpResponseMessage Message { get; }

    public int StatusCode => (int)Message.StatusCode;

    public bool IsSuccessStatusCode => Message.IsSuccessStatusCode;

    public HttpContent Content => Message.Content;

    public Task<Stream> OpenStreamAsync(CancellationToken cancellationToken = default)
        => Message.Content.ReadAsStreamAsync(cancellationToken);

    public void Dispose() => Message.Dispose();

    public ValueTask DisposeAsync()
    {
        Message.Dispose();
        return ValueTask.CompletedTask;
    }
}

public interface IUpstreamClient
{
    Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default);
}
