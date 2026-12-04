using System.Text;
using LLMGateway.Providers.Codex;
using Microsoft.Extensions.Primitives;

namespace LLMGateway.Server;

/// <summary>
/// Coordinates response stream buffering, checkpoint delivery, and local fallback
/// recovery during Responses API compaction turns.
/// </summary>
internal sealed class ResponsesCompactionCoordinator : IDisposable
{
    private readonly HttpContext _context;
    private readonly string _modelId;
    private readonly bool _requestWasStreaming;
    private readonly string _compactionHistory;
    private readonly string? _priorCompactionEnvelope;
    private readonly Action<string, bool> _storeCompletedReplay;
    private MemoryStream? _buffer;
    private Stream? _originalResponseBody;
    private KeyValuePair<string, StringValues>[]? _originalHeaders;

    public ResponsesCompactionCoordinator(
        HttpContext context,
        string modelId,
        bool requestWasStreaming,
        string compactionHistory,
        string? priorCompactionEnvelope,
        Action<string, bool> storeCompletedReplay)
    {
        _context = context;
        _modelId = modelId;
        _requestWasStreaming = requestWasStreaming;
        _compactionHistory = compactionHistory;
        _priorCompactionEnvelope = priorCompactionEnvelope;
        _storeCompletedReplay = storeCompletedReplay;
    }

    public int? AttemptStatus { get; private set; }
    public bool LocalFallback { get; private set; }
    public bool Delivered { get; private set; }
    public bool IsBuffering => _originalResponseBody is not null;

    public void BeginCapture()
    {
        _originalResponseBody = _context.Response.Body;
        _originalHeaders = _context.Response.Headers.ToArray();
        _buffer = new MemoryStream();
        _context.Response.Body = _buffer;
    }

    public void RestoreResponseBuffers()
    {
        // A compaction turn buffers the summarizer answer; every error path
        // has to put the real response stream back before writing anything.
        if (_originalResponseBody is not null)
        {
            _context.Response.Body = _originalResponseBody;
            _originalResponseBody = null;
        }
    }

    public async Task<bool> TryDeliverLocalAsync(int status, string reason)
    {
        if (_originalResponseBody is null ||
            _context.Response.HasStarted ||
            _context.RequestAborted.IsCancellationRequested ||
            !CodexCompactionRelay.TryBuildResume(
                _compactionHistory,
                _priorCompactionEnvelope,
                null,
                false,
                _requestWasStreaming,
                _modelId,
                reason,
                out var compact))
        {
            return false;
        }

        await DeliverAsync(compact, status).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> CompleteBufferedTurnAsync(
        ResponsesEndpoint.UsageCapture usageCapture,
        Func<int, string, string, Task> writeErrorAsync)
    {
        if (!IsBuffering || _buffer is null)
        {
            return false;
        }

        var upstreamPayload = usageCapture.ResponsePayload ?? Encoding.UTF8.GetString(_buffer.ToArray());
        var upstreamStreaming = usageCapture.ResponseStreaming ?? false;
        var upstreamStatusCode = _context.Response.StatusCode;
        if (upstreamStatusCode is >= 200 and < 300)
        {
            if (CodexCompactionRelay.TryBuildResume(
                _compactionHistory,
                _priorCompactionEnvelope,
                upstreamPayload,
                upstreamStreaming,
                _requestWasStreaming,
                _modelId,
                null,
                out var compact))
            {
                await DeliverAsync(compact, usageCapture.TransportFailureCode ?? upstreamStatusCode).ConfigureAwait(false);
                return true;
            }

            RestoreResponseBuffers();
            await writeErrorAsync(
                StatusCodes.Status502BadGateway,
                "No readable context was available to finish compaction.",
                "compaction_summary_unavailable").ConfigureAwait(false);
            return true;
        }

        if (!CodexCompactionRelay.IsNonRecoverableAttempt(upstreamStatusCode, usageCapture.FailureReason) &&
            CodexCompactionRelay.IsRecoverableSummaryFailure(upstreamStatusCode, upstreamPayload) &&
            await TryDeliverLocalAsync(upstreamStatusCode, "summary_upstream_error").ConfigureAwait(false))
        {
            return true;
        }

        RestoreResponseBuffers();
        _buffer.Position = 0;
        await _buffer.CopyToAsync(_context.Response.Body, _context.RequestAborted).ConfigureAwait(false);
        return true;
    }

    private async Task DeliverAsync(CodexCompactionRelay.ResumePayload compact, int upstreamStatus)
    {
        RestoreResponseBuffers();
        _context.RequestAborted.ThrowIfCancellationRequested();
        AttemptStatus = upstreamStatus;
        LocalFallback = compact.IsLocal;
        _context.Response.StatusCode = StatusCodes.Status200OK;
        _context.Response.Headers.Clear();
        foreach (var header in _originalHeaders ?? [])
        {
            _context.Response.Headers[header.Key] = header.Value;
        }

        _context.Response.ContentType = compact.Payload.Streaming ? "text/event-stream" : "application/json";
        if (compact.Payload.Streaming)
        {
            _context.Response.Headers.CacheControl = "no-cache";
        }

        await _context.Response.WriteAsync(compact.Payload.ResponsePayload, _context.RequestAborted).ConfigureAwait(false);
        Delivered = true;
        if (!_context.RequestAborted.IsCancellationRequested)
        {
            _storeCompletedReplay(compact.Payload.ResponsePayload, _requestWasStreaming);
        }
    }

    public void Dispose()
    {
        RestoreResponseBuffers();
        _buffer?.Dispose();
        _buffer = null;
    }
}
