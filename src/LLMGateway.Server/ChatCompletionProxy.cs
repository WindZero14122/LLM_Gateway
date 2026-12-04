using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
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
    IDataDirectoryProvider? dataDirectories = null)
{
    private const long MaxRequestBodyBytes = 20 * 1024 * 1024;
    private static readonly object UsageCaptureItemKey = new();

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
        string? providerCredentialId = null;
        Func<IReadOnlySet<string>, UpstreamCredential?>? authenticationFailoverResolver = null;
        var providerCredentialAttempts = new UpstreamAttemptCollector();
        IDisposable? managedCredentialGateLease = null;
        ProviderModel? routedProviderModel = null;
        CancellationTokenSource? providerTimeout = null;
        var requestWasStreaming = false;
        JsonDocument? requestDocument = null;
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
                rawJson = await ReadRequestBodyAsync(context.Request, context.RequestAborted).ConfigureAwait(false);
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
                requestDocument = JsonDocument.Parse(rawJson);
                requestRoot = requestDocument.RootElement;
                Diagnostics.DiagnosticSession.Current?.CaptureRequest(
                    requestRoot, "downstream", Encoding.UTF8.GetByteCount(rawJson));
                publicModelId = poolPublicModelId ?? OpenAiRequestJson.GetRequiredModelId(requestRoot);
                requirements = DetectCapabilityRequirements(requestRoot);
            }
            catch (JsonException)
            {
                await RecordRejectedAsync(StatusCodes.Status400BadRequest).ConfigureAwait(false);
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                    "The request must be a valid OpenAI-compatible JSON object with a string model field.",
                    "invalid_request_body", "model").ConfigureAwait(false);
                return;
            }
            ProviderModel? providerModel;
            string? directUpstreamModelId;
            if (candidateModel is not null)
            {
                providerModel = candidateModel;
                directUpstreamModelId = string.IsNullOrWhiteSpace(candidateUpstreamModelId)
                    ? candidateModel.ModelId
                    : candidateUpstreamModelId;
            }
            else
            {
                var exposedModel = _catalog.FindEnabledByPublicModelId(publicModelId);
                if (exposedModel is null)
                {
                    await RecordRejectedAsync(StatusCodes.Status404NotFound).ConfigureAwait(false);
                    await WriteErrorAsync(context, StatusCodes.Status404NotFound, $"No enabled exposed model exists for '{publicModelId}'.", "model_not_found", "model").ConfigureAwait(false);
                    return;
                }

                if (exposedModel.IsRace)
                {
                    await _raceExecutionService.ForwardAsync(context, exposedModel, GetRawJson(), requirements).ConfigureAwait(false);
                    return;
                }

                var route = _router.Resolve(new RouteRequest(publicModelId, requirements));
                if (!route.IsResolved || route.Target is null)
                {
                    var statusCode = route.FailureReason is RoutingFailureReason.ModelNotFound or RoutingFailureReason.ModelDisabled
                        ? StatusCodes.Status404NotFound
                        : StatusCodes.Status422UnprocessableEntity;
                    await RecordRejectedAsync(statusCode).ConfigureAwait(false);
                    await WriteRoutingErrorAsync(context, route).ConfigureAwait(false);
                    return;
                }

                providerModel = _catalog.FindById(route.Target.ProviderModelId);
                directUpstreamModelId = providerModel is null
                    ? null
                    : route.Target.Mapping.ResolveModelId(providerModel);
            }

            if (providerModel is null || !providerModel.IsEnabled)
            {
                await RecordRejectedAsync(StatusCodes.Status503ServiceUnavailable).ConfigureAwait(false);
                await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "The mapped provider model is unavailable.", "provider_model_unavailable").ConfigureAwait(false);
                return;
            }

            // 能力未知（没测过/没配）不等于能力不支持：旧行为把 Unknown 与 Unsupported 同等拒绝，
            // 于是任何带图（含历史消息里的截图）的请求对「Vision 未测」的模型都会被直接 422——
            // 实测 DeepSeek 官方 deepseek-flash 是支持图片的，只是网关没测过 → 成功率为 0。
            // 因此这里只对「显式 Unsupported」拒绝，Unknown 一律放行交给上游裁决（上游会说真话）。
            var capabilityMatch = CapabilityMatchResult.Evaluate(providerModel.Capabilities, requirements, allowUnknownCapabilities: true);
            if (!capabilityMatch.IsMatch)
            {
                var unsupported = string.Join(", ", capabilityMatch.Unsupported.Select(static capability => capability.ToString()));
                await RecordRejectedAsync(StatusCodes.Status422UnprocessableEntity).ConfigureAwait(false);
                await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity, $"The mapped provider model does not support this request's required capabilities: {unsupported}.", "provider_model_capability_mismatch").ConfigureAwait(false);
                return;
            }

            var provider = _catalog.FindProviderById(providerModel.ProviderId);
            if (provider is null || !provider.IsEnabled)
            {
                await RecordRejectedAsync(StatusCodes.Status503ServiceUnavailable).ConfigureAwait(false);
                await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "The mapped provider is unavailable.", "provider_unavailable").ConfigureAwait(false);
                return;
            }

            if (BailianSystemOneProtocol.IsRoute(provider, providerModel))
            {
                await RecordRejectedAsync(StatusCodes.Status422UnprocessableEntity).ConfigureAwait(false);
                await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity, "Use /v1/systemone for this model.", "systemone_wrong_endpoint", "model").ConfigureAwait(false);
                return;
            }

            providerId = provider.Id;
            providerModelId = providerModel.Id;
            routedProviderModel = providerModel;
            upstreamModelId = directUpstreamModelId!;
            Diagnostics.DiagnosticSession.Current?.Route(provider, providerModel, upstreamModelId);
            var isStreaming = OpenAiRequestJson.IsStreamingRequest(requestRoot);
            requestWasStreaming = isStreaming;
            // DeepSeek 思考模式的工具循环要求每条 assistant(tool_calls) 都回传 reasoning_content；
            // 客户端序列化时普遍会丢，网关在这里补齐（缓存命中用真实推理，否则空串）。
            var upstreamCancellationToken = context.RequestAborted;
            if (UpstreamRequestTimeoutPolicy.ResolveSeconds(provider) is int timeoutSeconds)
            {
                providerTimeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                providerTimeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                upstreamCancellationToken = providerTimeout.Token;
            }

            if (provider.Kind == ProviderKind.AcpAgent)
            {
                if (candidateModel is not null)
                {
                    await WriteErrorAsync(context, 422, "ACP providers are unavailable in race pools.", "acp_race_unsupported");
                    return;
                }
                acpExecutionCapture = new();
                var adapted = await context.RequestServices.GetRequiredService<AcpApiAdapter>().ExecuteAsync(
                    context, provider, GetRawJson(), publicModelId, upstreamModelId, isStreaming, responses: false, upstreamCancellationToken, acpExecutionCapture);
                captured = new ResponseUsageCapture(adapted.Tokens, adapted.TimeToFirstMeaningfulOutputMilliseconds);
                var acpCost = CostCalculator.Calculate(adapted.Tokens, providerModel.Pricing);
                await RecordUsageAsync(context, new UsageRecord(requestId, startedAt, publicModelId, isStreaming,
                    adapted.StatusCode, stopwatch.ElapsedMilliseconds,
                    acpExecutionCapture.PromptSent ? [new UsageAttempt(provider.Id, providerModel.Id, upstreamModelId, adapted.StatusCode, adapted.IsSuccessStatusCode, false,
                        adapted.Tokens, adapted.TimeToFirstMeaningfulOutputMilliseconds, stopwatch.ElapsedMilliseconds,
                        acpCost?.CalculatedCost, ToPriceSnapshot(providerModel.Pricing), acpCost?.CostSource,
                        FailureReason: acpExecutionCapture.FailureCode)] : [],
                    adapted.IsSuccessStatusCode ? LogicalRequestStatus.Succeeded :
                    acpExecutionCapture.PromptSent ? LogicalRequestStatus.Failed : LogicalRequestStatus.Rejected), CancellationToken.None);
                return;
            }

            if (provider.Kind == ProviderKind.CodexOAuth)
            {
                var adapted = await _codexChatCompletionsAdapter.ExecuteAsync(
                    context,
                    provider,
                    GetRawJson(),
                    upstreamModelId,
                    isStreaming,
                    upstreamCancellationToken,
                    providerModel.UseFastMode,
                    allowTransportRetry: candidateModel is null,
                    executionCapture: codexExecutionCapture = new CodexExecutionCapture()).ConfigureAwait(false);
                captured = new ResponseUsageCapture(adapted.Tokens, adapted.TimeToFirstMeaningfulOutputMilliseconds);
                var adaptedCost = CostCalculator.Calculate(adapted.Tokens, providerModel.Pricing);
                if (_runtimeConfiguration.DetailedRequestLoggingEnabled)
                {
                    await DetailedBodyLogger.WriteAsync(
                        publicModelId, provider.Id, upstreamModelId, GetRawJson(),
                        adapted.StatusCode, isStreaming, adapted.Body,
                        context.RequestAborted,
                        _dataDirectories).ConfigureAwait(false);
                }

                var adaptedStatus = adapted.StatusCode;
                await RecordUsageAsync(context, new UsageRecord(
                    requestId,
                    startedAt,
                    publicModelId,
                    isStreaming,
                    adaptedStatus,
                    stopwatch.ElapsedMilliseconds,
                    codexExecutionCapture?.UpstreamRequestSent == true
                        ? CodexUsageAttemptMapper.Map(
                            provider.Id, providerModel.Id, upstreamModelId, adaptedStatus,
                            wasCancelled: false, adapted.Tokens,
                            adapted.TimeToFirstMeaningfulOutputMilliseconds, stopwatch.ElapsedMilliseconds,
                            providerModel.Pricing, adapted.TransportAttempts ?? codexExecutionCapture.Attempts.Attempts,
                            adapted.FailureReason, adapted.OAuthAccountScopeKey)
                        : [],
                    adapted.IsSuccessStatusCode ? LogicalRequestStatus.Succeeded : LogicalRequestStatus.Failed),
                    CancellationToken.None).ConfigureAwait(false);
                _auditSink.Record(new AuditEvent(DateTimeOffset.UtcNow,
                    adapted.IsSuccessStatusCode ? "chat.completions.adapted" : "chat.completions.adapted.failed",
                    provider.Id, requestId, adaptedStatus, stopwatch.ElapsedMilliseconds, "responses_adapter"));
                return;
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

                captured = new ResponseUsageCapture(adapted.Tokens, adapted.TimeToFirstMeaningfulOutputMilliseconds);
                if (_runtimeConfiguration.DetailedRequestLoggingEnabled)
                {
                    await DetailedBodyLogger.WriteAsync(
                        publicModelId, provider.Id, upstreamModelId, GetRawJson(),
                        adapted.StatusCode, isStreaming, adapted.Body,
                        context.RequestAborted,
                        _dataDirectories).ConfigureAwait(false);
                }

                await RecordUsageAsync(context, new UsageRecord(
                    requestId,
                    startedAt,
                    publicModelId,
                    isStreaming,
                    adapted.StatusCode,
                    stopwatch.ElapsedMilliseconds,
                    new[] { new UsageAttempt(provider.Id, providerModel.Id, upstreamModelId, adapted.StatusCode, adapted.IsSuccessStatusCode, false, adapted.Tokens, adapted.TimeToFirstMeaningfulOutputMilliseconds, stopwatch.ElapsedMilliseconds, FailureReason: adapted.FailureReason, OAuthAccountScopeKey: adapted.OAuthAccountScopeKey) },
                    adapted.IsSuccessStatusCode ? LogicalRequestStatus.Succeeded : LogicalRequestStatus.Failed),
                    CancellationToken.None).ConfigureAwait(false);

                _auditSink.Record(new AuditEvent(DateTimeOffset.UtcNow,
                    adapted.IsSuccessStatusCode ? "chat.completions.adapted" : "chat.completions.adapted.failed",
                    provider.Id, requestId, adapted.StatusCode, stopwatch.ElapsedMilliseconds, "workbuddy_oauth"));
                return;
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
                captured = new ResponseUsageCapture(adapted.Tokens, adapted.TimeToFirstMeaningfulOutputMilliseconds);
                if (_runtimeConfiguration.DetailedRequestLoggingEnabled)
                {
                    await DetailedBodyLogger.WriteAsync(
                        publicModelId, provider.Id, upstreamModelId, GetRawJson(),
                        adapted.StatusCode, isStreaming, adapted.Body,
                        context.RequestAborted,
                        _dataDirectories).ConfigureAwait(false);
                }

                await RecordUsageAsync(context, new UsageRecord(
                    requestId,
                    startedAt,
                    publicModelId,
                    isStreaming,
                    adapted.StatusCode,
                    stopwatch.ElapsedMilliseconds,
                    AntigravityUsageAttemptMapper.Map(
                        provider.Id, providerModel.Id, upstreamModelId, adapted.StatusCode,
                        wasCancelled: false, adapted.Tokens, adapted.TimeToFirstMeaningfulOutputMilliseconds,
                        stopwatch.ElapsedMilliseconds, providerModel.Pricing, antigravityExecutionCapture.Attempts.Attempts,
                        adapted.FailureReason, adapted.OAuthAccountScopeKey),
                    adapted.IsSuccessStatusCode ? LogicalRequestStatus.Succeeded : LogicalRequestStatus.Failed),
                    CancellationToken.None).ConfigureAwait(false);
                _auditSink.Record(new AuditEvent(DateTimeOffset.UtcNow,
                    adapted.IsSuccessStatusCode ? "chat.completions.antigravity" : "chat.completions.antigravity.failed",
                    provider.Id, requestId, adapted.StatusCode, stopwatch.ElapsedMilliseconds, "cloud_code_assist"));
                return;
            }

            ProviderCredentialSelection credentialSelection;
            try
            {
                credentialSelection = context.Items.TryGetValue(typeof(ProviderCredentialSelection), out var candidateSelection) &&
                                      candidateSelection is ProviderCredentialSelection pinnedSelection
                    ? pinnedSelection
                    : _runtimeConfiguration.TryGetProviderCredentialStrategy(provider.Id, out _)
                        ? _runtimeConfiguration.SelectProviderCredential(provider.Id, expectedRoute: provider)
                        : new ProviderCredentialSelection(provider.Id, null, _configuration.GetProviderApiKey(provider.Id),
                            provider.BaseUrl, AllowsAuthenticationFailover: false, IsManagedKeySet: false);
            }
            catch (ProviderCredentialUnavailableException)
            {
                throw;
            }
            catch (Exception exception) when (exception is KeyNotFoundException or CryptographicException or FormatException)
            {
                throw new ProviderCredentialUnavailableException("provider_credential_missing", exception);
            }
            var providerKey = credentialSelection.ApiKey;
            providerCredentialId = credentialSelection.CredentialId;
            if (credentialSelection.IsManagedKeySet && candidateModel is null)
            {
                managedCredentialGateLease = await ResponsesEndpoint.AcquireProviderSlotAsync(
                    context, provider, context.RequestServices.GetRequiredService<TestConcurrencyGate>()).ConfigureAwait(false);
                if (managedCredentialGateLease is null) return;
            }
            if (credentialSelection.AllowsAuthenticationFailover)
            {
                var selector = context.RequestServices.GetRequiredService<ProviderCredentialSelector>();
                authenticationFailoverResolver = excluded =>
                {
                    var alternative = selector.SelectAlternative(provider, excluded, providerCredentialId);
                    if (alternative is not null) providerCredentialId = alternative.CredentialId;
                    return alternative;
                };
            }
            var upstreamProtocol = provider.Kind switch
            {
                ProviderKind.SenseNovaLegacyApiKey => UpstreamProtocol.ChatCompletions,
                ProviderKind.SenseNovaResponsesApiKey => UpstreamProtocol.Responses,
                _ => providerModel.ProtocolOverride ?? provider.Protocol
            };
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
                    providerCredentialAttempts).ConfigureAwait(false);
                captured = new ResponseUsageCapture(adapted.Tokens, adapted.TimeToFirstMeaningfulOutputMilliseconds);
                var adaptedCost = CostCalculator.Calculate(adapted.Tokens, providerModel.Pricing);
                if (_runtimeConfiguration.DetailedRequestLoggingEnabled)
                {
                    await DetailedBodyLogger.WriteAsync(
                        publicModelId, provider.Id, upstreamModelId, GetRawJson(),
                        adapted.StatusCode, isStreaming, adapted.Body,
                        context.RequestAborted,
                        _dataDirectories).ConfigureAwait(false);
                }

                await RecordUsageAsync(context, new UsageRecord(
                    requestId,
                    startedAt,
                    publicModelId,
                    isStreaming,
                    adapted.StatusCode,
                    stopwatch.ElapsedMilliseconds,
                    CodexUsageAttemptMapper.Map(provider.Id, providerModel.Id, upstreamModelId, adapted.StatusCode,
                        wasCancelled: false, adapted.Tokens, adapted.TimeToFirstMeaningfulOutputMilliseconds,
                        stopwatch.ElapsedMilliseconds, providerModel.Pricing, providerCredentialAttempts.Attempts,
                        adapted.FailureReason, oauthAccountScopeKey: null),
                    adapted.IsSuccessStatusCode ? LogicalRequestStatus.Succeeded : LogicalRequestStatus.Failed),
                    CancellationToken.None).ConfigureAwait(false);
                _auditSink.Record(new AuditEvent(DateTimeOffset.UtcNow,
                    adapted.IsSuccessStatusCode ? "chat.completions.adapted" : "chat.completions.adapted.failed",
                    provider.Id, requestId, adapted.StatusCode, stopwatch.ElapsedMilliseconds, "responses_adapter"));
                return;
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
                    providerCredentialAttempts).ConfigureAwait(false);
                captured = new ResponseUsageCapture(adapted.Tokens, adapted.TimeToFirstMeaningfulOutputMilliseconds);
                var adaptedCost = CostCalculator.Calculate(adapted.Tokens, providerModel.Pricing);
                if (_runtimeConfiguration.DetailedRequestLoggingEnabled)
                {
                    await DetailedBodyLogger.WriteAsync(
                        publicModelId, provider.Id, upstreamModelId, GetRawJson(),
                        adapted.StatusCode, isStreaming, adapted.Body,
                        context.RequestAborted,
                        _dataDirectories).ConfigureAwait(false);
                }

                await RecordUsageAsync(context, new UsageRecord(
                    requestId,
                    startedAt,
                    publicModelId,
                    isStreaming,
                    adapted.StatusCode,
                    stopwatch.ElapsedMilliseconds,
                    CodexUsageAttemptMapper.Map(provider.Id, providerModel.Id, upstreamModelId, adapted.StatusCode,
                        wasCancelled: false, adapted.Tokens, adapted.TimeToFirstMeaningfulOutputMilliseconds,
                        stopwatch.ElapsedMilliseconds, providerModel.Pricing, providerCredentialAttempts.Attempts,
                        failureReason: null, oauthAccountScopeKey: null),
                    adapted.IsSuccessStatusCode ? LogicalRequestStatus.Succeeded : LogicalRequestStatus.Failed),
                    CancellationToken.None).ConfigureAwait(false);
                _auditSink.Record(new AuditEvent(DateTimeOffset.UtcNow,
                    adapted.IsSuccessStatusCode ? "chat.completions.adapted" : "chat.completions.adapted.failed",
                    provider.Id, requestId, adapted.StatusCode, stopwatch.ElapsedMilliseconds, "anthropic_messages_adapter"));
                return;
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
            var detailedRequestLogging = _runtimeConfiguration.DetailedRequestLoggingEnabled;
            if (detailedRequestLogging)
            {
                _ = GetRawJson();
            }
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
                new UpstreamExecutionContext(provider.Kind, provider.BaseUrl, upstreamModelId, UpstreamProtocol.ChatCompletions,
                    AllowRetry: true, NetworkOptions: provider.NetworkOptions,
                    ProviderCredentialId: providerCredentialId,
                    AuthenticationFailoverResolver: authenticationFailoverResolver,
                    AttemptCollector: providerCredentialAttempts),
                Utf8Body: finalUtf8Body);

            requestRoot = default;
            requestDocument.Dispose();
            requestDocument = null;

            upstreamRequestStarted = true;
            await using var upstreamResponse = await _upstreamClient.SendAsync(upstreamRequest, upstreamCancellationToken).ConfigureAwait(false);
            var (capture, responseBody) = await CopyUpstreamResponseAsync(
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
                caller).ConfigureAwait(false);
            captured = capture;
            var usage = capture.Tokens;
            var cost = CostCalculator.Calculate(usage, providerModel.Pricing);
            if (detailedRequestLogging)
            {
                await DetailedBodyLogger.WriteAsync(
                    publicModelId, provider.Id, upstreamModelId, GetRawJson(),
                    upstreamResponse.StatusCode, isStreaming, responseBody,
                    context.RequestAborted,
                    _dataDirectories).ConfigureAwait(false);
            }

            var finalStatus = upstreamResponse.IsSuccessStatusCode
                ? LogicalRequestStatus.Succeeded
                : LogicalRequestStatus.Failed;
            await RecordUsageAsync(context, new UsageRecord(
                requestId,
                startedAt,
                publicModelId,
                isStreaming,
                upstreamResponse.StatusCode,
                stopwatch.ElapsedMilliseconds,
                CodexUsageAttemptMapper.Map(provider.Id, providerModel.Id, upstreamModelId, upstreamResponse.StatusCode,
                    wasCancelled: false, usage, capture.TimeToFirstMeaningfulOutputMilliseconds,
                    stopwatch.ElapsedMilliseconds, providerModel.Pricing, providerCredentialAttempts.Attempts,
                    failureReason: null, oauthAccountScopeKey: null),
                finalStatus), CancellationToken.None).ConfigureAwait(false);
            _auditSink.Record(new AuditEvent(DateTimeOffset.UtcNow,
                upstreamResponse.IsSuccessStatusCode ? "chat.completions" : "chat.completions.failed",
                provider.Id, requestId, upstreamResponse.StatusCode, stopwatch.ElapsedMilliseconds));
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
        catch (OperationCanceledException) when (providerTimeout?.IsCancellationRequested == true && !IsUsageCaptureRequest(context))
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
            WriteDiagnostics("chat.completions.antigravity_transport_failed", exception);
            var attempts = antigravityExecutionCapture?.Attempts.Attempts ?? exception.Attempts;
            var usageAttempts = routedProviderModel is null || providerId is null || providerModelId is null || upstreamModelId is null
                ? Array.Empty<UsageAttempt>()
                : AntigravityUsageAttemptMapper.Map(
                    providerId, providerModelId, upstreamModelId, StatusCodes.Status502BadGateway,
                    wasCancelled: false, antigravityExecutionCapture?.Tokens ?? UsageTokens.Unknown,
                    null, stopwatch.ElapsedMilliseconds, routedProviderModel.Pricing, attempts,
                    exception.Code, antigravityExecutionCapture?.OAuthAccountScopeKey);
            await RecordUsageAsync(context, new UsageRecord(
                requestId, startedAt, publicModelId ?? "unknown_model", requestWasStreaming,
                StatusCodes.Status502BadGateway, stopwatch.ElapsedMilliseconds, usageAttempts, LogicalRequestStatus.Failed),
                CancellationToken.None).ConfigureAwait(false);
            _auditSink.Record(new AuditEvent(DateTimeOffset.UtcNow, "chat.completions.failed", providerId,
                requestId, StatusCodes.Status502BadGateway, stopwatch.ElapsedMilliseconds, exception.Code));
            await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                "The Antigravity upstream request could not be completed.", exception.Code).ConfigureAwait(false);
        }
        catch (ProviderCredentialUnavailableException exception)
        {
            WriteDiagnostics("chat.completions.credential_missing", exception);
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
            WriteDiagnostics("chat.completions.upstream_invalid_response", exception);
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
            WriteDiagnostics("chat.completions.codex_transport_failed", exception);
            await RecordUnsuccessfulAttemptAsync(StatusCodes.Status502BadGateway, wasCancelled: false,
                onlyIfUpstreamAttempted: true).ConfigureAwait(false);
            await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                "The Codex upstream request could not be completed.", exception.Code).ConfigureAwait(false);
        }
        catch (Exception exception) when (HasUpstreamExecutionStarted() && CanWriteError(context) &&
            exception is HttpRequestException or IOException or DecoderFallbackException)
        {
            WriteDiagnostics("chat.completions.upstream_transport_failed", exception);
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
            WriteDiagnostics("chat.completions.internal_failed", exception);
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
            managedCredentialGateLease?.Dispose();
            providerTimeout?.Dispose();
        }

        string GetRawJson()
            => rawJson ?? throw new InvalidOperationException("The request body has not been loaded.");

        bool HasUpstreamExecutionStarted()
            => upstreamRequestStarted || providerCredentialAttempts.Attempts.Count > 0 ||
               codexExecutionCapture?.UpstreamRequestSent == true ||
               antigravityExecutionCapture?.Attempts.Attempts.Count > 0 ||
               acpExecutionCapture?.PromptSent == true;

        void WriteDiagnostics(string tag, Exception exception)
        {
            try
            {
                RollingFileLogger.AppendLine(
                    _dataDirectories ?? GatewayDataDirectories.Default,
                    "LLMGateway-app.log",
                    DateTimeOffset.UtcNow.ToString("O") + " " + tag + " -> " + exception,
                    maxFileBytes: 8 * 1024 * 1024);
            }
            catch
            {
                // 诊断失败不影响 API 错误响应。
            }
        }

        async Task RecordUnsuccessfulAttemptAsync(
            int statusCode,
            bool wasCancelled,
            UsageTokens? partialTokens = null,
            bool onlyIfUpstreamAttempted = false,
            string? failureReason = null)
        {
            if (providerId is null || providerModelId is null || upstreamModelId is null || publicModelId is null)
            {
                return;
            }

            // 客户端断开/超时时若已捕获部分 usage（流式事件里的最终统计），
            // 记录真实 token 而不是整单 Unknown。
            var tokens = partialTokens ?? acpExecutionCapture?.Tokens ?? antigravityExecutionCapture?.Tokens ?? UsageTokens.Unknown;
            var upstreamAttempted = upstreamRequestStarted || providerCredentialAttempts.Attempts.Count > 0 ||
                codexExecutionCapture?.UpstreamRequestSent == true ||
                codexExecutionCapture?.Attempts.Attempts.Count > 0 ||
                antigravityExecutionCapture?.Attempts.Attempts.Count > 0 ||
                acpExecutionCapture?.PromptSent == true;
            if (onlyIfUpstreamAttempted && !upstreamAttempted)
            {
                await RecordUsageAsync(context, new UsageRecord(
                    requestId,
                    startedAt,
                    publicModelId,
                    requestWasStreaming,
                    statusCode,
                    stopwatch.ElapsedMilliseconds,
                    Array.Empty<UsageAttempt>(),
                    wasCancelled ? LogicalRequestStatus.Cancelled : LogicalRequestStatus.Failed),
                    CancellationToken.None).ConfigureAwait(false);
                return;
            }

            var cost = routedProviderModel is { Pricing: { } pricing }
                ? CostCalculator.Calculate(tokens, pricing)
                : null;
            var attempts = acpExecutionCapture is { PromptSent: false } ||
                           (codexExecutionCapture is not null && codexExecutionCapture.UpstreamRequestSent != true)
                ? Array.Empty<UsageAttempt>()
                : antigravityExecutionCapture is not null
                ? AntigravityUsageAttemptMapper.Map(
                    providerId, providerModelId, upstreamModelId, statusCode, wasCancelled, tokens,
                    antigravityExecutionCapture.TimeToFirstMeaningfulOutputMilliseconds,
                    stopwatch.ElapsedMilliseconds, routedProviderModel?.Pricing,
                    antigravityExecutionCapture.Attempts.Attempts, failureReason ?? antigravityExecutionCapture.FailureReason,
                    antigravityExecutionCapture.OAuthAccountScopeKey)
                : codexExecutionCapture is not null
                ? CodexUsageAttemptMapper.Map(
                    providerId, providerModelId, upstreamModelId, statusCode, wasCancelled, tokens,
                    codexExecutionCapture.TimeToFirstMeaningfulOutputMilliseconds,
                    stopwatch.ElapsedMilliseconds, routedProviderModel?.Pricing,
                    codexExecutionCapture.Attempts.Attempts, failureReason ?? codexExecutionCapture.FailureReason,
                    codexExecutionCapture.OAuthAccountScopeKey)
                : providerCredentialAttempts.Attempts.Count > 0
                ? CodexUsageAttemptMapper.Map(
                    providerId, providerModelId, upstreamModelId, statusCode, wasCancelled, tokens,
                    null, stopwatch.ElapsedMilliseconds, routedProviderModel?.Pricing,
                    providerCredentialAttempts.Attempts, failureReason ?? "upstream_request_failed")
                : [new UsageAttempt(providerId, providerModelId, upstreamModelId, statusCode,
                    IsWinner: false, wasCancelled, tokens, acpExecutionCapture?.TimeToFirstMeaningfulOutputMilliseconds, stopwatch.ElapsedMilliseconds,
                    cost?.CalculatedCost, ToPriceSnapshot(routedProviderModel?.Pricing), cost?.CostSource,
                    FailureReason: failureReason ?? acpExecutionCapture?.FailureCode,
                    ProviderCredentialId: providerCredentialId)];
            await RecordUsageAsync(context, new UsageRecord(
                requestId,
                startedAt,
                publicModelId,
                IsStreaming: requestWasStreaming,
                statusCode,
                stopwatch.ElapsedMilliseconds,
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
                    publicModelId ?? "unknown_model",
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

    private static UsagePriceSnapshot? ToPriceSnapshot(ProviderModelPricing? pricing)
        => pricing is null
            ? null
            : new UsagePriceSnapshot(
                pricing.InputPerMillionTokens,
                pricing.CachedReadPerMillionTokens,
                pricing.CacheWritePerMillionTokens,
                pricing.OutputPerMillionTokens,
                pricing.Currency);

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

    private static async Task<string> ReadRequestBodyAsync(HttpRequest request, CancellationToken cancellationToken)
        => await RequestBodyReader.ReadUtf8Async(request, MaxRequestBodyBytes, cancellationToken).ConfigureAwait(false);

    private static CapabilityRequirements DetectCapabilityRequirements(JsonElement root)
    {
        var required = new HashSet<Capability>();
        if (root.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() > 0)
        {
            required.Add(Capability.ToolCalling);
        }

        if (root.TryGetProperty("response_format", out var responseFormat) && responseFormat.ValueKind == JsonValueKind.Object &&
            responseFormat.TryGetProperty("type", out var responseType) && responseType.ValueKind == JsonValueKind.String &&
            responseType.GetString() is "json_schema")
        {
            required.Add(Capability.StructuredOutput);
        }

        if (root.TryGetProperty("messages", out var messages) && ContainsMediaContent(messages, "image_url", "input_image"))
        {
            required.Add(Capability.Vision);
        }
        if (root.TryGetProperty("messages", out messages) && ContainsMediaContent(messages, "video_url", "input_video"))
        {
            required.Add(Capability.Video);
        }

        return new CapabilityRequirements(required);
    }

    private static bool ContainsMediaContent(JsonElement messages, string chatType, string responsesType)
    {
        if (messages.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var message in messages.EnumerateArray())
        {
            if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("type", out var type) &&
                    type.ValueKind == JsonValueKind.String &&
                    (type.GetString() == chatType || type.GetString() == responsesType))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static async Task<(ResponseUsageCapture Capture, string? Body)> CopyUpstreamResponseAsync(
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
        GatewayAuthenticationPartition? reasoningCaller = null)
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
            return (new ResponseUsageCapture(OpenAiUsageParser.Parse(body), null), body);
        }

        if (!upstreamResponse.IsSuccessStatusCode)
        {
            var errorBody = await UpstreamResponseReader.ReadUtf8StringAsync(upstreamResponse.Content, cancellationToken).ConfigureAwait(false);
            await context.Response.WriteAsync(errorBody, cancellationToken).ConfigureAwait(false);
            return (new ResponseUsageCapture(OpenAiUsageParser.Parse(errorBody), null), errorBody);
        }

        context.Response.Headers.CacheControl = "no-cache";
        await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false), leaveOpen: true);
        await using var upstreamStream = await upstreamResponse.OpenStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var stream = UpstreamResponseReader.Limit(upstreamStream);
        var tokens = UsageTokens.Unknown;
        long? timeToFirstMeaningfulOutput = null;
        var bodyLog = new StringBuilder(64 * 1024);
        var reasoningText = reasoningProviderId is not null ? new StringBuilder() : null;
        var reasoningToolCallIds = reasoningProviderId is not null ? new List<string>() : null;
        var sawTerminalEvent = false;
        try
        {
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
                if (HasUsage(candidate))
                {
                    tokens = candidate;
                }

                sawTerminalEvent |= IsTerminalChatEvent(@event.Data);

                if (bodyLog.Length < 1_000_000)
                {
                    if (!string.IsNullOrEmpty(@event.Event))
                    {
                        bodyLog.Append("event: ").Append(@event.Event).Append('\n');
                    }

                    bodyLog.Append("data: ").Append(@event.Data).Append("\n\n");
                }

                await WriteServerSentEventAsync(writer, @event, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!IsUsageCaptureRequest(context))
        {
            // 客户端断开/上游超时：已收到的事件里可能带最终 usage，
            // 返回部分捕获让账本记下已产生的 token，而不是整单 Unknown。
        }

        if (IsUsageCaptureRequest(context) && !sawTerminalEvent)
        {
            throw new EndOfStreamException("The upstream chat stream ended before its terminal event.");
        }

        if (reasoningProviderId is not null && reasoningCache is not null && reasoningText is not null && reasoningToolCallIds is not null)
        {
            reasoningCache.Remember(reasoningCaller, reasoningProviderId, reasoningToolCallIds, reasoningText.ToString(), reasoningProviderCredentialId);
        }

        return (new ResponseUsageCapture(tokens, timeToFirstMeaningfulOutput), bodyLog.ToString());
    }

    private static bool HasUsage(UsageTokens tokens)
        => tokens.InputTokens is not null || tokens.CachedReadTokens is not null || tokens.CacheWriteTokens is not null ||
           tokens.OutputTokens is not null || tokens.ReasoningTokens is not null || tokens.TotalTokens is not null;

    private static bool IsTerminalChatEvent(string data)
    {
        if (data.Trim().Equals("[DONE]", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(data);
            return document.RootElement.TryGetProperty("choices", out var choices) &&
                   choices.ValueKind == JsonValueKind.Array &&
                   choices.EnumerateArray().Any(static choice =>
                       choice.TryGetProperty("finish_reason", out var finishReason) &&
                       finishReason.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task WriteServerSentEventAsync(StreamWriter writer, ServerSentEvent @event, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(@event.Event))
        {
            await writer.WriteLineAsync($"event: {@event.Event}".AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrEmpty(@event.Id))
        {
            await writer.WriteLineAsync($"id: {@event.Id}".AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        foreach (var line in @event.Data.Split('\n'))
        {
            await writer.WriteLineAsync($"data: {line}".AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        await writer.WriteLineAsync(ReadOnlyMemory<char>.Empty, cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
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
