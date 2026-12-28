using System.Net.Http.Headers;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Providers;

/// <summary>
/// Sends raw OpenAI-compatible payloads without converting them to a limited
/// DTO. Unknown client fields therefore remain intact.
/// </summary>
public sealed class OpenAiCompatibleUpstreamClient : IUpstreamClient
{
    private const int MaxRateLimitAttempts = 3;
    private const int MaxRateLimitErrorBytes = 16 * 1024;
    private static readonly TimeSpan MaxRateLimitRetryAfter = TimeSpan.FromSeconds(10);
    private readonly HttpClient _httpClient;
    private readonly IProviderHttpClientResolver _httpClientResolver;
    private readonly IProviderCredentialDispatchValidator? _credentialDispatchValidator;

    public OpenAiCompatibleUpstreamClient(
        HttpClient httpClient,
        IProviderHttpClientResolver? httpClientResolver = null,
        IProviderCredentialDispatchValidator? credentialDispatchValidator = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _httpClientResolver = httpClientResolver ?? ProviderHttpClientResolver.Shared;
        _credentialDispatchValidator = credentialDispatchValidator;
    }

    public async Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Endpoint.IsAbsoluteUri)
        {
            throw new ArgumentException("The upstream endpoint must be absolute.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.ApiKey))
        {
            throw new ArgumentException("An upstream API key is required.", nameof(request));
        }

        var execution = request.ExecutionContext;
        var customModel = CustomModelProtocolPolicy.IsRouteId(execution?.ProviderId);
        if (customModel && (_credentialDispatchValidator is null || request.ApiKey.StartsWith("sk-sp-", StringComparison.Ordinal) ||
            execution?.Kind != ProviderKind.OpenAiCompatibleApiKey ||
            !SpecialModelEndpointPolicy.TryReadBaseUrl(execution.BaseUrl, out var customEndpoint) ||
            request.Endpoint.UserInfo.Length != 0 ||
            !string.Equals(customEndpoint!.GetLeftPart(UriPartial.Authority), request.Endpoint.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)))
            throw new ProviderCredentialDispatchException("provider_credential_binding_mismatch");
        var gemini = execution?.Protocol == UpstreamProtocol.GoogleGemini;
        var includeGeminiUsage = false;
        if (gemini)
        {
            try
            {
                var rawChat = request.RawJson;
                if (request.IsStreaming)
                {
                    using var body = JsonDocument.Parse(rawChat);
                    includeGeminiUsage = body.RootElement.TryGetProperty("stream_options", out var options) &&
                        options.ValueKind == JsonValueKind.Object && options.TryGetProperty("include_usage", out var usage) &&
                        usage.ValueKind == JsonValueKind.True;
                }

                request = request with
                {
                    Endpoint = GeminiTextProtocolAdapter.CreateEndpoint(new Uri(execution!.BaseUrl), execution.UpstreamModelId!, request.IsStreaming, customModel),
                    RawJson = GeminiTextProtocolAdapter.BuildRequest(rawChat),
                    Utf8Body = null,
                    Authentication = UpstreamAuthentication.GoogleApiKeyHeader,
                    Headers = null
                };
            }
            catch (NotSupportedException exception)
            {
                throw new ProtocolAdapterException("unsupported_protocol_feature", exception.Message);
            }
            catch (Exception exception) when (exception is ArgumentException or JsonException or UriFormatException)
            {
                throw new ProtocolAdapterException("invalid_protocol_payload", "Invalid Gemini API address, model ID, or text request.");
            }
        }
        var commandCode = execution is not null &&
                          (execution.Kind == ProviderKind.CommandCodeApiKey || IsCommandCodeBaseUrl(execution.BaseUrl));
        var networkOptions = execution?.NetworkOptions ?? ProviderNetworkOptions.Direct;
        using var clientLease = (commandCode || gemini) && networkOptions.Mode != ProviderProxyMode.Direct
            ? _httpClientResolver.AcquireClient(networkOptions, ProviderHttpPurpose.Inference)
            : null;
        var sendClient = clientLease?.Client ?? _httpClient;
        var modelMatchesRetryPolicy = CommandCodeRequestPolicy.IsDeepSeekV41Flash(execution?.UpstreamModelId);
        var rawJson = request.Utf8Body is null ? request.RawJson : string.Empty;
        if (rawJson.Length == 0 && request.Utf8Body is null)
        {
            throw new ArgumentException("An upstream JSON body is required.", nameof(request));
        }
        if (rawJson.Length == 0 && LLMGateway.Core.Diagnostics.DiagnosticExecution.Current is not null &&
            request.Utf8Body is { } diagnosticBody)
        {
            rawJson = Encoding.UTF8.GetString(diagnosticBody.Span);
        }

        var utf8Body = request.Utf8Body;
        if (commandCode && execution!.Protocol == UpstreamProtocol.Responses)
        {
            if (utf8Body is { } responseBody)
            {
                rawJson = Encoding.UTF8.GetString(responseBody.Span);
            }
            rawJson = CommandCodeRequestPolicy.NormalizeResponsesRequest(rawJson, execution.UpstreamModelId);
            utf8Body = null;
        }

        var transient400RetryEnabled = commandCode && execution!.AllowRetry && modelMatchesRetryPolicy;
        var transportRetryEnabled = commandCode && execution is { AllowRetry: true };
        var compactionServerRetryEnabled = transportRetryEnabled &&
                                           execution is { AllowCompactionServerErrorRetry: true, Protocol: UpstreamProtocol.Responses } &&
                                           modelMatchesRetryPolicy;
        var compactionServerRetryUsed = false;
        var rateLimitRetryEnabled = !commandCode && execution is
        {
            Kind: ProviderKind.OpenAiCompatibleApiKey,
            Protocol: UpstreamProtocol.Responses,
            AllowRetry: true
        } && (execution.AllowCompactionRateLimitRetry || execution.AllowInferenceRateLimitRetry);
        var directResponsesTlsRetryEnabled = !commandCode && execution is
        {
            Kind: ProviderKind.OpenAiCompatibleApiKey,
            Protocol: UpstreamProtocol.Responses,
            AllowRetry: true,
            AllowDirectResponsesTlsRetry: true
        } && execution.AttemptCollector is not { Attempts.Count: > 0 };
        var previousSends = rateLimitRetryEnabled ? execution?.AttemptCollector?.Attempts.Count ?? 0 : 0;
        var apiKey = request.ApiKey;
        var credentialId = execution?.ProviderCredentialId;
        var attemptedCredentialIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(credentialId)) attemptedCredentialIds.Add(credentialId);
        var authenticationFailoverUsed = false;
        for (var attemptIndex = 1; ; attemptIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_credentialDispatchValidator is not null && execution?.ProviderId is { Length: > 0 } providerId &&
                execution.Kind is not (ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth or ProviderKind.WorkBuddyOAuth or ProviderKind.AcpAgent))
            {
                var invalidCredentialCode = await _credentialDispatchValidator.ValidateAsync(
                    execution.Kind,
                    providerId,
                    credentialId,
                    apiKey,
                    execution.BaseUrl,
                    execution.ProviderProtocol ?? execution.Protocol ?? UpstreamProtocol.ChatCompletions,
                    execution.ProviderCredentialRevision,
                    cancellationToken).ConfigureAwait(false);
                if (invalidCredentialCode is not null)
                    throw new ProviderCredentialDispatchException(invalidCredentialCode);
            }

            using var message = CreateRequestMessage(request, rawJson, apiKey, utf8Body);
            var stopwatch = Stopwatch.StartNew();
            var observe = LLMGateway.Core.Diagnostics.DiagnosticExecution.Current?.BeginAttempt(execution?.Kind.ToString() ?? "ApiKey", request.Endpoint.AbsoluteUri, execution?.UpstreamModelId, execution?.Protocol?.ToString(), rawJson);
            HttpResponseMessage response;
            try
            {
                response = await sendClient.SendAsync(
                    message,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                stopwatch.Stop();
                var reason = directResponsesTlsRetryEnabled
                    ? ProviderTransportFailureClassifier.DescribeDirectResponsesFailure(exception)
                    : CommandCodeRequestPolicy.GetTransportFailureReason(exception);
                observe?.Invoke(0, stopwatch.ElapsedMilliseconds, reason, null);
                var retryDirectTls = directResponsesTlsRetryEnabled &&
                    request.Endpoint.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                    ProviderTransportFailureClassifier.ShouldRetryDirectResponsesTls(exception, attemptIndex);
                execution?.AttemptCollector?.Add(new UpstreamTransportAttempt(
                    attemptIndex,
                    0,
                    stopwatch.ElapsedMilliseconds,
                    reason,
                    RetryScheduled: retryDirectTls,
                    ProviderCredentialId: credentialId));

                if (retryDirectTls)
                {
                    await Task.Delay(ProviderTransportFailureClassifier.GetDirectResponsesTlsRetryDelay(), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (transportRetryEnabled && CommandCodeRequestPolicy.ShouldRetryTransport(exception, attemptIndex))
                {
                    await Task.Delay(CommandCodeRequestPolicy.GetRetryDelay(attemptIndex - 1), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw;
            }

            if (response.IsSuccessStatusCode)
            {
                stopwatch.Stop();
                observe?.Invoke((int)response.StatusCode, stopwatch.ElapsedMilliseconds, null, ReadTrace(response));
                execution?.AttemptCollector?.Add(new UpstreamTransportAttempt(attemptIndex, (int)response.StatusCode, stopwatch.ElapsedMilliseconds,
                    ProviderCredentialId: credentialId));
                if (gemini)
                {
                    try
                    {
                        if (request.IsStreaming)
                        {
                            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
                                throw new ProtocolAdapterException("invalid_upstream_response", "Expected a Gemini SSE response.");
                            response.Content = GeminiChatResponseContent.Create(response.Content, execution!.UpstreamModelId!, includeGeminiUsage);
                        }
                        else
                        {
                            using var original = response.Content;
                            await original.LoadIntoBufferAsync(20 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
                            var nativeBody = await original.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                            response.Content = new StringContent(
                                GeminiTextProtocolAdapter.ConvertCompletion(nativeBody, execution!.UpstreamModelId!),
                                Encoding.UTF8, "application/json");
                        }
                    }
                    catch (JsonException)
                    {
                        response.Dispose();
                        throw new ProtocolAdapterException("invalid_upstream_response", "Invalid Gemini response.");
                    }
                    catch
                    {
                        response.Dispose();
                        throw;
                    }
                }
                return CreateResult(response, clientLease?.Transfer(), gemini);
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized &&
                !authenticationFailoverUsed &&
                execution?.AuthenticationFailoverResolver is { } resolveAlternative)
            {
                var alternative = resolveAlternative(attemptedCredentialIds);
                if (alternative is not null)
                {
                    stopwatch.Stop();
                    var authenticationTraceId = ReadTrace(response);
                    observe?.Invoke((int)response.StatusCode, stopwatch.ElapsedMilliseconds, "provider_key_auth_rejected", authenticationTraceId);
                    execution.AttemptCollector?.Add(new UpstreamTransportAttempt(
                        attemptIndex, (int)response.StatusCode, stopwatch.ElapsedMilliseconds,
                        "provider_key_auth_rejected", authenticationTraceId, RetryScheduled: true, ProviderCredentialId: credentialId));
                    response.Dispose();
                    apiKey = alternative.ApiKey;
                    credentialId = alternative.CredentialId;
                    if (!string.IsNullOrWhiteSpace(credentialId)) attemptedCredentialIds.Add(credentialId);
                    authenticationFailoverUsed = true;
                    continue;
                }
            }

            var sendNumber = previousSends + attemptIndex;
            if (rateLimitRetryEnabled && sendNumber < MaxRateLimitAttempts &&
                response.StatusCode == HttpStatusCode.TooManyRequests &&
                GetRateLimitDelay(response, sendNumber) is { } retryDelay)
            {
                var compaction = execution!.AllowCompactionRateLimitRetry;
                var retryTraceId = ReadTrace(response);
                stopwatch.Stop();
                bool retry;
                try
                {
                    retry = compaction || await IsTransientRateLimitAsync(response.Content, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    response.Dispose();
                    observe?.Invoke(429, stopwatch.ElapsedMilliseconds, null, retryTraceId);
                    execution.AttemptCollector?.Add(new UpstreamTransportAttempt(
                        attemptIndex, 429, stopwatch.ElapsedMilliseconds, TraceId: retryTraceId,
                        ProviderCredentialId: credentialId));
                    throw;
                }

                if (retry)
                {
                    var reason = compaction ? "compaction_rate_limit_retry" : "inference_rate_limit_retry";
                    observe?.Invoke(429, stopwatch.ElapsedMilliseconds, reason, retryTraceId);
                    execution.AttemptCollector?.Add(new UpstreamTransportAttempt(
                        attemptIndex, 429, stopwatch.ElapsedMilliseconds, reason, retryTraceId,
                        ProviderCredentialId: credentialId));
                    response.Dispose();
                    await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
                    continue;
                }
            }

            if (compactionServerRetryEnabled &&
                !compactionServerRetryUsed &&
                attemptIndex <= CommandCodeRequestPolicy.MaxRetries &&
                CommandCodeRequestPolicy.IsRetryableCompactionServerStatus((int)response.StatusCode))
            {
                stopwatch.Stop();
                observe?.Invoke((int)response.StatusCode, stopwatch.ElapsedMilliseconds, "compaction_server_error_transient", ReadTrace(response));
                execution?.AttemptCollector?.Add(new UpstreamTransportAttempt(
                    attemptIndex,
                    (int)response.StatusCode,
                    stopwatch.ElapsedMilliseconds,
                    "compaction_server_error_transient",
                    ReadTrace(response), ProviderCredentialId: credentialId));
                compactionServerRetryUsed = true;
                response.Dispose();
                await Task.Delay(CommandCodeRequestPolicy.GetRetryDelay(attemptIndex - 1), cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!transient400RetryEnabled || response.StatusCode != HttpStatusCode.BadRequest ||
                response.Content.Headers.ContentLength > CommandCodeRequestPolicy.MaxErrorInspectBytes)
            {
                stopwatch.Stop();
                observe?.Invoke((int)response.StatusCode, stopwatch.ElapsedMilliseconds, null, ReadTrace(response));
                execution?.AttemptCollector?.Add(new UpstreamTransportAttempt(attemptIndex, (int)response.StatusCode, stopwatch.ElapsedMilliseconds,
                    ProviderCredentialId: credentialId));
                return CreateResult(response, clientLease?.Transfer(), gemini);
            }

            var originalContent = response.Content;
            var buffer = new byte[CommandCodeRequestPolicy.MaxErrorInspectBytes + 1];
            int bytesRead;
            try
            {
                var stream = await originalContent.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                bytesRead = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                var complete = bytesRead < buffer.Length;
                HttpContent restored = complete
                    ? new ByteArrayContent(buffer, 0, bytesRead)
                    : new StreamContent(new InspectedBodyStream(buffer, stream, originalContent));
                foreach (var header in originalContent.Headers)
                    restored.Headers.TryAddWithoutValidation(header.Key, header.Value);
                response.Content = restored;
                if (complete) originalContent.Dispose();
            }
            catch
            {
                response.Dispose();
                throw;
            }

            string? traceId = null;
            var retryable = bytesRead < buffer.Length && CommandCodeRequestPolicy.IsRetryableError(
                (int)response.StatusCode, Encoding.UTF8.GetString(buffer, 0, bytesRead), execution!.UpstreamModelId, out traceId);
            stopwatch.Stop();
            observe?.Invoke((int)response.StatusCode, stopwatch.ElapsedMilliseconds, retryable ? "transient_error" : null, traceId ?? ReadTrace(response));
            var shouldRetry = retryable && attemptIndex <= CommandCodeRequestPolicy.MaxRetries;
            execution?.AttemptCollector?.Add(new UpstreamTransportAttempt(
                attemptIndex,
                (int)response.StatusCode,
                stopwatch.ElapsedMilliseconds,
                retryable ? "invalid_request_error_transient" : null,
                retryable ? traceId : null,
                ProviderCredentialId: credentialId));

            if (!shouldRetry)
            {
                return CreateResult(response, clientLease?.Transfer(), gemini);
            }

            response.Dispose();
            await Task.Delay(CommandCodeRequestPolicy.GetRetryDelay(attemptIndex - 1), cancellationToken).ConfigureAwait(false);
        }
    }

    private static TimeSpan? GetRateLimitDelay(HttpResponseMessage response, int sendNumber)
    {
        var retryAfter = response.Headers.RetryAfter;
        var requested = retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow;
        if (requested > MaxRateLimitRetryAfter)
            return null;

        var minimumDelay = TimeSpan.FromSeconds(sendNumber);
        return requested > minimumDelay ? requested : minimumDelay;
    }

    private static async Task<bool> IsTransientRateLimitAsync(HttpContent content, CancellationToken cancellationToken)
    {
        // Leave unknown-length or large errors on the normal streaming path.
        if (content.Headers.ContentLength is not (> 0 and <= MaxRateLimitErrorBytes) ||
            content.Headers.ContentEncoding.Count != 0)
        {
            return false;
        }

        await content.LoadIntoBufferAsync(MaxRateLimitErrorBytes, cancellationToken).ConfigureAwait(false);
        var body = await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var code = error.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
            var type = error.TryGetProperty("type", out value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
            return (code is "rate_limit_exceeded" or "slow_down" or "concurrency_limit_exceeded") &&
                (type is null or "rate_limit_error" or "invalid_request_error");
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ReadTrace(HttpResponseMessage response)
        => response.Headers.TryGetValues("x-request-id", out var ids) ? ids.FirstOrDefault() : response.Headers.TryGetValues("request-id", out var other) ? other.FirstOrDefault() : null;

    private static UpstreamResponse CreateResult(HttpResponseMessage response, IDisposable? lease, bool gemini)
    {
        if (gemini && !response.IsSuccessStatusCode)
        {
            response.Content.Dispose();
            response.Content = new StringContent(JsonSerializer.Serialize(new
            {
                error = new { code = "gemini_upstream_error", message = "The Gemini upstream rejected the request." }
            }), Encoding.UTF8, "application/json");
        }
        return new UpstreamResponse(response, lease);
    }

    private static HttpRequestMessage CreateRequestMessage(
        UpstreamRequest request,
        string rawJson,
        string apiKey,
        ReadOnlyMemory<byte>? utf8Body)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, request.Endpoint)
        {
            Content = utf8Body is { } bytes
                ? new ReadOnlyMemoryContent(bytes)
                : new StringContent(rawJson, Encoding.UTF8, "application/json")
        };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        if (request.Authentication == UpstreamAuthentication.ApiKeyHeader)
        {
            message.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        }
        else if (request.Authentication == UpstreamAuthentication.GoogleApiKeyHeader)
        {
            message.Headers.Add("x-goog-api-key", apiKey);
        }
        else
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
        if (request.IsStreaming)
        {
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        }

        if (request.Headers is not null)
        {
            foreach (var header in request.Headers)
            {
                if (request.Authentication == UpstreamAuthentication.ApiKeyHeader &&
                    string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (request.IsStreaming && string.Equals(header.Key, "Accept", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!message.Headers.TryAddWithoutValidation(header.Key, header.Value))
                {
                    message.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }
        }

        return message;
    }

    // Replays a bounded inspection prefix without buffering the rest of the upstream response.
    private sealed class InspectedBodyStream(byte[] prefix, Stream remainder, HttpContent owner) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
            => _offset < prefix.Length ? ReadPrefix(buffer) : remainder.Read(buffer);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _offset < prefix.Length ? ValueTask.FromResult(ReadPrefix(buffer.Span)) : remainder.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private int ReadPrefix(Span<byte> buffer)
        {
            var length = Math.Min(buffer.Length, prefix.Length - _offset);
            prefix.AsSpan(_offset, length).CopyTo(buffer);
            _offset += length;
            return length;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) owner.Dispose();
            base.Dispose(disposing);
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static bool IsCommandCodeBaseUrl(string baseUrl)
        => Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) &&
           string.Equals(uri.IdnHost, "api.commandcode.ai", StringComparison.OrdinalIgnoreCase);
}
