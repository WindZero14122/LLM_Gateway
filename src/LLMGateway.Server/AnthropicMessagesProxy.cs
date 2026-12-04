using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Server;

public sealed class AnthropicMessagesProxy(
    GatewayCatalog catalog,
    IModelRouter router,
    IProviderCredentialResolver credentials,
    IUpstreamClient upstreamClient,
    IUsageLedger usageLedger,
    IAuditSink auditSink,
    ChatCompletionProxy? chatProxy,
    AnthropicRaceMessagesRelay raceRelay,
    GatewayRuntimeConfiguration? runtimeConfiguration = null)
{
    private readonly GatewayCatalog _catalog = catalog;
    private readonly IModelRouter _router = router;
    private readonly IProviderCredentialResolver _credentials = credentials;
    private readonly IUpstreamClient _upstreamClient = upstreamClient;
    private readonly IUsageLedger _usageLedger = usageLedger;
    private readonly IAuditSink _auditSink = auditSink;
    private readonly ChatCompletionProxy? _chatProxy = chatProxy;
    private readonly AnthropicRaceMessagesRelay _raceRelay = raceRelay;
    private readonly GatewayRuntimeConfiguration? _runtimeConfiguration = runtimeConfiguration;

    public async Task ForwardAsync(HttpContext context, string rawJson, string publicModelId)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicModelId);
        Diagnostics.DiagnosticSession.Current?.CaptureRequest(rawJson, "downstream");
        var exposed = _catalog.FindEnabledByPublicModelId(publicModelId);
        if (exposed is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, $"No enabled exposed model exists for '{publicModelId}'.", "not_found_error").ConfigureAwait(false);
            return;
        }

        if (exposed.IsRace)
        {
            await _raceRelay.ForwardAsync(context, exposed, rawJson).ConfigureAwait(false);
            return;
        }

        var route = _router.Resolve(new RouteRequest(publicModelId));
        if (!route.IsResolved || route.Target is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity, route.Message ?? "The model route is unavailable.", "invalid_request_error").ConfigureAwait(false);
            return;
        }

        var providerModel = _catalog.FindById(route.Target.ProviderModelId);
        var provider = providerModel is null ? null : _catalog.FindProviderById(providerModel.ProviderId);
        if (providerModel is null || !providerModel.IsEnabled || provider is null || !provider.IsEnabled)
        {
            await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "The mapped provider model is unavailable.", "api_error").ConfigureAwait(false);
            return;
        }

        if (BailianSystemOneProtocol.IsRoute(provider, providerModel))
        {
            await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity, "Use /v1/systemone for this model.", "invalid_request_error").ConfigureAwait(false);
            return;
        }

        var upstreamModel = route.Target.Mapping.ResolveModelId(providerModel);
        Diagnostics.DiagnosticSession.Current?.Route(provider, providerModel, upstreamModel);
        var protocol = providerModel.ProtocolOverride ?? provider.Protocol;
        if (protocol == UpstreamProtocol.AnthropicMessages)
        {
            await ForwardNativeAsync(context, rawJson, exposed.PublicModelId, provider, providerModel, upstreamModel).ConfigureAwait(false);
            return;
        }

        var upstreamExecutionStarted = false;
        try
        {
            if (ContainsNonPortableThinkingSignature(rawJson))
                throw new ProtocolAdapterException("non_portable_thinking_signature", "A thinking signature cannot be preserved when routing to this upstream protocol.", "messages");
            var chatJson = AnthropicMessagesProtocolAdapter.AnthropicMessagesToChatCompletions(rawJson, exposed.PublicModelId);
            var synthetic = CreateChatContext(context, chatJson, exposed.PublicModelId);
            if (IsStreaming(rawJson))
            {
                await using var bridge = new ChatToAnthropicMessagesStream(context, exposed.PublicModelId);
                synthetic.Response.Body = bridge;
                upstreamExecutionStarted = true;
                await (_chatProxy ?? throw new InvalidOperationException("Chat proxy is required for cross-protocol Messages routing."))
                    .ForwardAsync(synthetic).ConfigureAwait(false);
                if (context.RequestAborted.IsCancellationRequested)
                {
                    context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
                    return;
                }
                await bridge.CompleteAsync(context.RequestAborted).ConfigureAwait(false);
                if (synthetic.Response.StatusCode is >= 200 and < 300 && !bridge.HasTerminal && !bridge.HasError)
                {
                    if (bridge.HasOutput) context.Abort();
                    else await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                        "The upstream stream ended without a terminal event.", "api_error").ConfigureAwait(false);
                    return;
                }
                if (!bridge.HasOutput) context.Response.StatusCode = synthetic.Response.StatusCode;
                if (synthetic.Response.StatusCode is < 200 or >= 300 && !bridge.HasOutput)
                {
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(
                        AnthropicMessagesProtocolAdapter.OpenAiErrorToAnthropicError(Encoding.UTF8.GetString(bridge.CapturedBytes)),
                        context.RequestAborted).ConfigureAwait(false);
                }
            }
            else
            {
                await using var body = new MemoryStream();
                synthetic.Response.Body = body;
                upstreamExecutionStarted = true;
                await (_chatProxy ?? throw new InvalidOperationException("Chat proxy is required for cross-protocol Messages routing."))
                    .ForwardAsync(synthetic).ConfigureAwait(false);
                if (context.RequestAborted.IsCancellationRequested)
                {
                    context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
                    return;
                }
                context.Response.StatusCode = synthetic.Response.StatusCode;
                var response = Encoding.UTF8.GetString(body.ToArray());
                if (synthetic.Response.StatusCode is < 200 or >= 300)
                {
                    await WriteRawAsync(context, AnthropicMessagesProtocolAdapter.OpenAiErrorToAnthropicError(response), context.RequestAborted).ConfigureAwait(false);
                    return;
                }
                try
                {
                    await WriteRawAsync(context, ChatResponseToMessages(response, exposed.PublicModelId), context.RequestAborted).ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                        "The upstream provider returned an invalid response.", "invalid_upstream_response").ConfigureAwait(false);
                }
            }
        }
        catch (ProtocolAdapterException exception)
        {
            if (context.Response.HasStarted) throw;
            await WriteErrorAsync(context, ProtocolAdapterStatus(exception), exception.Message, exception.Code).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            if (context.Response.HasStarted) throw;
            var status = upstreamExecutionStarted ? StatusCodes.Status502BadGateway : StatusCodes.Status400BadRequest;
            await WriteErrorAsync(context, status,
                upstreamExecutionStarted ? "The upstream provider returned an invalid response." : "Invalid Messages request body.",
                upstreamExecutionStarted ? "invalid_upstream_response" : "invalid_request_error").ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
            return;
        }
        catch (Exception exception) when (!context.Response.HasStarted)
        {
            _ = exception;
            await WriteErrorAsync(context, StatusCodes.Status500InternalServerError,
                "The gateway could not complete the request.", "gateway_internal_error").ConfigureAwait(false);
        }
    }

    private async Task ForwardNativeAsync(HttpContext context, string rawJson, string publicModelId, Provider provider, ProviderModel providerModel, string upstreamModelId)
    {
        var started = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        var isStreaming = IsStreaming(rawJson);
        var requestId = context.TraceIdentifier;
        UsageTokens tokens = UsageTokens.Unknown;
        long? ttft = null;
        var status = StatusCodes.Status502BadGateway;
        using var timeout = UpstreamRequestTimeoutPolicy.ResolveSeconds(provider) is int seconds
            ? CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted)
            : null;
        if (timeout is not null) timeout.CancelAfter(TimeSpan.FromSeconds(UpstreamRequestTimeoutPolicy.ResolveSeconds(provider)!.Value));
        var cancellationToken = timeout?.Token ?? context.RequestAborted;
        string? credentialId = null;
        var attemptCollector = new UpstreamAttemptCollector();
        var upstreamRequestStarted = false;
        string? failureReason = null;
        try
        {
            var requestJson = ReplaceModel(rawJson, upstreamModelId);
            var headers = ProviderUpstreamRequestFactory.AnthropicHeaders(
                provider, context.Request.Headers, requestId, preserveDownstreamVersion: true, streaming: isStreaming)!;
            string apiKey;
            Func<IReadOnlySet<string>, UpstreamCredential?>? authenticationFailoverResolver = null;
            if (_runtimeConfiguration is not null)
            {
                var selector = new ProviderCredentialSelector(_runtimeConfiguration);
                var selected = selector.Select(provider);
                apiKey = selected.ApiKey;
                credentialId = selected.CredentialId;
                if (selected.AllowsAuthenticationFailover)
                {
                    authenticationFailoverResolver = excluded =>
                    {
                        var alternative = selector.SelectAlternative(provider, excluded, credentialId);
                        if (alternative is not null) credentialId = alternative.CredentialId;
                        return alternative;
                    };
                }
            }
            else
            {
                try
                {
                    apiKey = _credentials.GetProviderApiKey(provider.Id);
                }
                catch (ProviderCredentialUnavailableException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is KeyNotFoundException or CryptographicException or FormatException)
                {
                    throw new ProviderCredentialUnavailableException("provider_credential_missing", exception);
                }
            }
            upstreamRequestStarted = true;
            await using var response = await _upstreamClient.SendAsync(new UpstreamRequest(
                ProviderUpstreamRequestFactory.AnthropicMessagesEndpoint(provider),
                apiKey,
                requestJson,
                isStreaming,
                headers,
                UpstreamAuthentication.ApiKeyHeader,
                new UpstreamExecutionContext(provider.Kind, provider.BaseUrl, upstreamModelId, UpstreamProtocol.AnthropicMessages,
                    AllowRetry: true, ProviderCredentialId: credentialId,
                    AuthenticationFailoverResolver: authenticationFailoverResolver,
                    AttemptCollector: attemptCollector)), cancellationToken).ConfigureAwait(false);
            status = response.StatusCode;
            context.Response.StatusCode = status;
            context.Response.ContentType = response.Message.Content.Headers.ContentType?.ToString() ?? (isStreaming ? "text/event-stream" : "application/json");
            if (isStreaming && response.IsSuccessStatusCode)
            {
                context.Response.ContentType = "text/event-stream";
                context.Response.Headers.CacheControl = "no-cache";
                await using var stream = await response.OpenStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var limited = UpstreamResponseReader.Limit(stream);
                await using var capturedStream = new MemoryStream();
                var buffer = new byte[16 * 1024];
                var decoder = new UTF8Encoding(false, true).GetDecoder();
                var characterBuffer = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
                var pendingFrame = new StringBuilder();
                var sawMessageStop = false;
                while (true)
                {
                    var read = await limited.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;
                    var charCount = decoder.GetChars(buffer, 0, read, characterBuffer, 0, flush: false);
                    pendingFrame.Append(characterBuffer, 0, charCount);
                    ObserveSseFrames(pendingFrame, stopwatch.ElapsedMilliseconds, ref ttft, ref sawMessageStop);
                    await capturedStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                var rawSse = Encoding.UTF8.GetString(capturedStream.ToArray());
                if (!sawMessageStop && status is >= 200 and < 300)
                {
                    status = StatusCodes.Status502BadGateway;
                    context.Abort();
                }
                tokens = ParseUsageFromSse(rawSse);
            }
            else
            {
                var body = await UpstreamResponseReader.ReadUtf8StringAsync(response.Content, cancellationToken).ConfigureAwait(false);
                await context.Response.WriteAsync(body, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) tokens = ParseUsage(body);
            }
        }
        catch (ProviderCredentialUnavailableException exception)
        {
            status = exception.Code == "native_credential_unavailable"
                ? StatusCodes.Status409Conflict
                : StatusCodes.Status503ServiceUnavailable;
            if (!context.Response.HasStarted)
                await WriteErrorAsync(context, status,
                    exception.Code == "native_credential_unavailable"
                        ? "The provider credential bound to this conversation is unavailable."
                        : "No enabled API Key is available for this provider.", exception.Code).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is KeyNotFoundException or CryptographicException or FormatException)
        {
            status = StatusCodes.Status503ServiceUnavailable;
            if (!context.Response.HasStarted)
                await WriteErrorAsync(context, status,
                    "The provider credential is not configured or could not be decrypted.", "provider_credential_missing").ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            status = StatusCodes.Status499ClientClosedRequest;
            failureReason = "client_cancelled";
            context.Response.StatusCode = status;
        }
        catch (OperationCanceledException) when (timeout?.IsCancellationRequested == true)
        {
            status = StatusCodes.Status504GatewayTimeout;
            failureReason = "upstream_timeout";
            if (!context.Response.HasStarted) await WriteErrorAsync(context, status, "The upstream provider request timed out.", "upstream_timeout").ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or DecoderFallbackException or UpstreamResponseTooLargeException)
        {
            status = StatusCodes.Status502BadGateway;
            failureReason = exception is UpstreamResponseTooLargeException
                ? "upstream_response_too_large"
                : exception is DecoderFallbackException ? "upstream_invalid_response" : "upstream_request_failed";
            if (context.Response.HasStarted) context.Abort();
            else await WriteErrorAsync(context, status, "The upstream provider stream ended unexpectedly.", "upstream_request_failed").ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            status = StatusCodes.Status502BadGateway;
            failureReason = "upstream_request_failed";
            if (context.Response.HasStarted) context.Abort();
            else await WriteErrorAsync(context, status, "The upstream provider request could not be completed.", "upstream_request_failed").ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            status = StatusCodes.Status504GatewayTimeout;
            failureReason = "upstream_timeout";
            if (!context.Response.HasStarted)
                await WriteErrorAsync(context, status, "The upstream provider request timed out.", "upstream_timeout").ConfigureAwait(false);
        }
        catch (JsonException) when (upstreamRequestStarted)
        {
            status = StatusCodes.Status502BadGateway;
            failureReason = "upstream_invalid_response";
            if (context.Response.HasStarted) context.Abort();
            else await WriteErrorAsync(context, status, "The upstream provider returned an invalid response.", "invalid_upstream_response").ConfigureAwait(false);
        }
        catch (Exception)
        {
            status = StatusCodes.Status500InternalServerError;
            failureReason = "gateway_internal_error";
            if (context.Response.HasStarted) context.Abort();
            else await WriteErrorAsync(context, status, "The gateway could not complete the request.", "gateway_internal_error").ConfigureAwait(false);
        }
        finally
        {
            var pricing = providerModel.Pricing;
            var attempts = attemptCollector.Attempts.Count > 0
                ? CodexUsageAttemptMapper.Map(provider.Id, providerModel.Id, upstreamModelId, status,
                    wasCancelled: status == StatusCodes.Status499ClientClosedRequest, tokens, ttft,
                    stopwatch.ElapsedMilliseconds, pricing, attemptCollector.Attempts,
                    failureReason, oauthAccountScopeKey: null)
                : upstreamRequestStarted
                    ? [new UsageAttempt(provider.Id, providerModel.Id, upstreamModelId, status,
                        IsWinner: false, status == StatusCodes.Status499ClientClosedRequest, tokens, ttft,
                        stopwatch.ElapsedMilliseconds, FailureReason: failureReason,
                        ProviderCredentialId: credentialId)]
                    : Array.Empty<UsageAttempt>();
            var finalStatus = status == StatusCodes.Status499ClientClosedRequest ? LogicalRequestStatus.Cancelled
                : status == StatusCodes.Status503ServiceUnavailable || status == StatusCodes.Status409Conflict && attempts.Count == 0
                    ? LogicalRequestStatus.Rejected
                    : status is >= 200 and < 300 ? LogicalRequestStatus.Succeeded : LogicalRequestStatus.Failed;
            await _usageLedger.RecordAsync(new UsageRecord(requestId, started, publicModelId, isStreaming, status,
                stopwatch.ElapsedMilliseconds, attempts, finalStatus), CancellationToken.None).ConfigureAwait(false);
            _auditSink.Record(new AuditEvent(DateTimeOffset.UtcNow, status is >= 200 and < 300 ? "anthropic.messages" : "anthropic.messages.failed",
                provider.Id, requestId, status, stopwatch.ElapsedMilliseconds));
        }
    }

    internal static async Task WriteErrorAsync(HttpContext context, int status, string message, string type)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(JsonSerializer.Serialize(new { type = "error", error = new { type, message } }), context.RequestAborted).ConfigureAwait(false);
    }

    internal static int ProtocolAdapterStatus(ProtocolAdapterException exception)
        => exception.Code is "invalid_upstream_response" or "non_portable_thinking"
            ? StatusCodes.Status502BadGateway
            : StatusCodes.Status422UnprocessableEntity;

    internal static async Task WriteRawAsync(HttpContext context, string json, CancellationToken cancellationToken)
    {
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(json, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task WriteSseAsync(StreamWriter writer, ServerSentEvent item, StringBuilder log, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(item.Event)) await writer.WriteLineAsync($"event: {item.Event}".AsMemory(), cancellationToken).ConfigureAwait(false);
        foreach (var line in item.Data.Split('\n')) await writer.WriteLineAsync($"data: {line}".AsMemory(), cancellationToken).ConfigureAwait(false);
        await writer.WriteLineAsync(ReadOnlyMemory<char>.Empty, cancellationToken).ConfigureAwait(false);
        if (log.Length < 1_000_000) log.Append("event: ").Append(item.Event).Append("\ndata: ").Append(item.Data).Append("\n\n");
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static bool IsMeaningfulChatEvent(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var delta = doc.RootElement.GetProperty("choices")[0].GetProperty("delta");
            return delta.TryGetProperty("content", out var text) && text.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(text.GetString()) ||
                   delta.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array && calls.GetArrayLength() > 0;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException) { return false; }
    }

    internal static bool IsMeaningfulResponseEvent(string json)
        => json.Contains("response.output_text.delta", StringComparison.Ordinal) || json.Contains("response.function_call_arguments.delta", StringComparison.Ordinal);

    internal static bool ContainsNonPortableThinkingSignature(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return ContainsSignature(document.RootElement);
        }
        catch (JsonException) { return false; }
    }

    private static bool ContainsSignature(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                (type.GetString() == "signature_delta" || type.GetString() == "thinking") &&
                (type.GetString() == "signature_delta" || value.TryGetProperty("signature", out var signature) && signature.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(signature.GetString())))
                return true;
            foreach (var property in value.EnumerateObject())
                if (ContainsSignature(property.Value)) return true;
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray()) if (ContainsSignature(item)) return true;
        }
        return false;
    }

    internal static bool IsStreaming(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True;
    }

    internal static string SerializeSse(ServerSentEvent item)
    {
        var frame = new StringBuilder();
        if (!string.IsNullOrEmpty(item.Event)) frame.Append("event: ").Append(item.Event).Append('\n');
        foreach (var line in item.Data.Split('\n')) frame.Append("data: ").Append(line).Append('\n');
        frame.Append('\n');
        return frame.ToString();
    }

    private static bool IsMeaningfulAnthropicEvent(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("type", out var type) || type.GetString() != "content_block_delta" ||
                !doc.RootElement.TryGetProperty("delta", out var delta)) return false;
            return delta.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String && text.GetString()?.Length > 0 ||
                   delta.TryGetProperty("partial_json", out var jsonDelta) && jsonDelta.ValueKind == JsonValueKind.String && jsonDelta.GetString()?.Length > 0;
        }
        catch (JsonException) { return false; }
    }

    private static bool IsAnthropicMessageStop(string json)
    {
        try { using var doc = JsonDocument.Parse(json); return doc.RootElement.TryGetProperty("type", out var type) && type.GetString() == "message_stop"; }
        catch (JsonException) { return false; }
    }

    private static void ObserveSseFrames(StringBuilder pending, long elapsedMilliseconds, ref long? ttft, ref bool sawMessageStop)
    {
        while (true)
        {
            var frameText = pending.ToString();
            var lfEnd = frameText.IndexOf("\n\n", StringComparison.Ordinal);
            var crlfEnd = frameText.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            var frameEnd = lfEnd < 0 ? crlfEnd : crlfEnd < 0 ? lfEnd : Math.Min(lfEnd, crlfEnd);
            if (frameEnd < 0) return;
            var delimiterLength = frameEnd == crlfEnd ? 4 : 2;
            var frame = frameText[..frameEnd].Replace("\r\n", "\n", StringComparison.Ordinal);
            pending.Remove(0, frameEnd + delimiterLength);
            var data = string.Join('\n', frame.Split('\n').Where(static line => line.StartsWith("data:", StringComparison.Ordinal)).Select(static line => line[5..].TrimStart()));
            if (ttft is null && IsMeaningfulAnthropicEvent(data)) ttft = elapsedMilliseconds;
            if (IsAnthropicMessageStop(data)) sawMessageStop = true;
        }
    }

    private static UsageTokens ParseUsageFromSse(string sse)
    {
        UsageTokens tokens = UsageTokens.Unknown;
        var normalized = sse.Replace("\r\n", "\n", StringComparison.Ordinal);
        foreach (var frame in normalized.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var data = string.Join('\n', frame.Split('\n').Where(static line => line.StartsWith("data:", StringComparison.Ordinal)).Select(static line => line[5..].TrimStart()));
            try
            {
                using var doc = JsonDocument.Parse(data);
                if (doc.RootElement.TryGetProperty("usage", out var usage)) tokens = AnthropicMessagesProtocolAdapter.MergeAnthropicUsage(tokens, AnthropicMessagesProtocolAdapter.ParseAnthropicUsage(usage));
                if (doc.RootElement.TryGetProperty("message", out var message) && message.TryGetProperty("usage", out usage))
                    tokens = AnthropicMessagesProtocolAdapter.MergeAnthropicUsage(tokens, AnthropicMessagesProtocolAdapter.ParseAnthropicUsage(usage));
            }
            catch (JsonException) { }
        }
        return tokens;
    }

    private static UsageTokens ParseUsage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("usage", out var usage)
                ? AnthropicMessagesProtocolAdapter.ParseAnthropicUsage(usage)
                : UsageTokens.Unknown;
        }
        catch (JsonException) { return UsageTokens.Unknown; }
    }

    internal static string ChatResponseToMessages(string chatJson, string model)
    {
        using var document = JsonDocument.Parse(chatJson);
        var root = document.RootElement;
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            throw new ProtocolAdapterException("invalid_upstream_response", "The Chat Completions response has no choices.");
        var choice = choices[0];
        if (!choice.TryGetProperty("message", out var message))
            throw new ProtocolAdapterException("invalid_upstream_response", "The Chat Completions response has no assistant message.");
        var completionId = root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
        var finish = choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String ? reason.GetString() : "stop";
        var text = message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String ? content.GetString() : null;
        var delta = new JsonObject { ["content"] = text };
        if (message.TryGetProperty("tool_calls", out var calls)) delta["tool_calls"] = JsonNode.Parse(calls.GetRawText());
        if (message.TryGetProperty("reasoning_content", out var reasoning) && reasoning.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(reasoning.GetString()))
            throw new ProtocolAdapterException("non_portable_thinking", "Thinking content cannot be converted to Anthropic Messages without a valid signature.");
        var chunk = JsonSerializer.Serialize(new { id = completionId ?? "chatcmpl-adapted", choices = new[] { new { index = 0, delta, finish_reason = (string?)null } } });
        var ending = JsonSerializer.Serialize(new { id = completionId ?? "chatcmpl-adapted", choices = new[] { new { index = 0, delta = new { }, finish_reason = finish } }, usage = root.TryGetProperty("usage", out _) ? OpenAiUsageParser.Parse(root) : null });
        var adapter = new ChatCompletionsAnthropicMessagesStreamAdapter(model);
        var events = adapter.Start().Concat(adapter.Convert(new ServerSentEvent(chunk))).Concat(adapter.Convert(new ServerSentEvent(ending))).Concat(adapter.Complete()).ToArray();
        var messageId = "msg_adapted";
        JsonObject? startMessage = null;
        var blocks = new SortedDictionary<int, JsonObject>();
        foreach (var item in events)
        {
            using var eventDocument = JsonDocument.Parse(item.Data);
            var evt = eventDocument.RootElement;
            var type = evt.TryGetProperty("type", out var t) ? t.GetString() : item.Event;
            if (type == "message_start" && evt.TryGetProperty("message", out var start))
            {
                startMessage = JsonNode.Parse(start.GetRawText()) as JsonObject;
                messageId = start.TryGetProperty("id", out var messageIdElement) ? messageIdElement.GetString() ?? messageId : messageId;
            }
            else if (type == "content_block_start" && evt.TryGetProperty("index", out var index) && evt.TryGetProperty("content_block", out var block))
                blocks[index.GetInt32()] = JsonNode.Parse(block.GetRawText())!.AsObject();
            else if (type == "content_block_delta" && evt.TryGetProperty("index", out var deltaIndex) && evt.TryGetProperty("delta", out var deltaBody) && blocks.TryGetValue(deltaIndex.GetInt32(), out var current))
            {
                var deltaType = deltaBody.TryGetProperty("type", out var dt) ? dt.GetString() : null;
                var value = deltaType == "text_delta" ? deltaBody.GetProperty("text").GetString() : deltaType == "input_json_delta" ? deltaBody.GetProperty("partial_json").GetString() : null;
                var property = deltaType == "text_delta" ? "text" : "input";
                if (deltaType == "input_json_delta")
                {
                    var previous = current["input"]?.ToJsonString() ?? "";
                    var combined = previous.Length == 0 || previous == "{}" ? value : previous + value;
                    try { current["input"] = JsonNode.Parse(combined!); } catch (JsonException) { current["input"] = JsonValue.Create(combined); }
                }
                else current[property] = (current[property]?.GetValue<string>() ?? "") + value;
            }
            else if (type == "message_delta" && startMessage is not null && evt.TryGetProperty("delta", out var finalDelta))
            {
                startMessage["stop_reason"] = finalDelta.TryGetProperty("stop_reason", out var stop) ? stop.GetString() : "end_turn";
            }
        }
        if (startMessage is null) throw new ProtocolAdapterException("invalid_upstream_response", "The converted Anthropic response was empty.");
        var usageTokens = OpenAiUsageParser.Parse(root);
        if (usageTokens != UsageTokens.Unknown)
            startMessage["usage"] = AnthropicMessagesProtocolAdapter.AnthropicUsageFromTokens(usageTokens);
        startMessage["id"] = messageId;
        startMessage["model"] = model;
        startMessage["content"] = new JsonArray(blocks.Values.Select(static value => (JsonNode?)value).ToArray());
        return startMessage.ToJsonString();
    }

    private static bool ContainsMeaningfulAnthropicEvent(ReadOnlySpan<byte> bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        return text.Contains("content_block_delta", StringComparison.Ordinal) &&
               (text.Contains("text_delta", StringComparison.Ordinal) || text.Contains("input_json_delta", StringComparison.Ordinal));
    }

    private static string ReplaceModel(string json, string model)
    {
        using var doc = JsonDocument.Parse(json);
        var root = JsonNode.Parse(doc.RootElement.GetRawText())!.AsObject();
        root["model"] = model;
        return root.ToJsonString();
    }

    private static DefaultHttpContext CreateChatContext(HttpContext source, string chatJson, string model)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = source.RequestServices,
            RequestAborted = source.RequestAborted,
            TraceIdentifier = source.TraceIdentifier
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        context.Request.Headers.Authorization = source.Request.Headers.Authorization;
        GatewayAuthenticationPartitionAccessor.Set(context, GatewayAuthenticationPartitionAccessor.Get(source));
        context.Request.Headers["x-api-key"] = source.Request.Headers["x-api-key"];
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(chatJson), writable: false);
        context.Request.ContentLength = Encoding.UTF8.GetByteCount(chatJson);
        foreach (var header in new[] { "x-opencode-client", "x-opencode-project", "x-opencode-session", "x-opencode-request", "x-session-affinity", "x-session-id", "x-conversation-id" })
            if (source.Request.Headers.TryGetValue(header, out var value)) context.Request.Headers[header] = value;
        return context;
    }

}
