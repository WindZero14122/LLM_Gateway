namespace LLMGateway.Server.OAuth;

using LLMGateway.Providers;

/// <summary>
/// Raised when an Antigravity upstream send fails at the transport layer and the
/// bounded retry budget is exhausted, so callers can distinguish a dead upstream
/// connection from a protocol or credential failure.
/// </summary>
public sealed class AntigravityTransportException : InvalidOperationException
{
    public AntigravityTransportException(
        string code,
        string message,
        int sendAttempts,
        Exception innerException,
        IReadOnlyList<UpstreamTransportAttempt>? attempts = null)
        : base(message, innerException)
    {
        Code = code;
        SendAttempts = sendAttempts;
        Attempts = attempts ?? [];
    }

    /// <summary>Stable machine-readable code, for example <c>antigravity_transport_failed</c>.</summary>
    public string Code { get; }

    /// <summary>How many upstream sends were attempted before giving up.</summary>
    public int SendAttempts { get; }

    public IReadOnlyList<UpstreamTransportAttempt> Attempts { get; }
}
