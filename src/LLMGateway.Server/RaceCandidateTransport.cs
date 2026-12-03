using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;
using LLMGateway.Providers.Codex;

namespace LLMGateway.Server;

/// <summary>Runs one explicit pool member through the same direct provider adapters as normal requests.</summary>
public sealed class RaceCandidateTransport(IServiceProvider services)
{
    private const int MaxRequestBodyBytes = 20 * 1024 * 1024;
    private const long PipePauseWriterThreshold = 64 * 1024;
    private static readonly string[] ForwardedHeaders =
    [
        "x-opencode-client", "x-opencode-project", "x-opencode-session", "x-opencode-request",
        "x-session-affinity", "x-session-id", "x-conversation-id", "x-cmd-zdr", "session-id", "session_id",
        .. CodexRoutingHeaders.Names
    ];

    private readonly IServiceProvider _services = services ?? throw new ArgumentNullException(nameof(services));

    public async Task<RaceCandidateResponse> OpenAsync(
        ProviderModel model,
        string publicModelId,
        string rawChatJson,
        IHeaderDictionary headers,
        string requestId,
        CancellationToken cancellationToken,
        string? upstreamModelId = null,
        GatewayAuthenticationPartition? caller = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicModelId);
        ArgumentNullException.ThrowIfNull(rawChatJson);
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        var requestBytes = Encoding.UTF8.GetByteCount(rawChatJson);
        if (requestBytes > MaxRequestBodyBytes)
        {
            throw new RequestBodyTooLargeException(
                MaxRequestBodyBytes,
                requestBytes,
                RequestBodyTooLargeFailurePhase.SerializedBody);
        }

        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pipe = new Pipe(new PipeOptions(
            pauseWriterThreshold: PipePauseWriterThreshold,
            resumeWriterThreshold: PipePauseWriterThreshold / 2,
            useSynchronizationContext: false));
        var context = new DefaultHttpContext
        {
            RequestServices = _services,
            TraceIdentifier = requestId
        };
        context.RequestAborted = lifetime.Token;
        GatewayAuthenticationPartitionAccessor.Set(context, caller);
        var turnBoundary = new RaceResponsesTurnBoundary();
        context.Features.Set(turnBoundary);
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        foreach (var headerName in ForwardedHeaders)
        {
            if (headers.TryGetValue(headerName, out var value) &&
                (!CodexRoutingHeaders.IsAllowed(headerName) ||
                    (value.Count == 1 && CodexRoutingHeaders.IsValidValue(value[0]))))
            {
                context.Request.Headers[headerName] = value;
            }
        }

        var firstOutputOrComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var responseBody = new CandidateResponseStream(
            pipe.Writer,
            () =>
            {
                ChatCompletionProxy.MarkCandidateResponseStarted(context);
                firstOutputOrComplete.TrySetResult();
            },
            publicModelId,
            OpenAiRequestJson.IsStreamingRequest(rawChatJson),
            () => context.Response.StatusCode is >= 200 and < 300);
        var proxy = _services.GetRequiredService<ChatCompletionProxy>();
        context.Response.Body = responseBody;
        var producer = ProduceAsync(
            proxy,
            context,
            model,
            publicModelId,
            rawChatJson,
            upstreamModelId,
            responseBody,
            pipe.Writer,
            firstOutputOrComplete);

        try
        {
            await Task.WhenAny(firstOutputOrComplete.Task, producer).ConfigureAwait(false);
            await firstOutputOrComplete.Task.ConfigureAwait(false);

            var responseMessage = new HttpResponseMessage((HttpStatusCode)context.Response.StatusCode)
            {
                Content = new StreamContent(pipe.Reader.AsStream(leaveOpen: true))
            };
            responseMessage.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(
                context.Response.ContentType ?? "application/json", out var mediaType)
                ? mediaType
                : new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            if (context.Response.Headers.TryGetValue("Retry-After", out var retryAfter))
            {
                responseMessage.Headers.TryAddWithoutValidation("Retry-After", retryAfter.ToArray());
            }
            return new RaceCandidateResponse(new UpstreamResponse(responseMessage), producer, lifetime, pipe.Reader, context, turnBoundary);
        }
        catch
        {
            lifetime.Cancel();
            await pipe.Reader.CompleteAsync().ConfigureAwait(false);
            try
            {
                await producer.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            lifetime.Dispose();
            throw;
        }
    }

