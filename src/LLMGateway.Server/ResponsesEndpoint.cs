using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Text;
using LLMGateway.Providers;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers.Protocols;
using LLMGateway.Providers.Codex;
using LLMGateway.Server.Acp;
using LLMGateway.Server.OAuth;
using LLMGateway.Server.Testing;
using LLMGateway.Providers.Antigravity;

namespace LLMGateway.Server;

/// <summary>
/// OpenAI Responses API 端点（POST /v1/responses）。
/// 端点是否可用跟随网关进程生命周期，不再由单独的首页开关控制。
/// API-key 供应商按其协议配置选择 Direct 透传或 Responses→Chat Completions 适配；
/// OAuth 供应商继续走 Codex Responses 执行器。两条路径都旁路记录 usage/cost；
/// Race models use the explicit pool scheduler and the bounded Responses replay adapter.
/// </summary>
public static class ResponsesEndpoint
{
    private static readonly HashSet<string> HopByHopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection",
        "Keep-Alive",
        "Proxy-Authenticate",
        "Proxy-Authorization",
        "TE",
        "Trailer",
        "Transfer-Encoding",
        "Upgrade",
        "Content-Length"
    };

    public static IEndpointRouteBuilder MapResponsesEndpoint(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/v1/responses", HandleAsync);
        // A local Codex client probes its Responses WebSocket transport with a
        // GET upgrade first. Kestrel's own "method not allowed" answer for a
        // POST-only route is 405, which makes the client run its whole retry
        // ladder before falling back; 426 with the WebSocket version header
        // makes it fall back on the first try.
        endpoints.MapGet("/v1/responses", RejectWebSocketUpgradeAsync);
        return endpoints;
    }

    private static async Task RejectWebSocketUpgradeAsync(HttpContext context)
    {
        // Checked by hand: Kestrel does not surface the WebSocket feature for a
        // route that was never mapped with WebSocket support, so
        // IsWebSocketRequest stays false here.
        var connection = context.Request.Headers.Connection.ToString();
        var upgrade = context.Request.Headers.Upgrade.ToString();
        var isUpgradeRequest =
            connection.Contains("upgrade", StringComparison.OrdinalIgnoreCase) &&
            upgrade.Contains("websocket", StringComparison.OrdinalIgnoreCase);

        if (!isUpgradeRequest)
        {
            await WriteErrorAsync(context, StatusCodes.Status405MethodNotAllowed,
                "The Responses endpoint accepts POST requests only.", "method_not_allowed").ConfigureAwait(false);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
        context.Response.Headers["Sec-WebSocket-Version"] = "13";
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(
            "This gateway does not serve the Responses WebSocket transport; use HTTPS.",
            context.RequestAborted).ConfigureAwait(false);
    }

    internal static async Task HandleAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        GatewayRuntimeConfiguration runtime,
        GatewayCatalog catalog,
        IHttpClientFactory httpClientFactory,
        IUsageLedger usageLedger,
        ILoggerFactory loggerFactory,
        ResponsesChatCompletionsAdapter responsesChatCompletionsAdapter,
        ICodexResponsesExecutor codexResponsesExecutor,
        CodexAccountResolver codexAccountResolver,
        AntigravityResponsesAdapter antigravityResponsesAdapter,
        WorkBuddyResponsesAdapter? workBuddyResponsesAdapter = null,
        ResponsesAnthropicMessagesAdapter? responsesAnthropicMessagesAdapter = null,
        CodexInternalModelRouteResolver? internalRouteResolver = null,
        IProviderCredentialDispatchValidator? credentialDispatchValidator = null)
    {
        var stopwatch = Stopwatch.StartNew();
        var startedAt = DateTimeOffset.UtcNow;
        var requestId = context.TraceIdentifier;
        var portableContextEnabled = runtime.PortableContextEnabled;
        var publicModelId = "unknown_model";
        var requestWasStreaming = false;
        var upstreamResponseTooLarge = false;
        var rejectedByProviderAdmission = false;
        var rejectedByToolOutputValidation = false;
        var statisticsPassthrough = false;
        ResponsesCompactionCoordinator? compactionCoordinator = null;
        long? directExecutionStarted = null;
        var logger = loggerFactory.CreateLogger("LLMGateway.Server.Responses");
        Provider? selectedProvider = null;
        ProviderModel? selectedProviderModel = null;
        var usageCapture = new UsageCapture();
        AntigravityExecutionCapture? antigravityExecutionCapture = null;
        CodexExecutionCapture? codexExecutionCapture = null;
        AcpExecutionCapture? acpExecutionCapture = null;

        try
        {
        if (await GatewayEndpointAuthentication.TryAuthenticateAsync(context, authenticator).ConfigureAwait(false))
        {
            return;
        }

        var authenticatedCodex = CodexClientToken.GetAuthenticated(context);
        var codexClientRequest = authenticatedCodex is not null;
        var statistics = codexClientRequest && runtime.CodexConnectionMode == CodexConnectionMode.Statistics;
        if (statistics)
        {
            statisticsPassthrough = true;
            portableContextEnabled = false;
        }
        var ingressBodyLimit = ResponsesRequestBodyBudget.GetIngressLimit(codexClientRequest);
        if (codexClientRequest && context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } maxRequestBodySizeFeature)
        {
            maxRequestBodySizeFeature.MaxRequestBodySize = ResponsesRequestBodyBudget.CodexLimitBytes;
        }
        string rawJson;
        try
        {
            rawJson = await RequestBodyReader.ReadUtf8Async(context.Request, ingressBodyLimit, context.RequestAborted).ConfigureAwait(false);
        }
        catch (RequestBodyTooLargeException exception)
        {
            await RejectRequestBodyTooLargeAsync(context, exception, "request_read").ConfigureAwait(false);
            return;
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            await RejectRequestBodyTooLargeAsync(context,
                new RequestBodyTooLargeException(ingressBodyLimit, ingressBodyLimit + 1,
                    RequestBodyTooLargeFailurePhase.RequestBody), "request_read").ConfigureAwait(false);
            return;
        }
        catch (UnsupportedRequestBodyEncodingException)
        {
            await WriteErrorAsync(context, StatusCodes.Status415UnsupportedMediaType,
                "The request Content-Encoding is not supported.", "unsupported_content_encoding").ConfigureAwait(false);
            return;
        }
        catch (DecoderFallbackException)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                "Invalid UTF-8 request body.", "invalid_request").ConfigureAwait(false);
            return;
        }

        Diagnostics.DiagnosticSession.Current?.CaptureRequest(rawJson, "downstream");
        string modelId;
        var isThreadTitleRequest = false;
        try
        {
            using var document = JsonDocument.Parse(rawJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("model", out var modelElement) ||
                modelElement.ValueKind != JsonValueKind.String)
            {
                throw new JsonException("The Responses request must be a JSON object with a string model field.");
            }

            modelId = modelElement.GetString() ?? string.Empty;
            requestWasStreaming = document.RootElement.TryGetProperty("stream", out var streamElement) &&
                                  streamElement.ValueKind == JsonValueKind.True;
            isThreadTitleRequest = CodexThreadTitleRequest.IsThreadTitleRequest(
                rawJson,
                context.Request.Headers["x-codex-turn-metadata"].FirstOrDefault());
            Diagnostics.DiagnosticSession.Current?.Set(
                "gateway.session_title_request_detected",
                isThreadTitleRequest);
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                "Invalid JSON body.", "invalid_request").ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(modelId))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "The model field is required.", "missing_model", "model").ConfigureAwait(false);
            return;
        }

        // Statistics mode is an allowlist, not a preferred route. A missing or stale
        // ID must never fall back to an explicit mapping, pool or third-party alias.
        CodexInternalModelRoute? internalRoute = statistics
            ? await CodexStatisticsCatalog.ResolveAsync(runtime.CurrentSnapshot.Catalog, codexAccountResolver,
                authenticatedCodex!, modelId, context.RequestAborted,
                context.RequestServices.GetService<ICodexStatisticsModelDiscovery>(),
                CodexStatisticsCatalog.ReadClientVersion(context)).ConfigureAwait(false)
            : null;
        ExposedModel? exposedModel = statistics ? internalRoute?.ExposedModel : catalog.FindEnabledByPublicModelId(modelId);
        var isAutoReviewRequest = CodexInternalModels.IsAutoReviewModel(modelId) &&
                                  exposedModel is null;
        // Desktop Codex runs automatic titling as a hidden task with its built-in
        // model. Only that exact request may use the implicit first-party route;
        // explicit public mappings and all other requests keep their old behavior.
        var useNativeTitleRoute = isThreadTitleRequest &&
                                  CodexInternalModels.IsThreadTitleModel(modelId) &&
                                  exposedModel is null;
        if (useNativeTitleRoute)
        {
            var routeResolver = internalRouteResolver ??
                context.RequestServices.GetRequiredService<CodexInternalModelRouteResolver>();
            var resolution = statistics
                ? await routeResolver.ResolveStatisticsFeatureAsync(modelId, catalog, runtime.CurrentSnapshot.Catalog,
                    authenticatedCodex!, context.RequestAborted).ConfigureAwait(false)
                : await routeResolver.ResolveThreadTitleAsync(catalog, modelId, authenticatedCodex,
                    context.RequestAborted).ConfigureAwait(false);
            internalRoute = await ResolveInternalRouteOrWriteErrorAsync(
                context,
                resolution,
                "The Codex automatic title route is unavailable.",
                "gateway.session_title_route").ConfigureAwait(false);
            if (internalRoute is null)
            {
                return;
            }

            exposedModel = internalRoute.ExposedModel;
        }

        if (isAutoReviewRequest)
        {
            var routeResolver = internalRouteResolver ??
                context.RequestServices.GetRequiredService<CodexInternalModelRouteResolver>();
            var resolution = statistics
                ? await routeResolver.ResolveStatisticsFeatureAsync(modelId, catalog, runtime.CurrentSnapshot.Catalog,
                    authenticatedCodex!, context.RequestAborted).ConfigureAwait(false)
                : await routeResolver.ResolveAutoReviewAsync(catalog, authenticatedCodex,
                    context.RequestAborted).ConfigureAwait(false);
            internalRoute = await ResolveInternalRouteOrWriteErrorAsync(
                context,
                resolution,
                "The Codex automatic review route is unavailable.",
                "gateway.auto_review_route").ConfigureAwait(false);
            if (internalRoute is null)
            {
                return;
            }

            exposedModel = internalRoute.ExposedModel;
        }

        if (exposedModel is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, $"No enabled exposed model exists for '{modelId}'.", "model_not_found", "model").ConfigureAwait(false);
            return;
        }

        // Codex may send an ASCII-safe alias for the configured public ID.
        // Keep the caller's modelId for routing and response rewriting, while
        // persisting the canonical exposed ID in the usage ledger.
        publicModelId = exposedModel.PublicModelId;

        var rawBodyBytes = ResponsesRequestBodyBudget.GetUtf8ByteCount(rawJson);
        if (exposedModel.IsRace && rawBodyBytes > ResponsesRequestBodyBudget.OrdinaryLimitBytes)
        {
            await RejectRequestBodyTooLargeAsync(context,
                ResponsesRequestBodyBudget.CreateRoutedBodyTooLargeException(
                    rawBodyBytes, ResponsesRequestBodyBudget.OrdinaryLimitBytes),
                "route_resolution").ConfigureAwait(false);
            return;
        }

        if (exposedModel.IsRace)
        {
            await context.RequestServices.GetRequiredService<RaceResponsesRelay>()
                .ForwardAsync(context, exposedModel, rawJson, portableContextEnabled,
                    storeCompletedReplay: !isThreadTitleRequest).ConfigureAwait(false);
            return;
        }

        if (exposedModel.DirectMapping is not { } directMapping)
        {
            await WriteErrorAsync(context, StatusCodes.Status501NotImplemented,
                "Race models are not supported by the Responses API yet; use /v1/chat/completions instead.", "responses_race_not_supported").ConfigureAwait(false);
            return;
        }

        var routeResolution = DirectRouteResolver.ValidateProviderTarget(
            catalog,
            exposedModel,
            internalRoute?.ProviderModel ?? catalog.FindById(directMapping.ProviderModelId),
            internalRoute?.Provider,
            directMapping.ResolveModelId(internalRoute?.ProviderModel ?? catalog.FindById(directMapping.ProviderModelId) ?? new ProviderModel("missing", "missing", "missing")));
        var providerModel = routeResolution.ProviderModel;
        var provider = routeResolution.Provider;
        selectedProviderModel = providerModel;
        selectedProvider = provider;
        switch (routeResolution.FailureReason)
        {
            case DirectRouteFailureReason.ProviderModelUnavailable:
                await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "The mapped provider model is unavailable.", "provider_model_unavailable").ConfigureAwait(false);
                return;
            case DirectRouteFailureReason.ProviderUnavailable:
                await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "The mapped provider is unavailable.", "provider_unavailable").ConfigureAwait(false);
                return;
            case DirectRouteFailureReason.DedicatedProtocolWrongEndpoint:
                await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity, "Use this model's dedicated API endpoint.", "model_protocol_wrong_endpoint", "model").ConfigureAwait(false);
                return;
            case DirectRouteFailureReason.SystemOneWrongEndpoint:
                await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity, "Use /v1/systemone for this model.", "systemone_wrong_endpoint", "model").ConfigureAwait(false);
                return;
        }
        providerModel = routeResolution.ProviderModel!;
        provider = routeResolution.Provider!;

        var routedBodyLimit = ResponsesRequestBodyBudget.GetRoutedLimit(codexClientRequest, provider.Kind);
        if (rawBodyBytes > routedBodyLimit)
        {
            await RejectRequestBodyTooLargeAsync(context,
                ResponsesRequestBodyBudget.CreateRoutedBodyTooLargeException(rawBodyBytes, routedBodyLimit),
                "route_resolution").ConfigureAwait(false);
            return;
        }

        Diagnostics.DiagnosticSession.Current?.Route(provider, providerModel, directMapping.ResolveModelId(providerModel));
        Diagnostics.DiagnosticSession.Current?.Set("gateway.portable_context_enabled", portableContextEnabled);
        string apiKey = string.Empty;
        ProviderCredentialSelection? credentialSelection = null;
        string? providerCredentialId = null;
        int? providerCredentialRevision = null;
        string routeKey = string.Empty;
        Func<string>? createRouteKey = null;
        Func<IReadOnlySet<string>, UpstreamCredential?>? authenticationFailoverResolver = null;
        string? oauthAccountId = null;
        CodexReplayAccountBinding? codexAccountBinding = null;
        try
        {
            if (provider.Kind == ProviderKind.CodexOAuth)
            {
                var clientToken = CodexClientToken.GetAuthenticated(context);
                codexAccountBinding = internalRoute?.AccountBinding;
                if (internalRoute is null && await codexAccountResolver.ResolveBoundAccountAsync(
                        provider, clientToken, context.RequestAborted).ConfigureAwait(false) is { } account)
                    codexAccountBinding = CodexReplayAccountBinding.FromAccount(account);
                oauthAccountId = codexAccountBinding?.AccountId;
                if (oauthAccountId is not null) Diagnostics.DiagnosticSession.Current?.Set("auth.upstream_account.sha256", Diagnostics.DiagnosticSession.Fingerprint(oauthAccountId));
                if (oauthAccountId is null)
                {
                    await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "The Codex OAuth account is not configured.", "oauth_account_missing").ConfigureAwait(false);
                    return;
                }
            }
            else if (provider.Kind == ProviderKind.AntigravityOAuth)
            {
                // The Antigravity account is resolved by its adapter. The stable
                // provider ID still partitions stored replay history correctly.
                oauthAccountId = provider.Id;
            }
            else if (provider.Kind == ProviderKind.AcpAgent)
            {
                oauthAccountId = provider.Id;
            }
            else if (provider.Kind == ProviderKind.WorkBuddyOAuth)
            {
                // The WorkBuddy account is resolved by its adapter. The stable
                // provider ID still partitions stored replay history correctly.
                oauthAccountId = provider.Id;
            }
            else
            {
                var credentialReplayStores = context.RequestServices.GetRequiredService<ResponsesReplayStores>();
                var historyStore = portableContextEnabled ? credentialReplayStores.Portable : credentialReplayStores.DirectLegacy;
                var callerPartition = ResponsesReplayStores.GetAuthenticatedPartition(context);
                var managed = runtime.TryGetProviderCredentialStrategy(provider.Id, out var strategy) &&
                    strategy != ProviderCredentialStrategy.LegacySingle;
                var requiredCredentialId = historyStore.GetRequiredProviderCredentialId(rawJson, callerPartition, provider.Id, managed);
                var selector = context.RequestServices.GetRequiredService<ProviderCredentialSelector>();
                var resolvedCredential = selector.ResolveForExecution(
                    provider,
                    requiredCredentialId,
                    onFailover: alternative =>
                    {
                        providerCredentialId = alternative.CredentialId;
                        routeKey = createRouteKey?.Invoke() ?? routeKey;
                    });
                credentialSelection = resolvedCredential.Selection;
                apiKey = resolvedCredential.ApiKey;
                providerCredentialId = resolvedCredential.CredentialId;
                providerCredentialRevision = credentialSelection.CredentialRevision;
                authenticationFailoverResolver = resolvedCredential.AuthenticationFailoverResolver;
            }
        }
        catch (ProtocolAdapterException exception)
        {
            rejectedByProviderAdmission = true;
            Diagnostics.DiagnosticSession.Current?.CaptureReplayRejected(rawJson, exception);
            await WriteErrorAsync(context, exception.Code == "native_credential_unavailable"
                    ? StatusCodes.Status409Conflict : Diagnostics.DiagnosticSession.ProtocolAdapterStatus(exception), exception.Message,
                exception.Code, exception.Parameter).ConfigureAwait(false);
            return;
        }
        catch (ProviderCredentialDispatchException exception)
        {
            rejectedByProviderAdmission = true;
            var isNativeContinuation = exception.Code == "native_credential_unavailable";
            await WriteErrorAsync(context,
                isNativeContinuation ? StatusCodes.Status409Conflict : StatusCodes.Status503ServiceUnavailable,
                isNativeContinuation
                    ? "The original API Key for this Responses conversation is unavailable. Restore it or start a new conversation."
                    : "No enabled API Key is available for this provider.", exception.Code,
                isNativeContinuation ? "previous_response_id" : null).ConfigureAwait(false);
            return;
        }
        catch (Exception exception) when (exception is KeyNotFoundException or CryptographicException or FormatException)
        {
            await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable,
                "The provider credential is not configured or could not be decrypted.", "provider_credential_missing").ConfigureAwait(false);
            return;
        }
        catch (InvalidOperationException exception)
        {
            usageCapture.TransportFailureCode = StatusCodes.Status500InternalServerError;
            logger.LogError(exception, "Responses provider credential selection failed unexpectedly request={RequestId}", requestId);
            await WriteErrorAsync(context, StatusCodes.Status500InternalServerError,
                "The gateway could not complete the request.", "gateway_internal_error").ConfigureAwait(false);
            return;
        }

        var upstreamProtocol = routeResolution.EffectiveProtocol!.Value;
        var upstreamModelId = routeResolution.UpstreamModelId!;
        if (statistics)
        {
            // The native allowlist (including the two native helper routes above)
            // must never dispatch to an adapter, even if that catalog changes.
            if (provider.Kind != ProviderKind.CodexOAuth || codexAccountBinding is null || oauthAccountId is null)
            {
                await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable,
                    "The native Codex route is unavailable.", "internal_model_route_unavailable").ConfigureAwait(false);
                return;
            }

            using var gateLease = await ProviderAdmissionGate.AcquireOrRejectOpenAiAsync(context, provider,
                context.RequestServices.GetRequiredService<TestConcurrencyGate>()).ConfigureAwait(false);
            if (gateLease is null)
            {
                rejectedByProviderAdmission = true;
                return;
            }

            var clientVersions = context.Request.Headers["Version"];
            codexExecutionCapture = new CodexExecutionCapture
            {
                PreserveNativeWirePayload = true,
                HasAuthenticatedAutoReviewRoute = isAutoReviewRequest && internalRoute is not null && authenticatedCodex is not null,
                NativeClientVersion = clientVersions.Count == 1 ? CodexClientVersion.Normalize(clientVersions[0]) : null,
                RequestBodyLimitBytes = routedBodyLimit,
                ReplayAccountBinding = codexAccountBinding
            };
            directExecutionStarted = Stopwatch.GetTimestamp();
            // Except for translating a gateway catalog alias, send the original
            // JSON, including any native continuation or compaction fields.
            var nativeJson = string.Equals(modelId, upstreamModelId, StringComparison.Ordinal)
                ? rawJson
                : ReplaceModelId(rawJson, upstreamModelId);
            await ForwardCodexStatisticsAsync(context, provider, oauthAccountId, nativeJson, requestWasStreaming,
                codexResponsesExecutor, usageCapture, codexExecutionCapture, logger).ConfigureAwait(false);
            return;
        }

        var isFirstParty = provider.Kind == ProviderKind.CodexOAuth;
        var supportsNativeContinuation = isFirstParty ||
            (provider.Kind != ProviderKind.AntigravityOAuth && provider.Kind != ProviderKind.WorkBuddyOAuth && upstreamProtocol == UpstreamProtocol.Responses &&
             provider.Kind != ProviderKind.SenseNovaResponsesApiKey && !CommandCodeProviderIdentity.IsCommandCode(provider));
        // A remote compaction turn needs the Gateway's own synthetic item, so it
        // is prepared against a summarizer request and its answer is rewritten.
        var isCompactionTurn = (portableContextEnabled || provider.Kind != ProviderKind.CodexOAuth) && CodexCompaction.IsCompactionTurn(rawJson);
        if (provider.Kind == ProviderKind.AcpAgent && isCompactionTurn)
        {
            await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity,
                "Remote compaction is unavailable in the ACP text profile.", "acp_compaction_unsupported").ConfigureAwait(false);
            return;
        }
        // A provider/model record ID can survive endpoint or protocol edits.
        // Include the effective upstream identity so a response ID from the
        // old route is replayed instead of being sent to a different endpoint.
        // Hash the descriptor because a configured BaseUrl may contain query
        // parameters that should not be retained verbatim in the cache key.
        Diagnostics.DiagnosticSession.Current?.Route(provider, providerModel, upstreamModelId, upstreamProtocol.ToString());
        createRouteKey = () => ResponsesReplayStores.CreateRouteKey(provider, providerModel, upstreamModelId, upstreamProtocol,
            oauthAccountId, codexAccountBinding, providerCredentialId);
        routeKey = createRouteKey();
        var replayStores = context.RequestServices.GetRequiredService<ResponsesReplayStores>();
        var replayStore = portableContextEnabled ? replayStores.Portable : replayStores.DirectLegacy;
        PreparedResponsesContext? portableRequest = null;
        string? priorCompactionEnvelope = null;
        Action<string>? observeCheckpoint = isCompactionTurn ? value => priorCompactionEnvelope = value : null;
        string preparedJson;
        var conversationPartition = ResponsesReplayStores.GetAuthenticatedPartition(context);
        try
        {
            if (portableContextEnabled)
            {
                portableRequest = replayStore.PreparePortableRequest(
                    rawJson,
                    routeKey,
                    conversationPartition,
                    includeNativeToolReasoning: isFirstParty, preserveNativeIfSameRoute: supportsNativeContinuation,
                    allowNativeOnlyItems: isFirstParty,
                    observeCheckpoint: observeCheckpoint);
                preparedJson = portableRequest.UpstreamRequestJson;
            }
            else
            {
                preparedJson = replayStore.PrepareRequest(
                    rawJson,
                    routeKey,
                    statelessUpstream: isCompactionTurn || provider.Kind == ProviderKind.SenseNovaResponsesApiKey ||
                        (upstreamProtocol == UpstreamProtocol.Responses && CommandCodeProviderIdentity.IsCommandCode(provider)) ||
                        upstreamProtocol == UpstreamProtocol.AnthropicMessages ||
                        (provider.Kind != ProviderKind.CodexOAuth && upstreamProtocol is UpstreamProtocol.ChatCompletions or UpstreamProtocol.GoogleGemini),
                    conversationPartition,
                    preserveNativeCompaction: provider.Kind == ProviderKind.CodexOAuth,
                    preserveNativeAgentMessages: provider.Kind == ProviderKind.CodexOAuth,
                    observeCheckpoint: observeCheckpoint);
            }

            if (codexClientRequest && provider.Kind == ProviderKind.OpenAiCompatibleApiKey &&
                upstreamProtocol == UpstreamProtocol.Responses &&
                Compatibility.AlibabaTokenPlanResponsesRequestPolicy.Matches(provider.BaseUrl))
            {
                preparedJson = Compatibility.AlibabaTokenPlanResponsesRequestPolicy.Normalize(preparedJson);
            }

            if (isCompactionTurn && portableRequest?.PortabilityBlocker is { } blocker)
                throw blocker.ToException();
        }
        catch (ProtocolAdapterException exception)
        {
            rejectedByToolOutputValidation = exception.Code == Compatibility.AlibabaTokenPlanResponsesRequestPolicy.InvalidCallIdCode;
            ResponsesReplayDiagnostics.LogRejected(logger, rawJson, exception, requestId,
                provider.Kind == ProviderKind.CodexOAuth, portableContextEnabled, routeKey);
            Diagnostics.DiagnosticSession.Current?.CaptureReplayRejected(rawJson, exception);
            await WriteErrorAsync(context, Diagnostics.DiagnosticSession.ProtocolAdapterStatus(exception),
                exception.Message, exception.Code, exception.Parameter).ConfigureAwait(false);
            return;
        }

        var preparedJsonBytes = ResponsesRequestBodyBudget.GetUtf8ByteCount(preparedJson);
        if (preparedJsonBytes > routedBodyLimit)
        {
            await RejectRequestBodyTooLargeAsync(context,
                ResponsesRequestBodyBudget.CreateSerializedBodyTooLargeException(preparedJsonBytes, routedBodyLimit),
                "replay_prepare").ConfigureAwait(false);
            return;
        }

        if (portableRequest?.NativeAgentMessageCount is > 0)
            Diagnostics.DiagnosticSession.Current?.Set(
                "replay.native_agent_message_count",
                portableRequest.NativeAgentMessageCount);
        var canEnforceExplicitOutputBudget = provider.Kind != ProviderKind.CodexOAuth;
        var diagnosticSession = Diagnostics.DiagnosticSession.Current;
        ResponsesContextBudgetAssessment? contextBudget = null;
        // Replay can add media from previous_response_id even when the new turn is text-only.
        // Inspect the prepared upstream input after validating history and credentials.
        using (var preparedDocument = JsonDocument.Parse(preparedJson))
        {
            var preparedRoot = preparedDocument.RootElement;
            diagnosticSession?.CaptureRequest(preparedRoot, "replay_prepared", checked((int)preparedJsonBytes));
            if (ContainsResponsesImageInput(preparedRoot) &&
                providerModel.Capabilities.GetState(Capability.Vision) == CapabilityState.Unsupported)
            {
                await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity,
                    "The mapped provider model does not support this request's required capabilities: Vision.",
                    "provider_model_capability_mismatch").ConfigureAwait(false);
                return;
            }
            if (ContainsResponsesVideoInput(preparedRoot) &&
                providerModel.Capabilities.GetState(Capability.Video) == CapabilityState.Unsupported)
            {
                await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity,
                    "The mapped provider model does not support this request's required capabilities: Video.",
                    "provider_model_capability_mismatch").ConfigureAwait(false);
                return;
            }

            if (!isCompactionTurn)
            {
                contextBudget = ResponsesContextBudgetAssessment.Assess(preparedRoot, preparedJsonBytes,
                    providerModel.ContextWindowTokens, canEnforceExplicitOutputBudget, observeInputBytes: diagnosticSession is not null);
            }
        }

        void SnapshotRejected(string code, string? parameter)
        {
            logger.LogWarning("Responses snapshot omitted request={RequestId} stage=store code={Code} parameter={Parameter} route={Route}",
                requestId, code, parameter, routeKey);
            Diagnostics.DiagnosticSession.Current?.Set("replay.snapshot_rejected_code", code);
            Diagnostics.DiagnosticSession.Current?.Set("replay.snapshot_rejected_parameter", parameter);
        }
        bool StorePortableReplay(string payload, bool streaming) => replayStore.TryStorePortableCompleted(
            portableRequest!, payload, streaming, routeKey, conversationPartition,
            captureNativeToolReasoning: isFirstParty, onRejected: SnapshotRejected,
            isSyntheticCheckpoint: isCompactionTurn, disablesNativeContinuation: isCompactionTurn,
            providerId: provider.Id, providerCredentialId: providerCredentialId);
        usageCapture.StoreCompletedReplay = (payload, streaming) => portableRequest is not null
            ? StorePortableReplay(payload, streaming)
            : replayStore.TryStoreCompleted(rawJson, payload, streaming, routeKey, conversationPartition,
                allowNativeOnlyItems: provider.Kind == ProviderKind.CodexOAuth,
                providerId: provider.Id, providerCredentialId: providerCredentialId);
        if (isThreadTitleRequest || (provider.Kind == ProviderKind.AcpAgent && !AcpApiAdapter.ShouldStore(rawJson)))
        {
            // A title helper call is an isolated Codex task, not a conversation turn.
            usageCapture.StoreCompletedReplay = null;
            Diagnostics.DiagnosticSession.Current?.Set("gateway.session_title_replay_storage", "skipped");
        }
        // A compaction response must be stored only after the summarizer reply is
        // rewritten to the Gateway checkpoint, never as ordinary conversation output.
        if (isCompactionTurn)
        {
            usageCapture.StoreCompletedReplay = null;
            usageCapture.RequireFullResponsePayload = true;
        }
        
        if (provider.Kind == ProviderKind.CodexOAuth)
        {
            codexExecutionCapture = new CodexExecutionCapture
            {
                RequestBodyLimitBytes = routedBodyLimit,
                ReplayAccountBinding = codexAccountBinding,
                HasAuthenticatedAutoReviewRoute = isAutoReviewRequest && internalRoute is not null && authenticatedCodex is not null,
                IsAutoReviewRequest = isAutoReviewRequest && internalRoute is not null
            };
            if (requestWasStreaming)
            {
                usageCapture.Delivery = new ResponsesDeliveryTracker(streaming: true);
                context.Response.Body = new ObservedResponsesWriteStream(context.Response.Body, usageCapture.Delivery);
            }
        }
        else if (provider.Kind == ProviderKind.AntigravityOAuth)
        {
            antigravityExecutionCapture = new AntigravityExecutionCapture();
            if (requestWasStreaming)
            {
                usageCapture.Delivery = new ResponsesDeliveryTracker(streaming: true);
                context.Response.Body = new ObservedResponsesWriteStream(context.Response.Body, usageCapture.Delivery);
            }
        }

        var compactionHistory = portableRequest?.PortableRequestJson ?? preparedJson;
        var compactionUpstreamStreaming = requestWasStreaming;
        string? compactionJson = null;
        if (isCompactionTurn)
        {
            var codexPortableCompaction = portableContextEnabled && provider.Kind == ProviderKind.CodexOAuth;
            compactionJson = CodexCompaction.PrepareUpstreamRequest(
                ReplaceModelId(preparedJson, upstreamModelId), forceStreaming: codexPortableCompaction);
            // The summarizer answer is collected in full so it can be rewritten
            // as the single compaction item Codex requires.
            compactionUpstreamStreaming = provider.Kind == ProviderKind.CodexOAuth
                ? requestWasStreaming || codexPortableCompaction
                : false;
        }

        contextBudget ??= ResponsesContextBudgetAssessment.Assess(
            compactionJson!,
            providerModel.ContextWindowTokens,
            enforceExplicitOutputBudget: canEnforceExplicitOutputBudget);
        ResponsesContextBudgetDiagnostics.RecordDirect(contextBudget, canEnforceExplicitOutputBudget);
        if (contextBudget.IsProvablyOverBudget)
        {
            await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity,
                "max_output_tokens must leave room for input within the mapped model's advertised context window.",
                ResponsesContextBudgetAssessment.OverBudgetCode, "max_output_tokens").ConfigureAwait(false);
            return;
        }

        UpstreamTimeoutScope providerTimeout = default;
        compactionCoordinator = new ResponsesCompactionCoordinator(
            context,
            modelId,
            requestWasStreaming,
            compactionHistory,
            priorCompactionEnvelope,
            (payload, streaming) =>
            {
                if (isThreadTitleRequest)
                {
                    return;
                }

                if (portableRequest is not null)
                {
                    _ = StorePortableReplay(payload, streaming);
                }
                else
                {
                    _ = replayStore.TryStoreCompleted(
                        rawJson,
                        payload,
                        streaming,
                        routeKey,
                        conversationPartition,
                        disablesNativeContinuation: true,
                        providerId: provider.Id,
                        providerCredentialId: providerCredentialId);
                }
            });

        async Task HandleRecoverableFailureAsync(
            int statusCode,
            string compactionReason,
            string errorCode,
            string errorMessage,
            bool requireActiveClient = false)
        {
            usageCapture.TransportFailureCode = statusCode;
            if (await compactionCoordinator.TryDeliverLocalAsync(statusCode, compactionReason).ConfigureAwait(false))
            {
                return;
            }

            compactionCoordinator.RestoreResponseBuffers();
            if (!context.Response.HasStarted &&
                (!requireActiveClient || !context.RequestAborted.IsCancellationRequested) &&
                usageCapture.Delivery?.Completed != true)
            {
                await WriteErrorAsync(context, statusCode, errorMessage, errorCode).ConfigureAwait(false);
            }
        }
        try
        {
            using var gateLease = await ProviderAdmissionGate.AcquireOrRejectOpenAiAsync(context, provider,
                context.RequestServices.GetRequiredService<TestConcurrencyGate>()).ConfigureAwait(false);
            if (gateLease is null)
            {
                rejectedByProviderAdmission = true;
                return;
            }

            if (isCompactionTurn)
            {
                compactionCoordinator.BeginCapture();
            }

            directExecutionStarted = Stopwatch.GetTimestamp();
            providerTimeout = UpstreamRequestTimeoutPolicy.BeginScope(
                provider, context.RequestAborted, isCompactionTurn, recordDiagnostic: true);
            var upstreamCancellationToken = providerTimeout.Token;

            if (provider.Kind == ProviderKind.CodexOAuth)
            {
                var downstreamSessionId = ExtractDownstreamSessionId(context, rawJson);
                await ForwardCodexAsync(context, provider, oauthAccountId!,
                    compactionJson ?? ReplaceModelId(preparedJson, upstreamModelId), compactionUpstreamStreaming,
                    codexResponsesExecutor, upstreamCancellationToken, usageCapture, providerModel.UseFastMode,
                    codexExecutionCapture, downstreamSessionId).ConfigureAwait(false);
            }
            else if (provider.Kind == ProviderKind.AntigravityOAuth)
            {
                var adapted = await antigravityResponsesAdapter.ExecuteAsync(
                    context,
                    provider,
                    compactionJson ?? preparedJson,
                    modelId,
                    providerModel.ModelId,
                    compactionUpstreamStreaming,
                    upstreamCancellationToken, antigravityExecutionCapture).ConfigureAwait(false);
                usageCapture.Tokens = adapted.Tokens;
                usageCapture.OAuthAccountScopeKey = adapted.OAuthAccountScopeKey;
                usageCapture.TimeToFirstMeaningfulOutputMilliseconds = adapted.TimeToFirstMeaningfulOutputMilliseconds;
                usageCapture.ResponsePayload = adapted.Body;
                usageCapture.ResponseStreaming = compactionUpstreamStreaming;
            }
            else if (provider.Kind == ProviderKind.AcpAgent)
            {
                acpExecutionCapture = new();
                var adapted = await context.RequestServices.GetRequiredService<AcpApiAdapter>().ExecuteAsync(
                    context, provider, preparedJson, modelId, upstreamModelId, requestWasStreaming, responses: true, upstreamCancellationToken, acpExecutionCapture);
                usageCapture.TransportFailureCode = adapted.IsSuccessStatusCode ? null : adapted.StatusCode;
                usageCapture.Tokens = adapted.Tokens;
                usageCapture.TimeToFirstMeaningfulOutputMilliseconds = adapted.TimeToFirstMeaningfulOutputMilliseconds;
                usageCapture.ResponsePayload = adapted.Body;
                usageCapture.ResponseStreaming = requestWasStreaming;
            }
            else if (provider.Kind == ProviderKind.WorkBuddyOAuth)
            {
                if (workBuddyResponsesAdapter is null)
                {
                    throw new InvalidOperationException("The WorkBuddy Responses adapter is not configured.");
                }

                var adapted = await workBuddyResponsesAdapter.ExecuteAsync(
                    context,
                    provider,
                    compactionJson ?? preparedJson,
                    modelId,
                    providerModel.ModelId,
                    compactionUpstreamStreaming,
                    upstreamCancellationToken).ConfigureAwait(false);
                if (!adapted.IsSuccessStatusCode) usageCapture.TransportFailureCode = adapted.StatusCode;
                usageCapture.FailureReason = adapted.FailureReason;
                usageCapture.Tokens = adapted.Tokens;
                usageCapture.OAuthAccountScopeKey = adapted.OAuthAccountScopeKey;
                usageCapture.TimeToFirstMeaningfulOutputMilliseconds = adapted.TimeToFirstMeaningfulOutputMilliseconds;
                usageCapture.ResponsePayload = adapted.Body;
                usageCapture.ResponseStreaming = compactionUpstreamStreaming;
            }
            else if (upstreamProtocol is UpstreamProtocol.ChatCompletions or UpstreamProtocol.GoogleGemini)
            {
                var attempts = usageCapture.AttemptCollector = new UpstreamAttemptCollector();
                var adapted = await responsesChatCompletionsAdapter.ExecuteAsync(
                    context,
                    provider,
                    // A compaction turn must hand the adapter the prepared
                    // summarizer request, not the client's original body,
                    // which still carries the compaction trigger item.
                    compactionJson ?? preparedJson,
                    modelId,
                    providerModel.ModelId,
                    apiKey,
                    compactionUpstreamStreaming,
                    upstreamCancellationToken,
                    providerCredentialId,
                    authenticationFailoverResolver,
                    attempts,
                    providerCredentialRevision,
                    upstreamProtocol).ConfigureAwait(false);
                usageCapture.Tokens = adapted.Tokens;
                usageCapture.TimeToFirstMeaningfulOutputMilliseconds = adapted.TimeToFirstMeaningfulOutputMilliseconds;
                usageCapture.ResponsePayload = adapted.Body;
                if (!adapted.IsSuccessStatusCode) usageCapture.TransportFailureCode = adapted.StatusCode;
                if (isCompactionTurn)
                {
                    usageCapture.ResponseStreaming = false;
                }
            }
            else if (upstreamProtocol == UpstreamProtocol.AnthropicMessages)
            {
                if (responsesAnthropicMessagesAdapter is null)
                {
                    rejectedByProviderAdmission = true;
                    await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable,
                        "The Anthropic Messages protocol adapter is unavailable.", "provider_adapter_unavailable").ConfigureAwait(false);
                    return;
                }
                var attempts = usageCapture.AttemptCollector = new UpstreamAttemptCollector();
                var adapted = await responsesAnthropicMessagesAdapter.ExecuteAsync(
                    context,
                    provider,
                    compactionJson ?? preparedJson,
                    modelId,
                    providerModel.ModelId,
                    apiKey,
                    compactionUpstreamStreaming,
                    upstreamCancellationToken,
                    providerCredentialId,
                    authenticationFailoverResolver,
                    attempts,
                    providerCredentialRevision).ConfigureAwait(false);
                usageCapture.Tokens = adapted.Tokens;
                usageCapture.TimeToFirstMeaningfulOutputMilliseconds = adapted.TimeToFirstMeaningfulOutputMilliseconds;
                usageCapture.ResponsePayload = adapted.Body;
                if (!adapted.IsSuccessStatusCode) usageCapture.TransportFailureCode = adapted.StatusCode;
                if (isCompactionTurn) usageCapture.ResponseStreaming = false;
            }
            else
            {
                var httpClient = httpClientFactory.CreateClient("ResponsesProxy");
                var directResponsesTlsRetryEnabled = !isCompactionTurn &&
                    !isThreadTitleRequest &&
                    upstreamProtocol == UpstreamProtocol.Responses &&
                    provider.Kind == ProviderKind.OpenAiCompatibleApiKey &&
                    !CommandCodeProviderIdentity.IsCommandCode(provider);
                usageCapture.DirectResponsesTlsRetryEnabled = directResponsesTlsRetryEnabled;
                var singleSlotResponses = upstreamProtocol == UpstreamProtocol.Responses &&
                    provider.Kind == ProviderKind.OpenAiCompatibleApiKey && provider.TestConcurrency == 1;
                await ForwardAsync(context, provider, preparedJson, compactionJson, apiKey, httpClient,
                    upstreamCancellationToken, usageCapture, upstreamModelId,
                    allowCompactionServerErrorRetry: isCompactionTurn &&
                        upstreamProtocol == UpstreamProtocol.Responses &&
                        CommandCodeProviderIdentity.IsCommandCode(provider),
                    allowCompactionRateLimitRetry: isCompactionTurn && singleSlotResponses,
                    allowDirectResponsesTlsRetry: directResponsesTlsRetryEnabled,
                    allowInferenceRateLimitRetry: !isCompactionTurn && singleSlotResponses,
                    providerCredentialId: providerCredentialId,
                    authenticationFailoverResolver: authenticationFailoverResolver,
                    providerCredentialRevision: providerCredentialRevision,
                    credentialDispatchValidator: credentialDispatchValidator).ConfigureAwait(false);
            }

            if (isCompactionTurn &&
                await compactionCoordinator.CompleteBufferedTurnAsync(
                    usageCapture,
                    (status, message, code) => WriteErrorAsync(context, status, message, code)).ConfigureAwait(false))
            {
                return;
            }

            if (!isThreadTitleRequest && (acpExecutionCapture is null or { Completed: true }) &&
                !(provider.Kind == ProviderKind.AcpAgent && !AcpApiAdapter.ShouldStore(rawJson)) && !usageCapture.ReplayStored &&
                context.Response.StatusCode is >= 200 and < 300 &&
                usageCapture.Delivery?.MissingTerminalEvent != true && usageCapture.Delivery?.Failed != true &&
                usageCapture.ResponsePayload is { } responsePayload)
            {
                if (portableRequest is not null)
                {
                    _ = StorePortableReplay(responsePayload, requestWasStreaming);
                }
                else
                {
                    _ = replayStore.TryStoreCompleted(rawJson, responsePayload, requestWasStreaming, routeKey, conversationPartition,
                        allowNativeOnlyItems: provider.Kind == ProviderKind.CodexOAuth,
                        providerId: provider.Id, providerCredentialId: providerCredentialId);
                }
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client closed the connection; there is no response to write.
        }
        catch (OperationCanceledException) when (providerTimeout.IsTimedOut)
        {
            await HandleRecoverableFailureAsync(
                StatusCodes.Status504GatewayTimeout,
                "summary_timeout",
                "upstream_timeout",
                "The upstream Responses request timed out.").ConfigureAwait(false);
        }
        catch (CodexTransportException exception)
        {
            usageCapture.FailureReason = exception.Code;
            logger.LogWarning(exception,
                "Codex Responses upstream send failed request={RequestId} attempts={Attempts} code={Code}",
                requestId, exception.SendAttempts, exception.Code);
            await HandleRecoverableFailureAsync(
                StatusCodes.Status502BadGateway,
                "summary_transport_error",
                exception.Code,
                "The upstream Responses request could not be completed.").ConfigureAwait(false);
        }
        catch (AntigravityTransportException exception)
        {
            usageCapture.FailureReason = exception.Code;
            logger.LogWarning(exception,
                "Antigravity Responses upstream send failed request={RequestId} attempts={Attempts} code={Code}",
                requestId, exception.SendAttempts, exception.Code);
            await HandleRecoverableFailureAsync(
                StatusCodes.Status502BadGateway,
                "summary_transport_error",
                exception.Code,
                "The Antigravity upstream request could not be completed.").ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning(exception, "Responses upstream transport failed request={RequestId}", requestId);
            var message = usageCapture.DirectResponsesTlsRetryEnabled &&
                ProviderTransportFailureClassifier.DescribeDirectResponsesFailure(exception) == "tls_socket_reset"
                ? "The upstream Responses connection was reset during TLS negotiation; the bounded retry did not recover."
                : "The upstream Responses request could not be completed.";
            await HandleRecoverableFailureAsync(
                StatusCodes.Status502BadGateway,
                "summary_transport_error",
                "upstream_request_failed",
                message).ConfigureAwait(false);
        }
        catch (JsonException exception) when (directExecutionStarted is not null)
        {
            usageCapture.TransportFailureCode = StatusCodes.Status502BadGateway;
            logger.LogWarning(exception, "Responses upstream returned invalid protocol data request={RequestId}", requestId);
            if (await compactionCoordinator.TryDeliverLocalAsync(502, "summary_protocol_error").ConfigureAwait(false)) return;
            compactionCoordinator.RestoreResponseBuffers();
            if (!context.Response.HasStarted && usageCapture.Delivery?.Completed != true)
            {
                await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                    "The upstream Responses request returned an invalid response.", "upstream_invalid_response").ConfigureAwait(false);
            }
        }
        catch (DecoderFallbackException exception) when (directExecutionStarted is not null)
        {
            usageCapture.TransportFailureCode = StatusCodes.Status502BadGateway;
            logger.LogWarning(exception, "Responses upstream returned invalid text request={RequestId}", requestId);
            if (await compactionCoordinator.TryDeliverLocalAsync(502, "summary_protocol_error").ConfigureAwait(false)) return;
            compactionCoordinator.RestoreResponseBuffers();
            if (!context.Response.HasStarted && usageCapture.Delivery?.Completed != true)
            {
                await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                    "The upstream Responses request returned an invalid response.", "upstream_invalid_response").ConfigureAwait(false);
            }
        }
        catch (IOException) when (compactionCoordinator.IsBuffering)
        {
            await HandleRecoverableFailureAsync(
                StatusCodes.Status502BadGateway,
                "summary_transport_error",
                "upstream_request_failed",
                "The upstream Responses request could not be completed.",
                requireActiveClient: true).ConfigureAwait(false);
        }
        catch (IOException exception) when (directExecutionStarted is not null)
        {
            usageCapture.TransportFailureCode = StatusCodes.Status502BadGateway;
            logger.LogWarning(exception, "Responses upstream stream failed request={RequestId}", requestId);
            if (await compactionCoordinator.TryDeliverLocalAsync(502, "summary_transport_error").ConfigureAwait(false)) return;
            compactionCoordinator.RestoreResponseBuffers();
            if (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested && usageCapture.Delivery?.Completed != true)
            {
                await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                    "The upstream Responses request could not be completed.", "upstream_request_failed").ConfigureAwait(false);
            }
        }
        catch (TaskCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            await HandleRecoverableFailureAsync(
                StatusCodes.Status504GatewayTimeout,
                "summary_timeout",
                "upstream_timeout",
                "The upstream Responses request timed out.").ConfigureAwait(false);
        }
        catch (UpstreamResponseTooLargeException)
        {
            upstreamResponseTooLarge = true;
            compactionCoordinator.RestoreResponseBuffers();
            if (!context.Response.HasStarted)
            {
                await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                    "The upstream provider response exceeds the 20 MiB gateway limit.", "upstream_response_too_large").ConfigureAwait(false);
            }
        }
        catch (OAuthTokenException exception)
        {
            compactionCoordinator.RestoreResponseBuffers();
            if (!context.Response.HasStarted)
            {
                await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable,
                    "The OAuth provider credential is unavailable; login may be required.", exception.Code).ConfigureAwait(false);
            }
        }
        catch (ProviderCredentialDispatchException exception)
        {
            rejectedByProviderAdmission = true;
            usageCapture.TransportFailureCode = StatusCodes.Status503ServiceUnavailable;
            compactionCoordinator.RestoreResponseBuffers();
            if (!context.Response.HasStarted)
            {
                await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable,
                    "The provider credential is no longer valid for this request.", exception.Code).ConfigureAwait(false);
            }
        }
        catch (ProtocolAdapterException exception)
        {
            var upstreamProtocolFailure = exception.Code == "invalid_upstream_response" ||
                (exception.Code is "invalid_protocol_payload" or "invalid_protocol_parameter") &&
                (usageCapture.AttemptCollector?.Attempts.Count > 0 || usageCapture.Attempts is { Count: > 0 } ||
                 codexExecutionCapture?.UpstreamRequestSent == true || antigravityExecutionCapture?.Attempts.Attempts.Count > 0);
            var status = upstreamProtocolFailure
                ? StatusCodes.Status502BadGateway
                : Diagnostics.DiagnosticSession.ProtocolAdapterStatus(exception);
            compactionCoordinator.RestoreResponseBuffers();
            if (!context.Response.HasStarted)
            {
                if (upstreamProtocolFailure) usageCapture.TransportFailureCode = status;
                await WriteErrorAsync(context, status,
                    exception.Message, exception.Code, exception.Parameter).ConfigureAwait(false);
            }
        }
        catch (AntigravityProtocolException exception)
        {
            compactionCoordinator.RestoreResponseBuffers();
            if (!context.Response.HasStarted)
            {
                var isClientError = exception.Code == "invalid_request_error";
                await WriteErrorAsync(context,
                    isClientError ? StatusCodes.Status400BadRequest : StatusCodes.Status502BadGateway,
                    exception.Message, exception.Code, exception.Parameter).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            usageCapture.TransportFailureCode = StatusCodes.Status500InternalServerError;
            usageCapture.FailureReason = "gateway_internal_error";
            logger.LogError(exception, "Responses request failed unexpectedly request={RequestId}", requestId);
            compactionCoordinator.RestoreResponseBuffers();
            if (!context.Response.HasStarted && usageCapture.Delivery?.Completed != true)
            {
                await WriteErrorAsync(context, StatusCodes.Status500InternalServerError,
                    "The gateway could not complete the request.", "gateway_internal_error").ConfigureAwait(false);
            }
        }
        finally
        {
            if (usageCapture.AttemptCollector is { } attemptCollector)
                usageCapture.Attempts = attemptCollector.Attempts;
            providerTimeout.Dispose();
            compactionCoordinator.Dispose();
        }
        }
        finally
        {
            await FinalizeDirectStreamingDeliveryAsync(
                context,
                usageCapture,
                !statisticsPassthrough && directExecutionStarted is not null && compactionCoordinator?.Delivered != true &&
                    acpExecutionCapture?.Completed != true && !rejectedByProviderAdmission && !rejectedByToolOutputValidation,
                () => ResponsesUsageSettler.SettleAsync(
                    context,
                    logger,
                    usageLedger,
                    requestId,
                    startedAt,
                    stopwatch,
                    directExecutionStarted,
                    publicModelId,
                    requestWasStreaming,
                    selectedProvider,
                    selectedProviderModel,
                    usageCapture,
                    codexExecutionCapture,
                    antigravityExecutionCapture,
                    acpExecutionCapture,
                    compactionCoordinator?.AttemptStatus,
                    compactionCoordinator?.LocalFallback ?? false,
                    compactionCoordinator?.Delivered ?? false,
                    upstreamResponseTooLarge,
                    rejectedByProviderAdmission,
                    rejectedByToolOutputValidation)).ConfigureAwait(false);
        }
    }

    internal static async Task FinalizeDirectStreamingDeliveryAsync(
        HttpContext context,
        UsageCapture capture,
        bool directDelivery,
        Func<Task> settleAsync)
    {
        var incomplete = directDelivery && capture.Delivery?.MissingTerminalEvent == true &&
            context.Response.StatusCode is >= 200 and < 300 && !context.RequestAborted.IsCancellationRequested;
        var abortAfterSettlement = incomplete && context.Response.HasStarted;
        try
        {
            if (incomplete && !abortAfterSettlement)
            {
                // No SSE bytes were committed. Return a normal protocol error rather than an empty 200.
                var status = capture.TransportFailureCode ?? StatusCodes.Status502BadGateway;
                context.Response.ContentLength = null;
                await WriteErrorAsync(context, status, "The upstream Responses stream did not complete.",
                    status == StatusCodes.Status504GatewayTimeout ? "upstream_timeout" : "upstream_stream_incomplete").ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                await settleAsync().ConfigureAwait(false);
            }
            finally
            {
                // Gateway Abort also cancels RequestAborted. Settle first so a provider failure
                // is not incorrectly recorded as a client cancellation.
                if (abortAfterSettlement && !context.RequestAborted.IsCancellationRequested)
                    context.Abort();
            }
        }
    }

    private static async Task<CodexInternalModelRoute?> ResolveInternalRouteOrWriteErrorAsync(
        HttpContext context,
        (CodexInternalRouteStatus Status, CodexInternalModelRoute? Route) resolution,
        string unavailableMessage,
        string diagnosticTag)
    {
        if (resolution.Status != CodexInternalRouteStatus.Available || resolution.Route is null)
        {
            var (statusCode, errorCode) = resolution.Status switch
            {
                CodexInternalRouteStatus.Ambiguous => (StatusCodes.Status409Conflict, "internal_model_route_ambiguous"),
                CodexInternalRouteStatus.ClientIdentityMismatch => (StatusCodes.Status403Forbidden, "oauth_account_mismatch"),
                CodexInternalRouteStatus.AccountUnavailable => (StatusCodes.Status503ServiceUnavailable, "oauth_account_unavailable"),
                _ => (StatusCodes.Status503ServiceUnavailable, "internal_model_route_unavailable")
            };
            await WriteErrorAsync(context, statusCode, unavailableMessage, errorCode).ConfigureAwait(false);
            return null;
        }

        Diagnostics.DiagnosticSession.Current?.Set(diagnosticTag, "native_oauth");
        return resolution.Route;
    }

    private static string? ExtractDownstreamSessionId(HttpContext context, string rawJson)
        => CodexSessionAffinity.Resolve(rawJson, name => context.Request.Headers[name].FirstOrDefault());

    internal static IReadOnlyDictionary<string, string>? ReadCodexForwardedHeaders(IHeaderDictionary headers)
    {
        Dictionary<string, string>? forwarded = null;
        foreach (var name in CodexRoutingHeaders.Names)
        {
            if (!headers.TryGetValue(name, out var values) || values.Count != 1 ||
                values[0] is not { } value || !CodexRoutingHeaders.IsValidValue(value))
                continue;

            (forwarded ??= new(StringComparer.OrdinalIgnoreCase)).Add(name, value);
        }
        return forwarded;
    }

    private static async Task ForwardCodexStatisticsAsync(
        HttpContext context, Provider provider, string accountId, string nativeJson, bool streaming,
        ICodexResponsesExecutor executor, UsageCapture usageCapture, CodexExecutionCapture executionCapture,
        ILogger logger)
    {
        using var timeout = UpstreamRequestTimeoutPolicy.BeginScope(provider, context.RequestAborted,
            isCompactionTurn: false, recordDiagnostic: true);
        var session = context.Request.Headers["session-id"];
        var nativeSession = session.Count == 1 && CodexRoutingHeaders.IsValidValue(session[0]) &&
                            session[0]!.Length <= 512 ? session[0] : null;
        try
        {
            await ForwardCodexAsync(context, provider, accountId, nativeJson, streaming, executor,
                timeout.Token, usageCapture, useFastMode: false, executionCapture, nativeSession).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Downstream no longer needs this response.
        }
        catch (Exception exception) when (exception is OperationCanceledException or CodexTransportException or
            HttpRequestException or IOException or OAuthTokenException or UpstreamResponseTooLargeException)
        {
            var (status, code) = exception switch
            {
                OperationCanceledException when timeout.IsTimedOut => (StatusCodes.Status504GatewayTimeout, "upstream_timeout"),
                UpstreamResponseTooLargeException => (StatusCodes.Status502BadGateway, "upstream_response_too_large"),
                OAuthTokenException oauth => (StatusCodes.Status503ServiceUnavailable, oauth.Code),
                CodexTransportException transport => (StatusCodes.Status502BadGateway, transport.Code),
                _ => (StatusCodes.Status502BadGateway, "upstream_request_failed")
            };
            usageCapture.TransportFailureCode = status;
            usageCapture.FailureReason = code;
            logger.LogWarning(exception, "Native Codex relay failed request={RequestId} code={Code}",
                context.TraceIdentifier, code);
            if (context.Response.HasStarted)
            {
                // Never append a synthetic event or retry a partially delivered inference.
                context.Abort();
                return;
            }
            context.Response.Clear();
            await WriteErrorAsync(context, status, "The gateway could not relay the native Codex response.", code)
                .ConfigureAwait(false);
        }
    }

    internal static async Task ForwardCodexAsync(
        HttpContext context,
        Provider provider,
        string accountId,
        string upstreamJson,
        bool streaming,
        ICodexResponsesExecutor executor,
        CancellationToken cancellationToken,
        UsageCapture usageCapture,
        bool useFastMode,
        CodexExecutionCapture? executionCapture = null,
        string? sessionId = null)
    {
        UpstreamResponse upstream;
        try
        {
            upstream = await executor.ExecuteAsync(provider, accountId, upstreamJson, streaming, useFastMode,
                allowTransportRetry: executionCapture?.PreserveNativeWirePayload != true, executionCapture, sessionId,
                ReadCodexForwardedHeaders(context.Request.Headers), cancellationToken).ConfigureAwait(false);
        }
        catch (OAuthTokenException exception) when (exception.Code == "oauth_account_changed")
        {
            if (executionCapture is not null) executionCapture.FailureReason = exception.Code;
            await WriteErrorAsync(context, StatusCodes.Status409Conflict,
                "The Codex OAuth account changed before the request could be sent. Retry with the current account.",
                exception.Code).ConfigureAwait(false);
            return;
        }
        await using var response = upstream;
        context.Response.StatusCode = response.StatusCode;
        foreach (var header in response.Message.Headers)
        {
            if (ShouldForwardHeader(response.Message, header.Key)) context.Response.Headers[header.Key] = header.Value.ToArray();
        }
        foreach (var header in response.Message.Content.Headers)
        {
            if (ShouldForwardHeader(response.Message, header.Key)) context.Response.Headers[header.Key] = header.Value.ToArray();
        }
        if (response.IsSuccessStatusCode)
        {
            var mediaType = response.Message.Content.Headers.ContentType?.MediaType;
            var upstreamStreaming = mediaType is null ? streaming : string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);
            await CopyResponsesBodyAsync(context, response.Message.Content, upstreamStreaming, cancellationToken, usageCapture).ConfigureAwait(false);
        }
        else
        {
            await UpstreamResponseReader.CopyToAsync(response.Content, context.Response.Body, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ForwardAsync(
        HttpContext context,
        Provider provider,
        string preparedJson,
        string? compactionJson,
        string apiKey,
        HttpClient httpClient,
        CancellationToken cancellationToken,
        UsageCapture usageCapture,
        string upstreamModelId,
        bool allowCompactionServerErrorRetry = false,
        bool allowCompactionRateLimitRetry = false,
        bool allowDirectResponsesTlsRetry = false,
        bool allowInferenceRateLimitRetry = false,
        string? providerCredentialId = null,
        Func<IReadOnlySet<string>, UpstreamCredential?>? authenticationFailoverResolver = null,
        int? providerCredentialRevision = null,
        IProviderCredentialDispatchValidator? credentialDispatchValidator = null)
    {
        string upstreamJson;
        ReadOnlyMemory<byte>? upstreamUtf8 = null;
        IReadOnlyDictionary<string, string>? providerHeaders;
        if (compactionJson is not null || UpstreamResponsesTransport.RequiresRequestNormalization(provider))
        {
            upstreamJson = UpstreamResponsesTransport.NormalizeProviderRequest(
                provider, compactionJson ?? ReplaceModelId(preparedJson, upstreamModelId), upstreamModelId);
            providerHeaders = ProviderUpstreamRequestFactory.UpstreamHeaders(
                provider, context.Request.Headers, context.TraceIdentifier, upstreamJson);
        }
        else
        {
            using var document = JsonDocument.Parse(preparedJson);
            upstreamUtf8 = OpenAiRequestJson.ReplaceModelIdUtf8(
                document.RootElement, upstreamModelId, matchModelNameIgnoringCase: true);
            upstreamJson = string.Empty;
            providerHeaders = ProviderUpstreamRequestFactory.UpstreamHeaders(provider, context.Request.Headers,
                context.TraceIdentifier, requestRoot: document.RootElement, upstreamModelId: upstreamModelId);
        }
        var attemptCollector = new UpstreamAttemptCollector();
        var execution = new UpstreamExecutionContext(
            provider.Kind,
            provider.BaseUrl,
            upstreamModelId,
            UpstreamProtocol.Responses,
            AllowRetry: true,
            attemptCollector,
            AllowCompactionServerErrorRetry: allowCompactionServerErrorRetry,
            NetworkOptions: provider.NetworkOptions,
            AllowCompactionRateLimitRetry: allowCompactionRateLimitRetry,
            AllowDirectResponsesTlsRetry: allowDirectResponsesTlsRetry,
            AllowInferenceRateLimitRetry: allowInferenceRateLimitRetry,
            ProviderCredentialId: providerCredentialId,
            AuthenticationFailoverResolver: authenticationFailoverResolver,
            ProviderId: provider.Id,
            ProviderCredentialRevision: providerCredentialRevision,
            ProviderProtocol: provider.Protocol);

        var upstreamClient = new OpenAiCompatibleUpstreamClient(httpClient, credentialDispatchValidator: credentialDispatchValidator);
        UpstreamResponse? upstreamResponse = null;
        try
        {
            upstreamResponse = await UpstreamResponsesTransport.SendWithEndpointFallbackAsync(
                upstreamClient,
                provider,
                apiKey,
                upstreamJson,
                isStreaming: true,
                providerHeaders,
                execution,
                cancellationToken,
                utf8Body: upstreamUtf8).ConfigureAwait(false);
        }
        finally
        {
            usageCapture.Attempts = attemptCollector.Attempts;
        }

        if (upstreamResponse is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status502BadGateway, "无法构造上游 Responses 请求地址。", "upstream_unreachable").ConfigureAwait(false);
            return;
        }

        using (upstreamResponse)
        {
            context.Response.StatusCode = (int)upstreamResponse.StatusCode;
            foreach (var header in upstreamResponse.Message.Headers)
            {
                if (ShouldForwardHeader(upstreamResponse.Message, header.Key))
                {
                    context.Response.Headers[header.Key] = header.Value.ToArray();
                }
            }

            foreach (var header in upstreamResponse.Content.Headers)
            {
                if (ShouldForwardHeader(upstreamResponse.Message, header.Key))
                {
                    context.Response.Headers[header.Key] = header.Value.ToArray();
                }
            }

            if (upstreamResponse.IsSuccessStatusCode)
            {
                var streaming = string.Equals(upstreamResponse.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);
                await CopyResponsesBodyAsync(context, upstreamResponse.Content, streaming, cancellationToken, usageCapture).ConfigureAwait(false);
            }
            else
            {
                await UpstreamResponseReader.CopyToAsync(upstreamResponse.Content, context.Response.Body, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Streams the response while observing delivery and retaining bytes needed for replay or compaction.</summary>
    internal static async Task CopyResponsesBodyAsync(HttpContext context, HttpContent content, bool streaming,
        CancellationToken cancellationToken, UsageCapture capture)
    {
        capture.Delivery = new ResponsesDeliveryTracker(streaming);
        capture.ResponseStreaming = streaming;
        await using var mirroredBody = new ResponsesCopyStream(context.Response.Body, capture, capture.Delivery, streaming);
        var fullyCopied = false;
        try
        {
            await UpstreamResponseReader.CopyToAsync(content, mirroredBody, cancellationToken).ConfigureAwait(false);
            if (streaming)
            {
                await mirroredBody.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            fullyCopied = true;
        }
        finally
        {
            mirroredBody.Complete(fullyCopied);
        }
    }

    private sealed class ResponsesCopyStream(Stream inner, UsageCapture capture, ResponsesDeliveryTracker delivery, bool streaming) : Stream
    {
        // UpstreamResponseReader limits the total bytes before they reach this stream.
        private MemoryStream? _mirror = !streaming || capture.RequireFullResponsePayload || capture.StoreCompletedReplay is not null
            ? new MemoryStream()
            : null;
        private string? _decodedPayload;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken)
            => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            ObserveWrite(buffer.AsSpan(offset, count));
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await inner.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            ObserveWrite(buffer.AsSpan(offset, count));
            if (streaming)
            {
                await inner.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            ObserveWrite(buffer.Span);
            if (streaming)
            {
                await inner.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public void Complete(bool fullyCopied)
        {
            if (fullyCopied)
            {
                if (!streaming) delivery.Finish(ReadPayload());
                StoreCompletedReplay();
            }

            capture.Tokens = delivery.Tokens;
            if (capture.RequireFullResponsePayload ||
                (fullyCopied && !capture.ReplayStored && capture.StoreCompletedReplay is not null))
            {
                capture.ResponsePayload = ReadPayload();
            }
        }

        private void ObserveWrite(ReadOnlySpan<byte> bytes)
        {
            _mirror?.Write(bytes);
            _decodedPayload = null;
            delivery.Append(bytes);
            StoreCompletedReplay();
        }

        private void StoreCompletedReplay()
        {
            if (!capture.ReplayStored && delivery.Completed && !delivery.Failed && capture.StoreCompletedReplay is { } store)
            {
                capture.ReplayStored = store(ReadPayload(), streaming);
                if (capture.ReplayStored && !capture.RequireFullResponsePayload)
                {
                    ReleaseMirror();
                }
            }
        }

        private string ReadPayload() => _mirror is { } mirror
            ? _decodedPayload ??= Encoding.UTF8.GetString(mirror.GetBuffer(), 0, checked((int)mirror.Length))
            : string.Empty;

        private void ReleaseMirror()
        {
            _mirror?.Dispose();
            _mirror = null;
            _decodedPayload = null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) ReleaseMirror();
            base.Dispose(disposing);
        }
    }

    internal static UsageTokens? ParseResponsesUsage(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        JsonElement usage;
        if (element.TryGetProperty("usage", out var direct) && direct.ValueKind == JsonValueKind.Object)
        {
            usage = direct;
        }
        else if (element.TryGetProperty("response", out var nested) && nested.ValueKind == JsonValueKind.Object &&
                 nested.TryGetProperty("usage", out var nestedUsage) && nestedUsage.ValueKind == JsonValueKind.Object)
        {
            usage = nestedUsage;
        }
        else
        {
            return null;
        }

        var tokens = OpenAiUsageParser.ParseUsage(usage);
        return tokens == UsageTokens.Unknown ? null : tokens;
    }

    private static bool ShouldForwardHeader(HttpResponseMessage response, string headerName)
    {
        if (HopByHopHeaders.Contains(headerName))
        {
            return false;
        }

        // RFC 9110 also allows Connection to name additional hop-by-hop
        // fields. Do not forward those extension names to the client either.
        if (response.Headers.TryGetValues("Connection", out var connectionValues))
        {
            foreach (var value in connectionValues)
            {
                foreach (var token in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    if (string.Equals(token, headerName, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    internal static string ReplaceModelId(string rawJson, string upstreamModelId)
    {
        using var document = JsonDocument.Parse(rawJson);
        return Encoding.UTF8.GetString(OpenAiRequestJson.ReplaceModelIdUtf8(
            document.RootElement, upstreamModelId, matchModelNameIgnoringCase: true).Span);
    }

    internal static bool ContainsResponsesVideoInput(JsonElement root)
        => ContainsResponsesMediaInput(root, "input_video");

    internal static bool ContainsResponsesImageInput(JsonElement root)
        => ContainsResponsesMediaInput(root, "input_image");

    private static bool ContainsResponsesMediaInput(JsonElement root, string mediaType)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("input", out var input))
        {
            return false;
        }

        bool IsMediaPart(JsonElement value)
            => value.ValueKind == JsonValueKind.Object &&
               value.TryGetProperty("type", out var type) &&
               type.ValueKind == JsonValueKind.String &&
               string.Equals(type.GetString(), mediaType, StringComparison.Ordinal);

        bool ContentContainsMedia(JsonElement content)
        {
            if (content.ValueKind == JsonValueKind.Array)
            {
                return content.EnumerateArray().Any(IsMediaPart);
            }
            return IsMediaPart(content);
        }

        if (input.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in input.EnumerateArray())
            {
                if (IsMediaPart(item) ||
                    (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("content", out var content) &&
                     ContentContainsMedia(content)) ||
                    (item.ValueKind == JsonValueKind.Object &&
                     item.TryGetProperty("type", out var itemType) && itemType.ValueKind == JsonValueKind.String &&
                     (itemType.GetString() is "function_call_output" or "custom_tool_call_output") &&
                     item.TryGetProperty("output", out var output) && ContentContainsMedia(output)))
                {
                    return true;
                }
            }
        }
        else if (input.ValueKind == JsonValueKind.Object && input.TryGetProperty("content", out var content))
        {
            return ContentContainsMedia(content);
        }

        return false;
    }

    private static IReadOnlyDictionary<string, object?> CreateRequestBodyTooLargeDetails(
        HttpRequest request,
        RequestBodyTooLargeException exception,
        bool retryAfterCompaction)
    {
        var details = new Dictionary<string, object?>
        {
            ["gateway_code"] = "request_too_large",
            ["limit_name"] = "request_body_bytes",
            ["limit_bytes"] = exception.MaxBytes,
            ["observed_bytes_lower_bound"] = exception.ObservedBytesLowerBound,
            ["failure_phase"] = exception.FailurePhase,
            ["retry_after_compaction"] = retryAfterCompaction
        };
        if (request.ContentLength is { } contentLength)
        {
            details["content_length"] = contentLength;
        }
        if (exception.IsChunked is { } isChunked)
        {
            details["chunked"] = isChunked;
        }
        if (!string.IsNullOrWhiteSpace(exception.ContentEncoding))
        {
            details["content_encoding"] = SafeReportedContentEncoding(exception.ContentEncoding);
        }

        return details;
    }

    private static void CaptureRequestBodyTooLarge(
        HttpContext context,
        RequestBodyTooLargeException exception,
        int statusCode,
        string code,
        bool retryAfterCompaction,
        string diagnosticStage)
    {
        var session = Diagnostics.DiagnosticSession.Current;
        if (session is null)
        {
            return;
        }

        session.Set("request_body.limit_bytes", exception.MaxBytes);
        session.Set("request_body.observed_bytes_lower_bound", exception.ObservedBytesLowerBound);
        session.Set("request_body.failure_phase", exception.FailurePhase);
        session.Set("request_body.content_length", context.Request.ContentLength?.ToString() ?? "not_provided");
        session.Set("request_body.transfer_encoding", exception.IsChunked == true ? "chunked" : "not_chunked");
        session.Set("request_body.content_encoding", SafeReportedContentEncoding(exception.ContentEncoding) ?? "identity");
        session.Set("request_body.gateway_code", "request_too_large");
        session.Set("request_body.retry_after_compaction", retryAfterCompaction);
        session.Set("request_body.upstream_sent", false);
        session.Fail(statusCode, code, diagnosticStage);
    }

    private static async Task RejectRequestBodyTooLargeAsync(
        HttpContext context,
        RequestBodyTooLargeException exception,
        string diagnosticStage)
    {
        context.Items[typeof(ResponsesRequestBodyBudget)] = true;
        const int statusCode = StatusCodes.Status413PayloadTooLarge;
        const string code = "request_too_large";
        const bool retryAfterCompaction = false;
        var details = CreateRequestBodyTooLargeDetails(context.Request, exception, retryAfterCompaction);
        CaptureRequestBodyTooLarge(context, exception, statusCode, code, retryAfterCompaction, diagnosticStage);
        await WriteErrorAsync(context, statusCode,
            $"The Responses request exceeds the {exception.MaxBytes / (1024 * 1024)} MiB gateway request-body limit.",
            code, details: details).ConfigureAwait(false);
    }

    private static string? SafeReportedContentEncoding(string? contentEncoding)
        => string.IsNullOrWhiteSpace(contentEncoding)
            ? null
            : contentEncoding.Trim().ToLowerInvariant() switch
            {
                "identity" or "gzip" or "zstd" => contentEncoding.Trim().ToLowerInvariant(),
                _ => "other"
            };

    private static async Task WriteErrorAsync(
        HttpContext context,
        int statusCode,
        string message,
        string code,
        string? parameter = null,
        IReadOnlyDictionary<string, object?>? details = null)
    {
        context.Response.StatusCode = statusCode;
        await Results.Json(OpenAiApiErrorResponse.Create(message, code, param: parameter, details: details), statusCode: statusCode)
            .ExecuteAsync(context)
            .ConfigureAwait(false);
    }

    /// <summary>跨异步边界的 usage 捕获容器。</summary>
    internal sealed class UsageCapture
    {
        internal ResponsesDeliveryTracker? Delivery { get; set; }
        internal Func<string, bool, bool>? StoreCompletedReplay { get; set; }
        internal bool RequireFullResponsePayload { get; set; }
        internal bool ReplayStored { get; set; }
        internal IReadOnlyList<UpstreamTransportAttempt>? Attempts { get; set; }
        internal int? TransportFailureCode { get; set; }
        internal bool? ResponseStreaming { get; set; }
        internal long? TimeToFirstMeaningfulOutputMilliseconds { get; set; }
        internal string? OAuthAccountScopeKey { get; set; }
        internal string? FailureReason { get; set; }
        internal bool DirectResponsesTlsRetryEnabled { get; set; }
        internal UpstreamAttemptCollector? AttemptCollector { get; set; }
        public UsageTokens Tokens { get; set; } = UsageTokens.Unknown;

        public string? ResponsePayload { get; set; }
    }
}

