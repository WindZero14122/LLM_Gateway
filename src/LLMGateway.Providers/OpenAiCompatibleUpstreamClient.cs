using System.Net.Http.Headers;
using System.Diagnostics;
using System.Net;
using System.Text;
using LLMGateway.Core;

namespace LLMGateway.Providers;

/// <summary>
/// Sends raw OpenAI-compatible payloads without converting them to a limited
/// DTO. Unknown client fields therefore remain intact.
/// </summary>
public sealed class OpenAiCompatibleUpstreamClient : IUpstreamClient
{
    private const int MaxCompactionRateLimitAttempts = 3;
    private static readonly TimeSpan MaxCompactionRetryAfter = TimeSpan.FromSeconds(10);
    private readonly HttpClient _httpClient;
    private readonly IProviderHttpClientResolver _httpClientResolver;

    public OpenAiCompatibleUpstreamClient(HttpClient httpClient, IProviderHttpClientResolver? httpClientResolver = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _httpClientResolver = httpClientResolver ?? ProviderHttpClientResolver.Shared;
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
        var commandCode = execution is not null &&
                          (execution.Kind == ProviderKind.CommandCodeApiKey || IsCommandCodeBaseUrl(execution.BaseUrl));
        var networkOptions = execution?.NetworkOptions ?? ProviderNetworkOptions.Direct;
        var sendClient = commandCode && networkOptions.Mode != ProviderProxyMode.Direct
            ? _httpClientResolver.GetClient(networkOptions, ProviderHttpPurpose.Inference)
            : _httpClient;
        var modelMatchesRetryPolicy = CommandCodeRequestPolicy.IsDeepSeekV41Flash(execution?.UpstreamModelId);
        var rawJson = request.RawJson ?? throw new ArgumentNullException(nameof(request.RawJson));
        if (commandCode && execution!.Protocol == UpstreamProtocol.Responses)
        {
            rawJson = CommandCodeRequestPolicy.NormalizeResponsesRequest(rawJson, execution.UpstreamModelId);
        }

        var transient400RetryEnabled = commandCode && execution!.AllowRetry && modelMatchesRetryPolicy;
        var transportRetryEnabled = commandCode && execution is { AllowRetry: true };
        var compactionServerRetryEnabled = transportRetryEnabled &&
                                           execution is { AllowCompactionServerErrorRetry: true, Protocol: UpstreamProtocol.Responses } &&
                                           modelMatchesRetryPolicy;
        var compactionServerRetryUsed = false;
        var compactionRateLimitRetryEnabled = !commandCode && execution is
        {
            Kind: ProviderKind.OpenAiCompatibleApiKey,
            Protocol: UpstreamProtocol.Responses,
            AllowRetry: true,
            AllowCompactionRateLimitRetry: true
        };
        var directResponsesTlsRetryEnabled = !commandCode && execution is
        {
            Kind: ProviderKind.OpenAiCompatibleApiKey,
            Protocol: UpstreamProtocol.Responses,
            AllowRetry: true,
            AllowDirectResponsesTlsRetry: true
        } && execution.AttemptCollector is not { Attempts.Count: > 0 };
        var previousSends = compactionRateLimitRetryEnabled ? execution?.AttemptCollector?.Attempts.Count ?? 0 : 0;
        for (var attemptIndex = 1; ; attemptIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var message = CreateRequestMessage(request, rawJson);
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
                    RetryScheduled: retryDirectTls));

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
                execution?.AttemptCollector?.Add(new UpstreamTransportAttempt(attemptIndex, (int)response.StatusCode, stopwatch.ElapsedMilliseconds));
                return new UpstreamResponse(response);
            }

            var sendNumber = previousSends + attemptIndex;
            if (compactionRateLimitRetryEnabled && sendNumber < MaxCompactionRateLimitAttempts &&
                response.StatusCode == HttpStatusCode.TooManyRequests &&
                GetCompactionRateLimitDelay(response, sendNumber) is { } retryDelay)
            {
                const string reason = "compaction_rate_limit_retry";
                var status = (int)response.StatusCode;
                var retryTraceId = ReadTrace(response);
                stopwatch.Stop();
                observe?.Invoke(status, stopwatch.ElapsedMilliseconds, reason, retryTraceId);
                execution?.AttemptCollector?.Add(new UpstreamTransportAttempt(
                    attemptIndex, status, stopwatch.ElapsedMilliseconds, reason, retryTraceId));
                response.Dispose();
                await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
                continue;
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
                    ReadTrace(response)));
                compactionServerRetryUsed = true;
                response.Dispose();
                await Task.Delay(CommandCodeRequestPolicy.GetRetryDelay(attemptIndex - 1), cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!transient400RetryEnabled)
            {
                stopwatch.Stop();
                observe?.Invoke((int)response.StatusCode, stopwatch.ElapsedMilliseconds, null, ReadTrace(response));
                execution?.AttemptCollector?.Add(new UpstreamTransportAttempt(attemptIndex, (int)response.StatusCode, stopwatch.ElapsedMilliseconds));
                return new UpstreamResponse(response);
            }

            var bodyBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var inspectedLength = Math.Min(bodyBytes.Length, CommandCodeRequestPolicy.MaxErrorInspectBytes);
            var inspectedBody = Encoding.UTF8.GetString(bodyBytes, 0, inspectedLength);
            string? traceId = null;
            var retryable = bodyBytes.Length <= CommandCodeRequestPolicy.MaxErrorInspectBytes &&
                            CommandCodeRequestPolicy.IsRetryableError(
                (int)response.StatusCode,
                inspectedBody,
                execution!.UpstreamModelId,
                out traceId);
            stopwatch.Stop();
            observe?.Invoke((int)response.StatusCode, stopwatch.ElapsedMilliseconds, retryable ? "transient_error" : null, traceId ?? ReadTrace(response));
            var shouldRetry = retryable && attemptIndex <= CommandCodeRequestPolicy.MaxRetries;
            execution?.AttemptCollector?.Add(new UpstreamTransportAttempt(
                attemptIndex,
                (int)response.StatusCode,
                stopwatch.ElapsedMilliseconds,
                retryable ? "invalid_request_error_transient" : null,
                retryable ? traceId : null));

            response.Content = RestoreContent(response.Content, bodyBytes);
            if (!shouldRetry)
            {
                return new UpstreamResponse(response);
            }

            response.Dispose();
            await Task.Delay(CommandCodeRequestPolicy.GetRetryDelay(attemptIndex - 1), cancellationToken).ConfigureAwait(false);
        }
    }

    private static TimeSpan? GetCompactionRateLimitDelay(HttpResponseMessage response, int sendNumber)
    {
        var retryAfter = response.Headers.RetryAfter;
        var requested = retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow;
        if (requested > MaxCompactionRetryAfter)
            return null;

        var minimumDelay = TimeSpan.FromSeconds(sendNumber);
        return requested > minimumDelay ? requested : minimumDelay;
    }

    private static string? ReadTrace(HttpResponseMessage response)
        => response.Headers.TryGetValues("x-request-id", out var ids) ? ids.FirstOrDefault() : response.Headers.TryGetValues("request-id", out var other) ? other.FirstOrDefault() : null;

    private static HttpRequestMessage CreateRequestMessage(UpstreamRequest request, string rawJson)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, request.Endpoint)
        {
            Content = new StringContent(rawJson, Encoding.UTF8, "application/json")
        };
        if (request.Authentication == UpstreamAuthentication.ApiKeyHeader)
        {
            message.Headers.TryAddWithoutValidation("x-api-key", request.ApiKey);
        }
        else
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", request.ApiKey);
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

    private static HttpContent RestoreContent(HttpContent original, byte[] bodyBytes)
    {
        var restored = new ByteArrayContent(bodyBytes);
        foreach (var header in original.Headers)
        {
            restored.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return restored;
    }

    private static bool IsCommandCodeBaseUrl(string baseUrl)
        => Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) &&
           string.Equals(uri.IdnHost, "api.commandcode.ai", StringComparison.OrdinalIgnoreCase);
}