    private static async Task ProduceAsync(
        ChatCompletionProxy proxy,
        HttpContext context,
        ProviderModel model,
        string publicModelId,
        string rawChatJson,
        string? upstreamModelId,
        CandidateResponseStream responseBody,
        PipeWriter writer,
        TaskCompletionSource firstOutputOrComplete)
    {
        Exception? failure = null;
        try
        {
            await proxy.ForwardCandidateAsync(context, model, publicModelId, rawChatJson, upstreamModelId).ConfigureAwait(false);
            await responseBody.CompleteAsync().ConfigureAwait(false);
            var usage = ChatCompletionProxy.GetCapturedUsage(context);
            if (usage is { FinalStatus: not LogicalRequestStatus.Succeeded and not LogicalRequestStatus.Cancelled } &&
                context.Response.StatusCode is >= 200 and < 300)
            {
                throw new IOException($"The candidate proxy completed with HTTP {usage.FinalStatusCode} ({usage.FinalStatus}).");
            }
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            firstOutputOrComplete.TrySetResult();
            if (failure is not null && responseBody.HasDeliveredTerminal)
            {
                // Terminal was already flushed and emitted to the pipe. Complete the writer cleanly
                // so the downstream consumer can drain the terminal frame before handling producer errors.
                await writer.CompleteAsync(null).ConfigureAwait(false);
            }
            else
            {
                await writer.CompleteAsync(failure).ConfigureAwait(false);
            }
        }

        if (failure is not null && !responseBody.HasDeliveredTerminal)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    public sealed class RaceCandidateResponse : IAsyncDisposable
    {
        private readonly Task _producer;
        private readonly CancellationTokenSource _lifetime;
        private readonly PipeReader _reader;
        private readonly HttpContext _context;
        private int _disposed;

        internal RaceCandidateResponse(
            UpstreamResponse response,
            Task producer,
            CancellationTokenSource lifetime,
            PipeReader reader,
            HttpContext context,
            RaceResponsesTurnBoundary turnBoundary)
        {
            Response = response;
            _producer = producer;
            _lifetime = lifetime;
            _reader = reader;
            _context = context;
            TurnBoundary = turnBoundary;
        }

        public UpstreamResponse Response { get; }

        public UsageRecord? Usage => ChatCompletionProxy.GetCapturedUsage(_context);

        internal RaceResponsesTurnBoundary TurnBoundary { get; }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _lifetime.Cancel();
            await Response.DisposeAsync().ConfigureAwait(false);
            await _reader.CompleteAsync().ConfigureAwait(false);
            try
            {
                await _producer.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
            finally
            {
                _lifetime.Dispose();
            }
        }
    }

    private sealed class CandidateResponseStream(
        PipeWriter writer,
        Action onOutput,
        string publicModelId,
        bool streaming,
        Func<bool> isSuccessfulStatus) : Stream
    {
        private readonly Stream _stream = writer.AsStream(leaveOpen: true);
        private readonly MemoryStream _pending = new();
        private long _totalBytes;
        private bool _completed;
        private bool _terminal;
        private bool _hasDeliveredTerminal;
        private const int MaxResponseBodyBytes = 20 * 1024 * 1024;

        public bool HasDeliveredTerminal => _hasDeliveredTerminal;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => FlushAsync(CancellationToken.None).GetAwaiter().GetResult();
        public override Task FlushAsync(CancellationToken cancellationToken) => FlushFramesAsync(cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Write(ReadOnlySpan<byte> buffer) => WriteAsync(buffer.ToArray()).AsTask().GetAwaiter().GetResult();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _totalBytes += buffer.Length;
            if (_totalBytes > MaxResponseBodyBytes)
            {
                throw new UpstreamResponseTooLargeException();
            }

            _pending.Write(buffer.Span);
            return streaming ? new ValueTask(FlushFramesAsync(cancellationToken)) : ValueTask.CompletedTask;
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public async Task CompleteAsync()
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            if (streaming)
            {
                if (!isSuccessfulStatus())
                {
                    var errorBody = _pending.ToArray();
                    _pending.SetLength(0);
                    await EmitAsync(errorBody, CancellationToken.None).ConfigureAwait(false);
                    return;
                }

                if (!_terminal)
                {
                    throw new EndOfStreamException("The upstream chat stream ended before its terminal event.");
                }

                if (_pending.Length > 0)
                {
                    var trailing = RewriteSseFrame(_pending.ToArray());
                    _pending.SetLength(0);
                    await EmitAsync(trailing, CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    await _stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            else
            {
                var body = RewriteJson(_pending.ToArray());
                _pending.SetLength(0);
                await EmitAsync(body, CancellationToken.None).ConfigureAwait(false);
            }
        }

        private async Task FlushFramesAsync(CancellationToken cancellationToken)
        {
            if (!streaming)
            {
                return;
            }

            var bytes = _pending.ToArray();
            var consumed = 0;
            for (var index = 0; index < bytes.Length; index++)
            {
                var delimiterLength = bytes.AsSpan(index).StartsWith("\r\n\r\n"u8) ? 4
                    : bytes.AsSpan(index).StartsWith("\n\n"u8) ? 2
                    : 0;
                if (delimiterLength == 0)
                {
                    continue;
                }

                await EmitAsync(RewriteSseFrame(bytes.AsSpan(consumed, index + delimiterLength - consumed).ToArray()), cancellationToken).ConfigureAwait(false);
                consumed = index + delimiterLength;
                index = consumed - 1;
            }

            if (consumed > 0)
            {
                _pending.SetLength(0);
                _pending.Write(bytes.AsSpan(consumed));
            }

            if (consumed == 0)
            {
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task EmitAsync(byte[] bytes, CancellationToken cancellationToken)
        {
            if (bytes.Length > 0)
            {
                onOutput();
                await _stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (_terminal)
                {
                    _hasDeliveredTerminal = true;
                }
            }
        }

        private byte[] RewriteSseFrame(byte[] frame)
        {
            var text = Encoding.UTF8.GetString(frame);
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].TrimEnd('\r');
                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    var eventName = line[6..].Trim();
                    if (eventName is "response.completed" or "response.done" or "response.failed" or "response.incomplete")
                    {
                        _terminal = true;
                    }
                    continue;
                }

                if (!line.StartsWith("data:", StringComparison.Ordinal))
                {
                    continue;
                }
                var data = line[5..];
                if (data.StartsWith(" ", StringComparison.Ordinal)) data = data[1..];
                if (data is "[DONE]" or "[done]")
                {
                    _terminal = true;
                    continue;
                }

                try
                {
                    var json = JsonNode.Parse(data);
                    if (json is JsonObject root)
                    {
                        if (root.ContainsKey("model") || root.ContainsKey("choices"))
                        {
                            root["model"] = publicModelId;
                            lines[i] = "data: " + root.ToJsonString();
                        }

                        if (root["choices"] is JsonArray choices && choices.Any(choice => choice?["finish_reason"] is not null))
                        {
                            _terminal = true;
                        }

                        var type = root["type"]?.GetValue<string>();
                        if (type is "response.completed" or "response.done" or "response.failed" or "response.incomplete")
                        {
                            _terminal = true;
                        }
                    }
                }
                catch (System.Text.Json.JsonException)
                {
                }
            }


            return Encoding.UTF8.GetBytes(string.Join('\n', lines));
        }

        private byte[] RewriteJson(byte[] body)
        {
            if (body.Length == 0)
            {
                return body;
            }

            try
            {
                var json = JsonNode.Parse(body);
                if (json is JsonObject root && (root.ContainsKey("model") || root.ContainsKey("choices")))
                {
                    root["model"] = publicModelId;
                    return Encoding.UTF8.GetBytes(root.ToJsonString());
                }
            }
            catch (System.Text.Json.JsonException)
            {
            }

            return body;
        }
    }
}
