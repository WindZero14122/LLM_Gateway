using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Server.Logging;
using LLMGateway.Providers;
using LLMGateway.Providers.Antigravity;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server.Acp;
using LLMGateway.Server.OAuth;
using LLMGateway.Server.Testing;

namespace LLMGateway.Server;

/// <summary>
/// Direct-model execution path. It preserves the client JSON except for the
/// explicit public-model to upstream-model replacement. Race execution is kept
/// separate so a direct request can never silently move to another provider.
/// </summary>
public sealed class ChatCompletionProxy(
    GatewayCatalog catalog,
    IModelRouter router,
    IUpstreamClient upstreamClient,
    IProviderCredentialResolver configuration,
    IAuditSink auditSink,
    IMeaningfulOutputDetector meaningfulOutputDetector,
    IUsageLedger usageLedger,
    RaceExecutionService raceExecutionService,
    GatewayRuntimeConfiguration runtimeConfiguration,
    DeepSeekReasoningCache? deepSeekReasoningCache = null,
    CodexChatCompletionsAdapter? codexChatCompletionsAdapter = null,
    ChatCompletionsResponsesAdapter? chatCompletionsResponsesAdapter = null,
    AntigravityChatCompletionsAdapter? antigravityChatCompletionsAdapter = null,
    WorkBuddyChatCompletionsAdapter? workBuddyChatCompletionsAdapter = null,
    ChatCompletionsAnthropicMessagesAdapter? chatCompletionsAnthropicMessagesAdapter = null,
    IDataDirectoryProvider? dataDirectories = null,
    TestConcurrencyGate? providerAdmissionGate = null)
{
    private const long MaxRequestBodyBytes = 20 * 1024 * 1024;
    private static readonly object UsageCaptureItemKey = new();
    private readonly TestConcurrencyGate _providerAdmissionGate = providerAdmissionGate ?? new();

    private readonly GatewayCatalog _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    private readonly IModelRouter _router = router ?? throw new ArgumentNullException(nameof(router));
    private readonly IUpstreamClient _upstreamClient = upstreamClient ?? throw new ArgumentNullException(nameof(upstreamClient));
    private readonly IProviderCredentialResolver _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    private readonly IAuditSink _auditSink = auditSink ?? throw new ArgumentNullException(nameof(auditSink));
    private readonly IMeaningfulOutputDetector _meaningfulOutputDetector = meaningfulOutputDetector ?? throw new ArgumentNullException(nameof(meaningfulOutputDetector));
    private readonly IUsageLedger _usageLedger = usageLedger ?? throw new ArgumentNullException(nameof(usageLedger));
    private readonly RaceExecutionService _raceExecutionService = raceExecutionService ?? throw new ArgumentNullException(nameof(raceExecutionService));
    private readonly GatewayRuntimeConfiguration _runtimeConfiguration = runtimeConfiguration ?? throw new ArgumentNullException(nameof(runtimeConfiguration));
    private readonly DeepSeekReasoningCache _deepSeekReasoningCache = deepSeekReasoningCache ?? new DeepSeekReasoningCache();
    private readonly CodexChatCompletionsAdapter _codexChatCompletionsAdapter = codexChatCompletionsAdapter ?? throw new ArgumentNullException(nameof(codexChatCompletionsAdapter));
    private readonly ChatCompletionsResponsesAdapter _chatCompletionsResponsesAdapter = chatCompletionsResponsesAdapter ?? throw new ArgumentNullException(nameof(chatCompletionsResponsesAdapter));
    private readonly AntigravityChatCompletionsAdapter _antigravityChatCompletionsAdapter = antigravityChatCompletionsAdapter ?? throw new ArgumentNullException(nameof(antigravityChatCompletionsAdapter));
    private readonly WorkBuddyChatCompletionsAdapter? _workBuddyChatCompletionsAdapter = workBuddyChatCompletionsAdapter;
    private readonly ChatCompletionsAnthropicMessagesAdapter _chatCompletionsAnthropicMessagesAdapter = chatCompletionsAnthropicMessagesAdapter ?? new ChatCompletionsAnthropicMessagesAdapter(upstreamClient);
    // Resolve the shared default only when a best-effort log is actually written.
    // Constructor-only tests and non-logging paths must not inspect user data roots.
    private readonly IDataDirectoryProvider? _dataDirectories = dataDirectories;

    public async Task ForwardAsync(HttpContext context)
        => await ForwardCoreAsync(context, null, null, null).ConfigureAwait(false);

    public async Task ForwardCandidateAsync(
        HttpContext context,
        ProviderModel providerModel,
        string poolPublicModelId,
        string rawChatJson,
        string? upstreamModelId = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(providerModel);
        ArgumentException.ThrowIfNullOrWhiteSpace(poolPublicModelId);
        ArgumentNullException.ThrowIfNull(rawChatJson);
        var requestBytes = Encoding.UTF8.GetByteCount(rawChatJson);
        if (requestBytes > MaxRequestBodyBytes)
        {
            throw new RequestBodyTooLargeException(
                MaxRequestBodyBytes,
                requestBytes,
                RequestBodyTooLargeFailurePhase.SerializedBody);
        }

        context.Items[UsageCaptureItemKey] = new CapturedUsage();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(rawChatJson), writable: false);
        context.Request.ContentLength = Encoding.UTF8.GetByteCount(rawChatJson);
        await ForwardCoreAsync(context, providerModel, poolPublicModelId, upstreamModelId).ConfigureAwait(false);
    }

    internal static UsageRecord? GetCapturedUsage(HttpContext context)
        => context.Items.TryGetValue(UsageCaptureItemKey, out var value) && value is CapturedUsage capture
            ? capture.Record
            : null;

    internal static void MarkCandidateResponseStarted(HttpContext context)
    {
        if (context.Items.TryGetValue(UsageCaptureItemKey, out var value) && value is CapturedUsage capture)
        {
            capture.ResponseStarted = true;
        }
    }

    private static bool CanWriteError(HttpContext context)
        => !context.Response.HasStarted &&
           (!context.Items.TryGetValue(UsageCaptureItemKey, out var value) || value is not CapturedUsage { ResponseStarted: true });

    private async Task ForwardCoreAsync(
        HttpContext context,
        ProviderModel? candidateModel,
        string? poolPublicModelId,
        string? candidateUpstreamModelId)
    {
        var stopwatch = Stopwatch.StartNew();
        var startedAt = DateTimeOffset.UtcNow;
        var requestId = context.TraceIdentifier;
        string? providerId = null;
        string? providerModelId = null;
        string? upstreamModelId = null;
        string? publicModelId = null;
        var usageModelId = poolPublicModelId ?? "unknown_model";
        string? providerCredentialId = null;
        int? providerCredentialRevision = null;
        Func<IReadOnlySet<string>, UpstreamCredential?>? authenticationFailoverResolver = null;
        var providerCredentialAttempts = new UpstreamAttemptCollector();
        IDisposable? providerGateLease = null;
        ProviderModel? routedProviderModel = null;
        UpstreamTimeoutScope providerTimeout = default;
        var requestWasStreaming = false;
        JsonDocument? requestDocument = null;
        ReadOnlyMemory<byte>? rawUtf8Payload = null;
        string? rawJson = null;
        ResponseUsageCapture? captured = null;
        var upstreamRequestStarted = false;
        AntigravityExecutionCapture? antigravityExecutionCapture = null;
        CodexExecutionCapture? codexExecutionCapture = null;
        AcpExecutionCapture? acpExecutionCapture = null;
        try
        {
            if (context.Request.ContentLength is > MaxRequestBodyBytes)
            {
                await RecordRejectedAsync(StatusCodes.Status413PayloadTooLarge).ConfigureAwait(false);
                await WriteErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "Request body exceeds the 20 MiB gateway limit.", "request_too_large").ConfigureAwait(false);
                return;
            }

            try
            {
                rawUtf8Payload = await ReadRequestBodyUtf8Async(context.Request, context.RequestAborted).ConfigureAwait(false);
            }
            catch (DecoderFallbackException)
            {
                await RecordRejectedAsync(StatusCodes.Status400BadRequest).ConfigureAwait(false);
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                    "The request body must contain valid UTF-8 JSON.", "invalid_request_body").ConfigureAwait(false);
                return;
            }

            JsonElement requestRoot;
            CapabilityRequirements requirements;
            try
            {
                requestDocument = JsonDocument.Parse(rawUtf8Payload.Value);
                requestRoot = requestDocument.RootElement;
                Diagnostics.DiagnosticSession.Current?.CaptureRequest(
                    requestRoot, "downstream", rawUtf8Payload.Value.Length);
                publicModelId = poolPublicModelId ?? OpenAiRequestJson.GetRequiredModelId(requestRoot);
                requirements = OpenAiCapabilityDetector.DetectFromChatRequest(requestRoot);
            }
            catch (JsonException)
            {
                await RecordRejectedAsync(StatusCodes.Status400BadRequest).ConfigureAwait(false);
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                    "The request must be a valid OpenAI-compatible JSON object with a string model field.",
                    "invalid_request_body", "model").ConfigureAwait(false);
                return;
            }
            DirectRouteResolution resolution;
            if (candidateModel is not null)
            {
                resolution = DirectRouteResolver.ValidateProviderTarget(
                    _catalog,
                    exposedModel: null,
                    candidateModel,
                    provider: null,
                    string.IsNullOrWhiteSpace(candidateUpstreamModelId) ? candidateModel.ModelId : candidateUpstreamModelId,
                    requirements,
                    checkCapabilities: true);
            }
            else
            {
                resolution = DirectRouteResolver.ResolveViaRouter(
                    _catalog,
                    _router,
                    publicModelId,
                    requirements,
                    checkCapabilities: true);
            }

            switch (resolution.FailureReason)
            {
                case DirectRouteFailureReason.ModelNotFound:
                    await RecordRejectedAsync(StatusCodes.Status404NotFound).ConfigureAwait(false);
                    await WriteErrorAsync(context, StatusCodes.Status404NotFound, $"No enabled exposed model exists for '{publicModelId}'.", "model_not_found", "model").ConfigureAwait(false);
                    return;
                case DirectRouteFailureReason.RaceModel:
                    usageModelId = resolution.ExposedModel!.PublicModelId;
                    await _raceExecutionService.ForwardAsync(context, resolution.ExposedModel!, GetRawJson(), requirements).ConfigureAwait(false);
                    return;
                case DirectRouteFailureReason.RoutingFailed:
                {
                    var route = resolution.RoutingDecision!;
                    var statusCode = route.FailureReason is RoutingFailureReason.ModelNotFound or RoutingFailureReason.ModelDisabled
                        ? StatusCodes.Status404NotFound
                        : StatusCodes.Status422UnprocessableEntity;
                    await RecordRejectedAsync(statusCode).ConfigureAwait(false);
                    await WriteRoutingErrorAsync(context, route).ConfigureAwait(false);
                    return;
                }
                case DirectRouteFailureReason.ProviderModelUnavailable:
                    await RecordRejectedAsync(StatusCodes.Status503ServiceUnavailable).ConfigureAwait(false);
                    await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "The mapped provider model is unavailable.", "provider_model_unavailable").ConfigureAwait(false);
                    return;
                case DirectRouteFailureReason.CapabilityMismatch:
                {
                    var unsupported = string.Join(", ", resolution.CapabilityMatch!.Unsupported.Select(static capability => capability.ToString()));
                    await RecordRejectedAsync(StatusCodes.Status422UnprocessableEntity).ConfigureAwait(false);
                    await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity, $"The mapped provider model does not support this request's required capabilities: {unsupported}.", "provider_model_capability_mismatch").ConfigureAwait(false);
                    return;
                }
                case DirectRouteFailureReason.ProviderUnavailable:
                    await RecordRejectedAsync(StatusCodes.Status503ServiceUnavailable).ConfigureAwait(false);
                    await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "The mapped provider is unavailable.", "provider_unavailable").ConfigureAwait(false);
                    return;
                case DirectRouteFailureReason.DedicatedProtocolWrongEndpoint:
                    await RecordRejectedAsync(StatusCodes.Status422UnprocessableEntity).ConfigureAwait(false);
                    await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity, "Use this model's dedicated API endpoint.", "model_protocol_wrong_endpoint", "model").ConfigureAwait(false);
                    return;
                case DirectRouteFailureReason.SystemOneWrongEndpoint:
                    await RecordRejectedAsync(StatusCodes.Status422UnprocessableEntity).ConfigureAwait(false);
                    await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity, "Use /v1/systemone for this model.", "systemone_wrong_endpoint", "model").ConfigureAwait(false);
                    return;
            }

            usageModelId = resolution.ExposedModel?.PublicModelId ?? publicModelId ?? usageModelId;
            var providerModel = resolution.ProviderModel!;
            var provider = resolution.Provider!;
            providerId = provider.Id;
            providerModelId = providerModel.Id;
            routedProviderModel = providerModel;
            upstreamModelId = resolution.UpstreamModelId!;
            Diagnostics.DiagnosticSession.Current?.Route(provider, providerModel, upstreamModelId);
            var isStreaming = OpenAiRequestJson.IsStreamingRequest(requestRoot);
            requestWasStreaming = isStreaming;
            // RaceExecutionService already holds a lease for each candidate.
            if (candidateModel is null)
            {
                providerGateLease = await ProviderAdmissionGate.AcquireOrRejectOpenAiAsync(
                    context, provider, _providerAdmissionGate).ConfigureAwait(false);
                if (providerGateLease is null)
                {
                    if (context.Response.StatusCode == StatusCodes.Status429TooManyRequests)
                        await RecordRejectedAsync(StatusCodes.Status429TooManyRequests).ConfigureAwait(false);
                    return;
                }
            }

            // DeepSeek 思考模式的工具循环要求每条 assistant(tool_calls) 都回传 reasoning_content；
            // 客户端序列化时普遍会丢，网关在这里补齐（缓存命中用真实推理，否则空串）。
            providerTimeout = UpstreamRequestTimeoutPolicy.BeginScope(provider, context.RequestAborted);
            var upstreamCancellationToken = providerTimeout.Token;

            var dispatchResult = await DispatchProviderAsync(
                provider,
                providerModel,
                resolution,
                publicModelId!,
                upstreamModelId,
                isStreaming,
                upstreamCancellationToken,
                requestRoot).ConfigureAwait(false);
            if (dispatchResult is null)
            {
                return;
            }

            captured = new ResponseUsageCapture(
                dispatchResult.Tokens,
                dispatchResult.TimeToFirstMeaningfulOutputMilliseconds);
            if (dispatchResult.NativeStreamFailure is { } failure)
            {
                // Store what was observed before aborting; Abort cancels RequestAborted.
                try
                {
                    await SettleDispatchAsync(dispatchResult).ConfigureAwait(false);
                }
                finally
                {
                    if (failure != "client_cancelled" && !CanWriteError(context))
                        context.Abort();
                }

                if (failure != "client_cancelled" && CanWriteError(context))
                    await WriteErrorAsync(context, dispatchResult.StatusCode,
                        "The upstream chat stream did not complete.", failure).ConfigureAwait(false);
                else if (failure == "client_cancelled" && CanWriteError(context))
                    context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
                return;
            }

            await SettleDispatchAsync(dispatchResult).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsUsageCaptureRequest(context))
        {
            if (providerCredentialAttempts.Attempts.Count > 0)
                await RecordUnsuccessfulAttemptAsync(StatusCodes.Status499ClientClosedRequest, wasCancelled: true, captured?.Tokens);
            throw;
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            await RecordUnsuccessfulAttemptAsync(StatusCodes.Status499ClientClosedRequest, wasCancelled: true, captured?.Tokens);
            _auditSink.Record(new AuditEvent(DateTimeOffset.UtcNow, "chat.completions.cancelled", providerId, requestId, StatusCodes.Status499ClientClosedRequest, stopwatch.ElapsedMilliseconds, "client_cancelled"));
            if (!context.Response.HasStarted)
                context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
        }
        catch (OperationCanceledException) when (providerTimeout.IsTimedOut && !IsUsageCaptureRequest(context))
        {
            await RecordUnsuccessfulAttemptAsync(StatusCodes.Status504GatewayTimeout, wasCancelled: false, captured?.Tokens);
            if (CanWriteError(context))
            {
                await WriteErrorAsync(context, StatusCodes.Status504GatewayTimeout, "The upstream provider request timed out.", "upstream_timeout").ConfigureAwait(false);
            }
        }
        catch (RequestBodyTooLargeException)
        {
            await RecordRejectedAsync(StatusCodes.Status413PayloadTooLarge).ConfigureAwait(false);
            await WriteErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "Request body exceeds the 20 MiB gateway limit.", "request_too_large").ConfigureAwait(false);
        }
        catch (UnsupportedRequestBodyEncodingException)
        {
            await RecordRejectedAsync(StatusCodes.Status415UnsupportedMediaType).ConfigureAwait(false);
            await WriteErrorAsync(context, StatusCodes.Status415UnsupportedMediaType, "The request Content-Encoding is not supported.", "unsupported_content_encoding").ConfigureAwait(false);
        }
        catch (UpstreamResponseTooLargeException) when (IsUsageCaptureRequest(context) && !CanWriteError(context))
        {
            throw;
        }
        catch (UpstreamResponseTooLargeException)
        {
            await RecordUnsuccessfulAttemptAsync(StatusCodes.Status502BadGateway, wasCancelled: false).ConfigureAwait(false);
            _auditSink.Record(new AuditEvent(DateTimeOffset.UtcNow, "chat.completions.failed", providerId, requestId, StatusCodes.Status502BadGateway, stopwatch.ElapsedMilliseconds, "upstream_response_too_large"));
            if (CanWriteError(context))
            {
                await WriteErrorAsync(context, StatusCodes.Status502BadGateway, "The upstream provider response exceeds the 20 MiB gateway limit.", "upstream_response_too_large").ConfigureAwait(false);
            }
        }
        catch (OAuthTokenException exception) when (CanWriteError(context))
        {
            await RecordUnsuccessfulAttemptAsync(StatusCodes.Status503ServiceUnavailable, wasCancelled: false,
                onlyIfUpstreamAttempted: true).ConfigureAwait(false);
            await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable,
                "The OAuth provider credential is unavailable; login may be required.", exception.Code).ConfigureAwait(false);
        }
        catch (ProtocolAdapterException exception) when (CanWriteError(context))
        {
            var upstreamProtocolFailure = exception.Code == "invalid_upstream_response" || HasUpstreamExecutionStarted();
            var status = upstreamProtocolFailure
                ? StatusCodes.Status502BadGateway
                : StatusCodes.Status422UnprocessableEntity;
            if (upstreamProtocolFailure)
                await RecordUnsuccessfulAttemptAsync(status, wasCancelled: false, onlyIfUpstreamAttempted: true);
            else
                await RecordRejectedAsync(status);
            await WriteErrorAsync(context, status,
                exception.Message, exception.Code, exception.Parameter).ConfigureAwait(false);
        }
        catch (AntigravityProtocolException exception) when (CanWriteError(context))
        {
            var isClientError = exception.Code == "invalid_request_error";
            var status = isClientError ? StatusCodes.Status400BadRequest : StatusCodes.Status502BadGateway;
            if (isClientError)
            {
                await RecordRejectedAsync(status).ConfigureAwait(false);
            }
            else
            {
                await RecordUnsuccessfulAttemptAsync(status, wasCancelled: false).ConfigureAwait(false);
            }
            await WriteErrorAsync(context, status, exception.Message, exception.Code, exception.Parameter).ConfigureAwait(false);
        }
        catch (AntigravityTransportException exception) when (CanWriteError(context))
        {
            WriteDiagnostics(exception);
            var attempts = antigravityExecutionCapture?.Attempts.Attempts ?? exception.Attempts;
            var usageAttempts = routedProviderModel is null || providerId is null || providerModelId is null || upstreamModelId is null
                ? Array.Empty<UsageAttempt>()
                : AntigravityUsageAttemptMapper.Map(
                    providerId, providerModelId, upstreamModelId, StatusCodes.Status502BadGateway,
                    wasCancelled: false, antigravityExecutionCapture?.Tokens ?? UsageTokens.Unknown,
                    null, stopwatch.ElapsedMilliseconds, routedProviderModel.Pricing, attempts,
                    exception.Code, antigravityExecutionCapture?.OAuthAccountScopeKey);
            await RecordUsageAsync(context, new UsageRecord(
                requestId, startedAt, usageModelId, requestWasStreaming,
                StatusCodes.Status502BadGateway, stopwatch.ElapsedMilliseconds, usageAttempts, LogicalRequestStatus.Failed),
                CancellationToken.None).ConfigureAwait(false);
            _auditSink.Record(new AuditEvent(DateTimeOffset.UtcNow, "chat.completions.failed", providerId,
                requestId, StatusCodes.Status502BadGateway, stopwatch.ElapsedMilliseconds, exception.Code));
            await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                "The Antigravity upstream request could not be completed.", exception.Code).ConfigureAwait(false);
        }
        catch (ProviderCredentialDispatchException exception)
        {
            WriteDiagnostics(exception);
            var status = exception.Code == "native_credential_unavailable"
                ? StatusCodes.Status409Conflict
                : StatusCodes.Status503ServiceUnavailable;
            await RecordRejectedAsync(status).ConfigureAwait(false);
            await WriteErrorAsync(context, status,
                exception.Code == "native_credential_unavailable"
                    ? "The provider credential bound to this conversation is unavailable."
                    : "No enabled API Key is available for this provider.", exception.Code).ConfigureAwait(false);
        }
        catch (JsonException exception) when (HasUpstreamExecutionStarted() && CanWriteError(context))
        {
            WriteDiagnostics(exception);
            await RecordUnsuccessfulAttemptAsync(StatusCodes.Status502BadGateway, wasCancelled: false,
                onlyIfUpstreamAttempted: true, failureReason: "upstream_invalid_response").ConfigureAwait(false);
            await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                "The upstream provider returned an invalid response.", "upstream_invalid_response").ConfigureAwait(false);
        }
        catch (CodexTransportException exception) when (CanWriteError(context))
        {
            if (codexExecutionCapture is not null)
            {
                codexExecutionCapture.UpstreamRequestSent = exception.SendAttempts > 0;
                codexExecutionCapture.FailureReason = exception.Code;
                if (codexExecutionCapture.Attempts.Attempts.Count == 0)
                    foreach (var attempt in exception.Attempts) codexExecutionCapture.Attempts.Add(attempt);
            }
            WriteDiagnostics(exception);
            await RecordUnsuccessfulAttemptAsync(StatusCodes.Status502BadGateway, wasCancelled: false,
                onlyIfUpstreamAttempted: true).ConfigureAwait(false);
            await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                "The Codex upstream request could not be completed.", exception.Code).ConfigureAwait(false);
        }
        catch (Exception exception) when (HasUpstreamExecutionStarted() && CanWriteError(context) &&
            exception is HttpRequestException or IOException or DecoderFallbackException)
        {
            WriteDiagnostics(exception);
            await RecordUnsuccessfulAttemptAsync(StatusCodes.Status502BadGateway, wasCancelled: false,
                onlyIfUpstreamAttempted: true, failureReason: "upstream_request_failed").ConfigureAwait(false);
            _auditSink.Record(new AuditEvent(DateTimeOffset.UtcNow, "chat.completions.failed", providerId,
                requestId, StatusCodes.Status502BadGateway, stopwatch.ElapsedMilliseconds, "upstream_request_failed"));
            await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                "The upstream provider request could not be completed.", "upstream_request_failed").ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            await RecordUnsuccessfulAttemptAsync(StatusCodes.Status504GatewayTimeout, wasCancelled: false,
                onlyIfUpstreamAttempted: true, failureReason: "upstream_timeout").ConfigureAwait(false);
            if (CanWriteError(context))
                await WriteErrorAsync(context, StatusCodes.Status504GatewayTimeout,
                    "The upstream provider request timed out.", "upstream_timeout").ConfigureAwait(false);
        }
        catch (Exception exception) when (CanWriteError(context))
        {
            WriteDiagnostics(exception);
            await RecordUnsuccessfulAttemptAsync(StatusCodes.Status500InternalServerError, wasCancelled: false,
                onlyIfUpstreamAttempted: true, failureReason: "gateway_internal_error").ConfigureAwait(false);
            _auditSink.Record(new AuditEvent(DateTimeOffset.UtcNow, "chat.completions.failed", providerId, requestId,
                StatusCodes.Status500InternalServerError, stopwatch.ElapsedMilliseconds, "gateway_internal_error"));
            await WriteErrorAsync(context, StatusCodes.Status500InternalServerError,
                "The gateway could not complete the request.", "gateway_internal_error").ConfigureAwait(false);
        }
        finally
        {
            requestDocument?.Dispose();
            providerGateLease?.Dispose();
            providerTimeout.Dispose();
        }

        string GetRawJson()
        {
            if (rawJson is not null) return rawJson;
            var payload = rawUtf8Payload ?? throw new InvalidOperationException("The request body has not been loaded.");
            return rawJson = Encoding.UTF8.GetString(payload.Span);
        }

        bool HasUpstreamExecutionStarted()
            => upstreamRequestStarted || providerCredentialAttempts.Attempts.Count > 0 ||
               codexExecutionCapture?.UpstreamRequestSent == true ||
               antigravityExecutionCapture?.Attempts.Attempts.Count > 0 ||
               acpExecutionCapture?.PromptSent == true;

        void WriteDiagnostics(Exception exception)
        {
            context.RequestServices?.GetService<GatewaySafeLogStore>()?.Write(new(
                DateTimeOffset.UtcNow, "request_exception", "warning", "upstream_failure",
                GatewayLogPrivacy.ExceptionType(exception), GatewayRequestLog.RequestId,
                ElapsedMs: stopwatch.ElapsedMilliseconds, Component: "gateway"));
        }

        async Task<ChatDispatchResult?> DispatchProviderAsync(
            Provider provider,
            ProviderModel providerModel,
            DirectRouteResolution resolution,
            string publicModelId,
            string upstreamModelId,
            bool isStreaming,
            CancellationToken upstreamCancellationToken,
            JsonElement requestRoot)
        {
            if (provider.Kind == ProviderKind.AcpAgent)
            {
                if (candidateModel is not null)
                {
                    await WriteErrorAsync(context, 422, "ACP providers are unavailable in race pools.", "acp_race_unsupported");
                    return null;
                }

                acpExecutionCapture = new();
                var adapted = await context.RequestServices.GetRequiredService<AcpApiAdapter>().ExecuteAsync(
                    context, provider, GetRawJson(), publicModelId, upstreamModelId, isStreaming, responses: false, upstreamCancellationToken, acpExecutionCapture);
                return new ChatDispatchResult(
                    adapted.StatusCode,
                    adapted.IsSuccessStatusCode,
                    adapted.Tokens,
                    adapted.TimeToFirstMeaningfulOutputMilliseconds,
                    ResponseBody: null,
                    LogDetailedBody: false,
                    AuditActionPrefix: null,
                    AuditDetail: null,
                    FailureReason: acpExecutionCapture.FailureCode,
                    FinalStatusOverride: adapted.IsSuccessStatusCode
                        ? LogicalRequestStatus.Succeeded
                        : acpExecutionCapture.PromptSent
                            ? LogicalRequestStatus.Failed
                            : LogicalRequestStatus.Rejected);
            }

            if (provider.Kind == ProviderKind.CodexOAuth)
            {
                codexExecutionCapture = new CodexExecutionCapture();
                var adapted = await _codexChatCompletionsAdapter.ExecuteAsync(
                    context,
                    provider,
                    GetRawJson(),
                    upstreamModelId,
                    isStreaming,
                    upstreamCancellationToken,
                    providerModel.UseFastMode,
                    allowTransportRetry: candidateModel is null,
                    executionCapture: codexExecutionCapture).ConfigureAwait(false);
                return new ChatDispatchResult(
                    adapted.StatusCode,
                    adapted.IsSuccessStatusCode,
                    adapted.Tokens,
                    adapted.TimeToFirstMeaningfulOutputMilliseconds,
                    adapted.Body,
                    _runtimeConfiguration.DetailedRequestLoggingEnabled,
                    "chat.completions.adapted",
                    "responses_adapter",
                    adapted.FailureReason,
                    adapted.OAuthAccountScopeKey,
                    adapted.TransportAttempts ?? codexExecutionCapture.Attempts.Attempts);
            }

            if (provider.Kind == ProviderKind.WorkBuddyOAuth)
            {
                if (_workBuddyChatCompletionsAdapter is null)
                {
                    throw new InvalidOperationException("WorkBuddy chat adapter is not registered.");
                }

                var adapted = await _workBuddyChatCompletionsAdapter.ExecuteAsync(
                    context,
                    provider,
                    GetRawJson(),
                    upstreamModelId,
                    isStreaming,
                    upstreamCancellationToken).ConfigureAwait(false);
                return new ChatDispatchResult(
                    adapted.StatusCode,
                    adapted.IsSuccessStatusCode,
                    adapted.Tokens,
                    adapted.TimeToFirstMeaningfulOutputMilliseconds,
                    adapted.Body,
                    _runtimeConfiguration.DetailedRequestLoggingEnabled,
                    "chat.completions.adapted",
                    "workbuddy_oauth",
                    adapted.FailureReason,
                    adapted.OAuthAccountScopeKey,
                    OmitPricingInAttempt: true);
            }

            if (provider.Kind == ProviderKind.AntigravityOAuth)
            {
                antigravityExecutionCapture = new AntigravityExecutionCapture();
                var adapted = await _antigravityChatCompletionsAdapter.ExecuteAsync(
                    context,
                    provider,
                    GetRawJson(),
                    upstreamModelId,
                    isStreaming,
                    upstreamCancellationToken,
                    allowTransient429Retry: candidateModel is null,
                    allowTransportRetry: candidateModel is null,
                    executionCapture: antigravityExecutionCapture).ConfigureAwait(false);
                return new ChatDispatchResult(
                    adapted.StatusCode,
                    adapted.IsSuccessStatusCode,
                    adapted.Tokens,
                    adapted.TimeToFirstMeaningfulOutputMilliseconds,
                    adapted.Body,
                    _runtimeConfiguration.DetailedRequestLoggingEnabled,
                    "chat.completions.antigravity",
                    "cloud_code_assist",
                    adapted.FailureReason,
                    adapted.OAuthAccountScopeKey);
            }

            var pinnedSelection = context.Items.TryGetValue(typeof(ProviderCredentialSelection), out var candidateSelection) &&
                                  candidateSelection is ProviderCredentialSelection selection
                ? selection
                : null;
            var resolvedCredential = ProviderCredentialSelector.ResolveForExecution(
                _runtimeConfiguration,
                _configuration,
                provider,
                pinnedSelection: pinnedSelection,
                onFailover: alternative => providerCredentialId = alternative.CredentialId);
            var providerKey = resolvedCredential.ApiKey;
            providerCredentialId = resolvedCredential.CredentialId;
            providerCredentialRevision = resolvedCredential.Selection.CredentialRevision;
            authenticationFailoverResolver = resolvedCredential.AuthenticationFailoverResolver;
            var upstreamProtocol = resolution.EffectiveProtocol!.Value;
            if (upstreamProtocol == UpstreamProtocol.Responses)
            {
                var adapted = await _chatCompletionsResponsesAdapter.ExecuteAsync(
                    context,
                    provider,
                    GetRawJson(),
                    publicModelId,
                    upstreamModelId,
                    providerKey,
                    isStreaming,
                    upstreamCancellationToken,
                    providerCredentialId,
                    authenticationFailoverResolver,
                    providerCredentialAttempts,
                    providerCredentialRevision).ConfigureAwait(false);
                return new ChatDispatchResult(
                    adapted.StatusCode,
                    adapted.IsSuccessStatusCode,
                    adapted.Tokens,
                    adapted.TimeToFirstMeaningfulOutputMilliseconds,
                    adapted.Body,
                    _runtimeConfiguration.DetailedRequestLoggingEnabled,
                    "chat.completions.adapted",
                    "responses_adapter",
                    adapted.FailureReason);
            }

            if (upstreamProtocol == UpstreamProtocol.AnthropicMessages)
            {
                var adapted = await _chatCompletionsAnthropicMessagesAdapter.ExecuteAsync(
                    context,
                    provider,
                    GetRawJson(),
                    publicModelId,
                    upstreamModelId,
                    providerKey,
                    isStreaming,
                    upstreamCancellationToken,
                    providerCredentialId,
                    authenticationFailoverResolver,
                    providerCredentialAttempts,
                    providerCredentialRevision).ConfigureAwait(false);
                return new ChatDispatchResult(
                    adapted.StatusCode,
                    adapted.IsSuccessStatusCode,
                    adapted.Tokens,
                    adapted.TimeToFirstMeaningfulOutputMilliseconds,
                    adapted.Body,
                    _runtimeConfiguration.DetailedRequestLoggingEnabled,
                    "chat.completions.adapted",
                    "anthropic_messages_adapter");
            }

            var upstreamUtf8Body = OpenAiRequestJson.ReplaceModelIdUtf8(requestRoot, upstreamModelId);
            string? upstreamJson = null;
            var caller = GatewayAuthenticationPartitionAccessor.Get(context);
            var thinkingReplay = DeepSeekThinkingReplay.IsDeepSeekHost(provider.BaseUrl, _runtimeConfiguration.ThinkingReplayHosts);
            if (thinkingReplay && DeepSeekThinkingReplay.NeedsReplayRequestRoot(requestRoot))
            {
                upstreamJson = OpenAiRequestJson.ReplaceModelId(GetRawJson(), upstreamModelId);
                var providerIdForReplay = provider.Id;
                var credentialIdForReplay = providerCredentialId;
                var usedCredentialReasoning = false;
                upstreamJson = DeepSeekThinkingReplay.Apply(
                    upstreamJson,
                    toolCallId =>
                    {
                        var reasoning = _deepSeekReasoningCache.TryGetReasoning(caller, providerIdForReplay, toolCallId, credentialIdForReplay);
                        usedCredentialReasoning |= reasoning is not null;
                        return reasoning;
                    });
                if (usedCredentialReasoning) authenticationFailoverResolver = null;
                upstreamUtf8Body = default;
            }

            if (provider.Kind == ProviderKind.SenseNovaLegacyApiKey)
            {
                upstreamJson = ProviderUpstreamRequestFactory.AdaptChatRequest(
                    provider, upstreamJson ?? Encoding.UTF8.GetString(upstreamUtf8Body.Span));
                upstreamUtf8Body = default;
            }

            var injectBasaltIncludeUsage = provider.Kind == ProviderKind.Basalt && isStreaming && !RequestsIncludeUsage(requestRoot);
            if (injectBasaltIncludeUsage)
            {
                upstreamJson = EnsureIncludeUsage(upstreamJson ?? Encoding.UTF8.GetString(upstreamUtf8Body.Span));
                upstreamUtf8Body = default;
            }

            var detailedRequestLogging = _runtimeConfiguration.DetailedRequestLoggingEnabled;
            if (detailedRequestLogging)
            {
                _ = GetRawJson();
            }
            else
            {
                rawJson = null;
            }
            rawUtf8Payload = null;

            ReadOnlyMemory<byte> finalUtf8Body = upstreamJson is null
                ? upstreamUtf8Body
                : Encoding.UTF8.GetBytes(upstreamJson);
            var upstreamRequest = new UpstreamRequest(
                ProviderUpstreamRequestFactory.ChatCompletionsEndpoint(provider),
                providerKey,
                string.Empty,
                isStreaming,
                ProviderUpstreamRequestFactory.UpstreamHeaders(
                    provider, context.Request.Headers, requestId, upstreamJson,
                    requestRoot: upstreamJson is null ? requestRoot : null,
                    upstreamModelId: upstreamModelId),
                UpstreamAuthentication.Bearer,
                new UpstreamExecutionContext(provider.Kind, provider.BaseUrl, upstreamModelId, upstreamProtocol,
                    AllowRetry: true, NetworkOptions: provider.NetworkOptions,
                    ProviderCredentialId: providerCredentialId,
                    AuthenticationFailoverResolver: authenticationFailoverResolver,
                    AttemptCollector: providerCredentialAttempts,
                    ProviderId: provider.Id,
                    ProviderCredentialRevision: providerCredentialRevision,
                    ProviderProtocol: provider.Protocol),
                Utf8Body: finalUtf8Body);

            requestRoot = default;
            requestDocument?.Dispose();
            requestDocument = null;

            // Gemini validates the translated request before it sends anything. Use the actual
            // attempt collector for local validation failures rather than reporting a 502.
            upstreamRequestStarted = upstreamProtocol != UpstreamProtocol.GoogleGemini;
            await using var upstreamResponse = await _upstreamClient.SendAsync(upstreamRequest, upstreamCancellationToken).ConfigureAwait(false);
            var (capture, responseBody, streamFailure) = await CopyUpstreamResponseAsync(
                context,
                provider,
                upstreamResponse,
                isStreaming,
                _meaningfulOutputDetector,
                stopwatch,
                upstreamCancellationToken,
                thinkingReplay && candidateModel is null && caller is not null ? provider.Id : null,
                _deepSeekReasoningCache,
                providerCredentialId,
                caller,
                suppressUsageOnlyChunk: injectBasaltIncludeUsage).ConfigureAwait(false);
            var streamStatus = streamFailure switch
            {
                "client_cancelled" => StatusCodes.Status499ClientClosedRequest,
                "upstream_timeout" => StatusCodes.Status504GatewayTimeout,
                null => upstreamResponse.StatusCode,
                _ => StatusCodes.Status502BadGateway
            };
            return new ChatDispatchResult(
                streamStatus,
                streamFailure is null && upstreamResponse.IsSuccessStatusCode,
                capture.Tokens,
                capture.TimeToFirstMeaningfulOutputMilliseconds,
                responseBody,
                detailedRequestLogging,
                "chat.completions",
                AuditDetail: streamFailure,
                FailureReason: streamFailure,
                FinalStatusOverride: streamFailure == "client_cancelled" ? LogicalRequestStatus.Cancelled : null,
                NativeStreamFailure: streamFailure);
        }

        async Task SettleDispatchAsync(ChatDispatchResult result)
        {
            if (result.LogDetailedBody && !context.RequestAborted.IsCancellationRequested)
            {
                await DetailedBodyLogger.WriteAsync(
                    publicModelId!, providerId!, upstreamModelId!, GetRawJson(),
                    result.StatusCode, requestWasStreaming, result.ResponseBody,
                    context.RequestAborted,
                    _dataDirectories).ConfigureAwait(false);
            }

            var elapsedMilliseconds = stopwatch.ElapsedMilliseconds;
            var attempts = ResolveExecutionAttempts(
                providerId!,
                providerModelId!,
                upstreamModelId!,
                routedProviderModel?.Pricing,
                result.StatusCode,
                wasCancelled: result.FinalStatusOverride == LogicalRequestStatus.Cancelled,
                result.Tokens,
                result.TimeToFirstMeaningfulOutputMilliseconds,
                elapsedMilliseconds,
                result.FailureReason,
                result.OAuthAccountScopeKey,
                result.ExplicitTransportAttempts,
                result.OmitPricingInAttempt,
                isFailureCatch: false,
                acpExecutionCapture,
                codexExecutionCapture,
                antigravityExecutionCapture,
                providerCredentialAttempts,
                providerCredentialId);

            await RecordUsageAsync(context, new UsageRecord(
                requestId,
                startedAt,
                usageModelId,
                requestWasStreaming,
                result.StatusCode,
                elapsedMilliseconds,
                attempts,
                result.FinalStatusOverride ?? (result.IsSuccessStatusCode ? LogicalRequestStatus.Succeeded : LogicalRequestStatus.Failed)),
                CancellationToken.None).ConfigureAwait(false);

            if (result.AuditActionPrefix is { } prefix)
            {
                _auditSink.Record(new AuditEvent(
                    DateTimeOffset.UtcNow,
                    result.IsSuccessStatusCode ? prefix : $"{prefix}.failed",
                    providerId,
                    requestId,
                    result.StatusCode,
                    stopwatch.ElapsedMilliseconds,
                    result.AuditDetail));
            }
        }

        async Task RecordUnsuccessfulAttemptAsync(
            int statusCode,
            bool wasCancelled,
            UsageTokens? partialTokens = null,
            bool onlyIfUpstreamAttempted = false,
            string? failureReason = null)
        {
            if (providerId is null || providerModelId is null || upstreamModelId is null)
            {
                return;
            }

            // 客户端断开/超时时若已捕获部分 usage（流式事件里的最终统计），
            // 记录真实 token 而不是整单 Unknown。
            var tokens = partialTokens ?? acpExecutionCapture?.Tokens ?? antigravityExecutionCapture?.Tokens ?? UsageTokens.Unknown;
            var upstreamAttempted = upstreamRequestStarted || providerCredentialAttempts.Attempts.Count > 0 ||
                codexExecutionCapture?.UpstreamRequestSent == true || codexExecutionCapture?.Attempts.Attempts.Count > 0 ||
                antigravityExecutionCapture?.Attempts.Attempts.Count > 0 || acpExecutionCapture?.PromptSent == true;
            if (onlyIfUpstreamAttempted && !upstreamAttempted)
            {
                await RecordUsageAsync(context, new UsageRecord(
                    requestId,
                    startedAt,
                    usageModelId,
                    requestWasStreaming,
                    statusCode,
                    stopwatch.ElapsedMilliseconds,
                    Array.Empty<UsageAttempt>(),
                    wasCancelled ? LogicalRequestStatus.Cancelled : LogicalRequestStatus.Failed),
                    CancellationToken.None).ConfigureAwait(false);
                return;
            }

            var ttft = acpExecutionCapture?.TimeToFirstMeaningfulOutputMilliseconds
                ?? antigravityExecutionCapture?.TimeToFirstMeaningfulOutputMilliseconds
                ?? codexExecutionCapture?.TimeToFirstMeaningfulOutputMilliseconds;
            var elapsedMilliseconds = stopwatch.ElapsedMilliseconds;
            var attempts = ResolveExecutionAttempts(
                providerId,
                providerModelId,
                upstreamModelId,
                routedProviderModel?.Pricing,
                statusCode,
                wasCancelled,
                tokens,
                ttft,
                elapsedMilliseconds,
                explicitFailureReason: failureReason,
                explicitOAuthAccountScopeKey: null,
                explicitTransportAttempts: null,
                omitPricingInAttempt: false,
                isFailureCatch: true,
                acpExecutionCapture,
                codexExecutionCapture,
                antigravityExecutionCapture,
                providerCredentialAttempts,
                providerCredentialId);
            await RecordUsageAsync(context, new UsageRecord(
                requestId,
                startedAt,
                usageModelId,
                IsStreaming: requestWasStreaming,
                statusCode,
                elapsedMilliseconds,
                attempts,
                wasCancelled ? LogicalRequestStatus.Cancelled : LogicalRequestStatus.Failed), CancellationToken.None).ConfigureAwait(false);
        }

        async Task RecordRejectedAsync(int statusCode)
        {
            try
            {
                await RecordUsageAsync(context, new UsageRecord(
                    requestId,
                    startedAt,
                    usageModelId,
                    IsStreaming: false,
                    statusCode,
                    stopwatch.ElapsedMilliseconds,
                    Array.Empty<UsageAttempt>(),
                    LogicalRequestStatus.Rejected), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                try
                {
                    _auditSink.Record(new AuditEvent(DateTimeOffset.UtcNow, "usage.record.rejected.failed", null, requestId, statusCode, stopwatch.ElapsedMilliseconds, exception.GetType().Name));
                }
                catch
                {
                    // Usage/audit failures must not replace the original API error.
                }
            }
        }
    }

    private async Task RecordUsageAsync(HttpContext context, UsageRecord record, CancellationToken cancellationToken = default)
    {
        if (context.Items.TryGetValue(UsageCaptureItemKey, out var value) && value is CapturedUsage capture)
        {
            capture.Record = record;
            return;
        }

        Diagnostics.DiagnosticSession.Current?.CaptureUsage(record.Attempts);
        await _usageLedger.RecordAsync(record, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsUsageCaptureRequest(HttpContext context)
        => context.Items.TryGetValue(UsageCaptureItemKey, out var value) && value is CapturedUsage;

    private sealed class CapturedUsage
    {
        public UsageRecord? Record { get; set; }
        public bool ResponseStarted { get; set; }
    }

    private static async Task<ReadOnlyMemory<byte>> ReadRequestBodyUtf8Async(HttpRequest request, CancellationToken cancellationToken)
        => await RequestBodyReader.ReadUtf8PayloadAsync(request, MaxRequestBodyBytes, cancellationToken).ConfigureAwait(false);

    private static async Task<(ResponseUsageCapture Capture, string? Body, string? Failure)> CopyUpstreamResponseAsync(
        HttpContext context,
        Provider provider,
        UpstreamResponse upstreamResponse,
        bool isStreaming,
        IMeaningfulOutputDetector meaningfulOutputDetector,
        Stopwatch stopwatch,
        CancellationToken cancellationToken,
        string? reasoningProviderId = null,
        DeepSeekReasoningCache? reasoningCache = null,
        string? reasoningProviderCredentialId = null,
        GatewayAuthenticationPartition? reasoningCaller = null,
        bool suppressUsageOnlyChunk = false)
    {
        context.Response.StatusCode = upstreamResponse.StatusCode;
        context.Response.ContentType = upstreamResponse.Message.Content.Headers.ContentType?.ToString() ?? "application/json";
        if (!isStreaming)
        {
            var body = await UpstreamResponseReader.ReadUtf8StringAsync(upstreamResponse.Content, cancellationToken).ConfigureAwait(false);
            if (upstreamResponse.IsSuccessStatusCode)
            {
                body = ProviderUpstreamRequestFactory.AdaptChatResponse(provider, body);
            }

            if (reasoningProviderId is not null && reasoningCache is not null)
            {
                var reasoning = new StringBuilder();
                var toolCallIds = new List<string>();
                DeepSeekReasoningReader.ReadMessage(body, reasoning, toolCallIds);
                reasoningCache.Remember(reasoningCaller, reasoningProviderId, toolCallIds, reasoning.ToString(), reasoningProviderCredentialId);
            }

            await context.Response.WriteAsync(body, cancellationToken).ConfigureAwait(false);
            return (new ResponseUsageCapture(OpenAiUsageParser.Parse(body), null), body, null);
        }

        if (!upstreamResponse.IsSuccessStatusCode)
        {
            var errorBody = await UpstreamResponseReader.ReadUtf8StringAsync(upstreamResponse.Content, cancellationToken).ConfigureAwait(false);
            await context.Response.WriteAsync(errorBody, cancellationToken).ConfigureAwait(false);
            return (new ResponseUsageCapture(OpenAiUsageParser.Parse(errorBody), null), errorBody, null);
        }

        context.Response.Headers.CacheControl = "no-cache";
        var synthetic = IsUsageCaptureRequest(context);
        // Keep the existing Race writer/exception contract. Direct responses do not dispose a
        // buffered writer after failure, which could flush a partial event onto the wire.
        await using var writer = synthetic ? new StreamWriter(context.Response.Body, new UTF8Encoding(false), leaveOpen: true) : null;
        var tokens = UsageTokens.Unknown;
        long? timeToFirstMeaningfulOutput = null;
        var bodyLog = new StringBuilder(64 * 1024);
        var reasoningText = reasoningProviderId is not null ? new StringBuilder() : null;
        var reasoningToolCallIds = reasoningProviderId is not null ? new List<string>() : null;
        var sawTerminalEvent = false;
        string? failure = null;
        try
        {
            await using var upstreamStream = await upstreamResponse.OpenStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var stream = UpstreamResponseReader.Limit(upstreamStream);
            await foreach (var upstreamEvent in ServerSentEvents.ReadAsync(stream, cancellationToken))
            {
                var @event = upstreamResponse.IsSuccessStatusCode
                    ? upstreamEvent with { Data = ProviderUpstreamRequestFactory.AdaptChatStreamingData(provider, upstreamEvent.Data) }
                    : upstreamEvent;
                if (reasoningText is not null && reasoningToolCallIds is not null)
                {
                    DeepSeekReasoningReader.ReadChunk(@event.Data, reasoningText, reasoningToolCallIds);
                }

                if (timeToFirstMeaningfulOutput is null && meaningfulOutputDetector.Detect(@event.Data, OutputFormat.Json).IsMeaningful)
                {
                    timeToFirstMeaningfulOutput = stopwatch.ElapsedMilliseconds;
                }

                var candidate = OpenAiUsageParser.Parse(@event.Data);
                if (candidate.HasAnyValue)
                {
                    tokens = candidate;
                }

                if (suppressUsageOnlyChunk && IsUsageOnlyChatChunk(@event.Data))
                {
                    continue;
                }

                if (writer is not null)
                {
                    await SseResponseWriter.WriteEventAsync(writer, @event, bodyLog, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await context.Response.WriteAsync(SseResponseWriter.SerializeEvent(@event), cancellationToken).ConfigureAwait(false);
                    SseResponseWriter.AppendEventLog(bodyLog, @event);
                }

                sawTerminalEvent |= OpenAiStreamSignals.IsTerminalChatEvent(@event.Data);
            }
        }
        catch (Exception exception) when (!synthetic &&
            exception is OperationCanceledException or UpstreamResponseTooLargeException or HttpRequestException or IOException or DecoderFallbackException or JsonException)
        {
            if (!sawTerminalEvent)
            {
                failure = (exception, context.RequestAborted.IsCancellationRequested) switch
                {
                    (_, true) => "client_cancelled",
                    (OperationCanceledException, _) => "upstream_timeout",
                    (UpstreamResponseTooLargeException, _) => "upstream_response_too_large",
                    (JsonException or DecoderFallbackException, _) => "upstream_invalid_response",
                    _ => "upstream_request_failed"
                };
            }
        }

        if (synthetic && !sawTerminalEvent)
        {
            throw new EndOfStreamException("The upstream chat stream ended before its terminal event.");
        }

        if (!sawTerminalEvent)
            failure ??= context.RequestAborted.IsCancellationRequested ? "client_cancelled" : "upstream_stream_incomplete";

        if (failure is null && reasoningProviderId is not null && reasoningCache is not null && reasoningText is not null && reasoningToolCallIds is not null)
        {
            reasoningCache.Remember(reasoningCaller, reasoningProviderId, reasoningToolCallIds, reasoningText.ToString(), reasoningProviderCredentialId);
        }

        return (new ResponseUsageCapture(tokens, timeToFirstMeaningfulOutput), bodyLog.ToString(), failure);
    }

    private sealed record ChatDispatchResult(
        int StatusCode,
        bool IsSuccessStatusCode,
        UsageTokens Tokens,
        long? TimeToFirstMeaningfulOutputMilliseconds,
        string? ResponseBody,
        bool LogDetailedBody,
        string? AuditActionPrefix,
        string? AuditDetail,
        string? FailureReason = null,
        string? OAuthAccountScopeKey = null,
        IReadOnlyList<UpstreamTransportAttempt>? ExplicitTransportAttempts = null,
        bool OmitPricingInAttempt = false,
        LogicalRequestStatus? FinalStatusOverride = null,
        string? NativeStreamFailure = null);

    private static IReadOnlyList<UsageAttempt> ResolveExecutionAttempts(
        string providerId,
        string providerModelId,
        string upstreamModelId,
        ProviderModelPricing? pricing,
        int statusCode,
        bool wasCancelled,
        UsageTokens tokens,
        long? ttft,
        long elapsedMilliseconds,
        string? explicitFailureReason,
        string? explicitOAuthAccountScopeKey,
        IReadOnlyList<UpstreamTransportAttempt>? explicitTransportAttempts,
        bool omitPricingInAttempt,
        bool isFailureCatch,
        AcpExecutionCapture? acpExecutionCapture,
        CodexExecutionCapture? codexExecutionCapture,
        AntigravityExecutionCapture? antigravityExecutionCapture,
        UpstreamAttemptCollector providerCredentialAttempts,
        string? providerCredentialId)
    {
        var isSuccess = !wasCancelled && statusCode is >= 200 and < 300;
        if (omitPricingInAttempt)
        {
            return
            [
                new UsageAttempt(
                    providerId,
                    providerModelId,
                    upstreamModelId,
                    statusCode,
                    isSuccess,
                    wasCancelled,
                    tokens,
                    ttft,
                    elapsedMilliseconds,
                    FailureReason: explicitFailureReason,
                    OAuthAccountScopeKey: explicitOAuthAccountScopeKey)
            ];
        }

        if (acpExecutionCapture is not null)
        {
            return acpExecutionCapture.PromptSent
                ? [
                    UsageAttemptMapper.CreateSingle(
                        providerId,
                        providerModelId,
                        upstreamModelId,
                        statusCode,
                        isSuccess,
                        wasCancelled,
                        tokens,
                        ttft,
                        elapsedMilliseconds,
                        pricing,
                        failureReason: explicitFailureReason ?? acpExecutionCapture.FailureCode,
                        providerCredentialId: isFailureCatch ? providerCredentialId : null)
                ]
                : [];
        }

        if (codexExecutionCapture is not null)
        {
            if (codexExecutionCapture.UpstreamRequestSent != true)
            {
                return [];
            }

            return CodexUsageAttemptMapper.Map(
                providerId,
                providerModelId,
                upstreamModelId,
                statusCode,
                wasCancelled,
                tokens,
                ttft,
                elapsedMilliseconds,
                pricing,
                explicitTransportAttempts ?? codexExecutionCapture.Attempts.Attempts,
                isFailureCatch ? codexExecutionCapture.FailureReason : explicitFailureReason,
                explicitOAuthAccountScopeKey ?? codexExecutionCapture.OAuthAccountScopeKey);
        }

        if (antigravityExecutionCapture is not null)
        {
            return AntigravityUsageAttemptMapper.Map(
                providerId,
                providerModelId,
                upstreamModelId,
                statusCode,
                wasCancelled,
                tokens,
                ttft,
                elapsedMilliseconds,
                pricing,
                antigravityExecutionCapture.Attempts.Attempts,
                isFailureCatch ? antigravityExecutionCapture.FailureReason : explicitFailureReason,
                explicitOAuthAccountScopeKey ?? antigravityExecutionCapture.OAuthAccountScopeKey);
        }

        if (isFailureCatch && providerCredentialAttempts.Attempts.Count == 0)
        {
            return
            [
                UsageAttemptMapper.CreateSingle(
                    providerId,
                    providerModelId,
                    upstreamModelId,
                    statusCode,
                    isWinner: false,
                    wasCancelled,
                    tokens,
                    timeToFirstMeaningfulOutputMilliseconds: null,
                    elapsedMilliseconds,
                    pricing,
                    providerCredentialId: providerCredentialId)
            ];
        }

        return CodexUsageAttemptMapper.Map(
            providerId,
            providerModelId,
            upstreamModelId,
            statusCode,
            wasCancelled,
            tokens,
            isFailureCatch ? null : ttft,
            elapsedMilliseconds,
            pricing,
            providerCredentialAttempts.Attempts,
            isFailureCatch ? "upstream_request_failed" : explicitFailureReason,
            oauthAccountScopeKey: null);
    }

    private static bool RequestsIncludeUsage(JsonElement requestRoot)
        => requestRoot.TryGetProperty("stream_options", out var options) &&
           options.ValueKind == JsonValueKind.Object &&
           options.TryGetProperty("include_usage", out var includeUsage) &&
           includeUsage.ValueKind == JsonValueKind.True;

    private static string EnsureIncludeUsage(string json)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(json)?.AsObject()
            ?? throw new JsonException("Chat request must be a JSON object.");
        if (root["stream_options"] is not System.Text.Json.Nodes.JsonObject options)
        {
            options = new System.Text.Json.Nodes.JsonObject();
            root["stream_options"] = options;
        }

        options["include_usage"] = true;
        return root.ToJsonString();
    }

    private static bool IsUsageOnlyChatChunk(string data)
    {
        if (string.IsNullOrWhiteSpace(data) || string.Equals(data.Trim(), "[DONE]", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(data);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                (root.TryGetProperty("error", out var error) && error.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined) ||
                !root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            return root.TryGetProperty("choices", out var choices) &&
                   choices.ValueKind == JsonValueKind.Array &&
                   choices.GetArrayLength() == 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed record ResponseUsageCapture(UsageTokens Tokens, long? TimeToFirstMeaningfulOutputMilliseconds);

    private static async Task WriteRoutingErrorAsync(HttpContext context, RoutingDecision route)
    {
        var statusCode = route.FailureReason is RoutingFailureReason.ModelNotFound or RoutingFailureReason.ModelDisabled
            ? StatusCodes.Status404NotFound
            : StatusCodes.Status422UnprocessableEntity;
        await WriteErrorAsync(context, statusCode, route.Message ?? "The requested model could not be routed.", route.FailureReason.ToString()).ConfigureAwait(false);
    }

    private static async Task WriteErrorAsync(HttpContext context, int statusCode, string message, string code, string? parameter = null)
    {
        context.Response.StatusCode = statusCode;
        await Results.Json(OpenAiApiErrorResponse.Create(message, code, param: parameter), statusCode: statusCode)
            .ExecuteAsync(context)
            .ConfigureAwait(false);
    }
}
