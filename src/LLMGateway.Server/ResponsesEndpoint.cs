using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Text;
using LLMGateway.Providers;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers.Protocols;
using LLMGateway.Providers.Codex;
using LLMGateway.Server.OAuth;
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
    private const long MaxRequestBodyBytes = 20 * 1024 * 1024;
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
        CodexInternalModelRouteResolver? internalRouteResolver = null)
    {
        var stopwatch = Stopwatch.StartNew();
        var startedAt = DateTimeOffset.UtcNow;
        var requestId = context.TraceIdentifier;
        var portableContextEnabled = runtime.PortableContextEnabled;
        var sessionTitlePrefixPreference = runtime.SessionTitlePrefixEnabled;
        var publicModelId = "unknown_model";
        var requestWasStreaming = false;
        var upstreamResponseTooLarge = false;
        var logger = loggerFactory.CreateLogger("LLMGateway.Server.Responses");
        Provider? selectedProvider = null;
        ProviderModel? selectedProviderModel = null;
        // 透传的同时镜像响应文本用于提取 usage（上限内）；失败不影响转发。
        var usageCapture = new UsageCapture();
        AntigravityExecutionCapture? antigravityExecutionCapture = null;
        CodexExecutionCapture? codexExecutionCapture = null;

        try
        {
        if (await GatewayEndpointAuthentication.TryAuthenticateAsync(context, authenticator).ConfigureAwait(false))
        {
            return;
        }

        var codexClientRequest = CodexClientToken.GetAuthenticated(context) is not null;
        string rawJson;
        try
        {
            rawJson = await RequestBodyReader.ReadUtf8Async(context.Request, MaxRequestBodyBytes, context.RequestAborted).ConfigureAwait(false);
        }
        catch (RequestBodyTooLargeException exception)
        {
            var statusCode = codexClientRequest
                ? StatusCodes.Status400BadRequest
                : StatusCodes.Status413PayloadTooLarge;
            var code = codexClientRequest ? "context_length_exceeded" : "request_too_large";
            var details = CreateRequestBodyTooLargeDetails(context.Request, exception, codexClientRequest);
            CaptureRequestBodyTooLarge(context, exception, statusCode, code, codexClientRequest);
            var message = codexClientRequest
                ? "The Responses request exceeds the gateway request-body limit. Compact the conversation and retry."
                : "Request body exceeds the 20 MiB gateway limit.";
            await WriteErrorAsync(context, statusCode, message, code, details: details).ConfigureAwait(false);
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
        var markThreadTitle = false;
        var isThreadTitleRequest = false;
        var titleMetadataSource = CodexThreadTitleMarker.MetadataSource.None;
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
            publicModelId = modelId;
            requestWasStreaming = document.RootElement.TryGetProperty("stream", out var streamElement) &&
                                  streamElement.ValueKind == JsonValueKind.True;
            var threadTitleRequestResult = CodexThreadTitleMarker.ClassifyThreadTitleRequest(
                rawJson,
                context.Request.Headers["x-codex-turn-metadata"].FirstOrDefault(),
                out titleMetadataSource);
            isThreadTitleRequest = threadTitleRequestResult == CodexThreadTitleMarker.MarkResult.Marked;
            var isCompactionRequest = CodexCompaction.IsCompactionTurn(rawJson);
            markThreadTitle = portableContextEnabled &&
                              sessionTitlePrefixPreference &&
                              !isCompactionRequest &&
                              isThreadTitleRequest;
            Diagnostics.DiagnosticSession.Current?.Set(
                "gateway.session_title_request_detected",
                isThreadTitleRequest);
            if (isThreadTitleRequest || threadTitleRequestResult == CodexThreadTitleMarker.MarkResult.MetadataConflict ||
                CodexInternalModels.IsThreadTitleModel(modelId) ||
                (document.RootElement.TryGetProperty("text", out var titleText) &&
                 titleText.TryGetProperty("format", out var titleFormat) &&
                 titleFormat.TryGetProperty("schema", out var titleSchema) &&
                 titleSchema.TryGetProperty("properties", out var titleProperties) &&
                 titleProperties.TryGetProperty("title", out _) && titleProperties.TryGetProperty("description", out _)))
            {
                var gate = !portableContextEnabled ? "disabled_portable_context"
                    : !sessionTitlePrefixPreference ? "disabled_prefix_setting"
                    : isCompactionRequest ? "compaction_turn"
                    : "enabled";
                var initialResult = threadTitleRequestResult == CodexThreadTitleMarker.MarkResult.MetadataConflict
                    ? CodexThreadTitleMarker.DiagnosticResultCode(threadTitleRequestResult)
                    : !isThreadTitleRequest ? "not_title_request" : gate == "enabled" ? "pending" : gate;
                Diagnostics.DiagnosticSession.Current?.RecordThreadTitle(
                    MetadataSourceCode(titleMetadataSource), gate, initialResult);
                var bodyMetadata = document.RootElement.TryGetProperty("client_metadata", out var clientMetadata) &&
                    clientMetadata.ValueKind == JsonValueKind.Object &&
                    clientMetadata.TryGetProperty("x-codex-turn-metadata", out var encodedMetadata) &&
                    encodedMetadata.ValueKind == JsonValueKind.String ? encodedMetadata.GetString() : null;
                Diagnostics.DiagnosticSession.Current?.Set("gateway.session_title_body_metadata", DescribeTitleMetadata(bodyMetadata));
                Diagnostics.DiagnosticSession.Current?.Set("gateway.session_title_header_metadata", DescribeTitleMetadata(context.Request.Headers["x-codex-turn-metadata"].FirstOrDefault()));

            }
            if (threadTitleRequestResult == CodexThreadTitleMarker.MarkResult.MetadataConflict)
            {
                Diagnostics.DiagnosticSession.Current?.Set(
                    "gateway.session_title_mark_result",
                    CodexThreadTitleMarker.DiagnosticResultCode(threadTitleRequestResult));
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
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

        ExposedModel? exposedModel = catalog.FindEnabledByPublicModelId(modelId);
        CodexInternalModelRoute? internalRoute = null;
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
            var resolution = await routeResolver.ResolveThreadTitleAsync(
                catalog,
                modelId,
                CodexClientToken.GetAuthenticated(context),
                context.RequestAborted).ConfigureAwait(false);
            if (resolution.Status != CodexInternalRouteStatus.Available || resolution.Route is null)
            {
                Diagnostics.DiagnosticSession.Current?.SetThreadTitleResult("native_route_unavailable");
                var (statusCode, errorCode) = resolution.Status switch
                {
                    CodexInternalRouteStatus.Ambiguous => (StatusCodes.Status409Conflict, "internal_model_route_ambiguous"),
                    CodexInternalRouteStatus.ClientIdentityMismatch => (StatusCodes.Status403Forbidden, "oauth_account_mismatch"),
                    CodexInternalRouteStatus.AccountUnavailable => (StatusCodes.Status503ServiceUnavailable, "oauth_account_unavailable"),
                    _ => (StatusCodes.Status503ServiceUnavailable, "internal_model_route_unavailable")
                };
                await WriteErrorAsync(context, statusCode,
                    "The Codex automatic title route is unavailable.", errorCode).ConfigureAwait(false);
                return;
            }

            internalRoute = resolution.Route;
            exposedModel = resolution.Route.ExposedModel;
            Diagnostics.DiagnosticSession.Current?.Set("gateway.session_title_route", "native_oauth");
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

        Stream? titleOriginalResponseBody = null;
        MemoryStream? titleResponseBuffer = null;

        if (exposedModel.IsRace)
        {
            if (markThreadTitle)
            {
                titleOriginalResponseBody = context.Response.Body;
                titleResponseBuffer = new MemoryStream();
                context.Response.Body = titleResponseBuffer;
            }

            try
            {
                await context.RequestServices.GetRequiredService<RaceResponsesRelay>()
                    .ForwardAsync(context, exposedModel, rawJson, portableContextEnabled,
                        storeCompletedReplay: !isThreadTitleRequest).ConfigureAwait(false);
                if (titleResponseBuffer is not null && titleOriginalResponseBody is not null)
                {
                    await TryWriteMarkedThreadTitleAsync(context, titleOriginalResponseBody, titleResponseBuffer).ConfigureAwait(false);
                }
            }
            finally
            {
                if (titleOriginalResponseBody is not null)
                {
                    context.Response.Body = titleOriginalResponseBody;
                }

                titleResponseBuffer?.Dispose();
                titleOriginalResponseBody = null;
                titleResponseBuffer = null;
            }

            return;
        }

        if (exposedModel.DirectMapping is not { } directMapping)
        {
            await WriteErrorAsync(context, StatusCodes.Status501NotImplemented,
                "Race models are not supported by the Responses API yet; use /v1/chat/completions instead.", "responses_race_not_supported").ConfigureAwait(false);
            return;
        }

        var providerModel = internalRoute?.ProviderModel ?? catalog.FindById(directMapping.ProviderModelId);
        selectedProviderModel = providerModel;
        if (providerModel is null || !providerModel.IsEnabled)
        {
            await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "The mapped provider model is unavailable.", "provider_model_unavailable").ConfigureAwait(false);
            return;
        }

        var provider = internalRoute?.Provider ?? catalog.FindProviderById(providerModel.ProviderId);
        selectedProvider = provider;
        if (provider is null || !provider.IsEnabled)
        {
            await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "The mapped provider is unavailable.", "provider_unavailable").ConfigureAwait(false);
            return;
        }

        Diagnostics.DiagnosticSession.Current?.Route(provider, providerModel, directMapping.ResolveModelId(providerModel));
        Diagnostics.DiagnosticSession.Current?.Set("gateway.portable_context_enabled", portableContextEnabled);
        Diagnostics.DiagnosticSession.Current?.Set("gateway.session_title_prefix_enabled", sessionTitlePrefixPreference);
        string apiKey = string.Empty;
        string? oauthAccountId = null;
        try
        {
            if (provider.Kind == ProviderKind.CodexOAuth)
            {
                // A locally installed Codex client presents its own ChatGPT
                // token when its built-in provider points here, so bill the
                // account it actually authenticated with.
                var clientToken = CodexClientToken.GetAuthenticated(context);
                oauthAccountId = internalRoute?.AccountId ??
                    await codexAccountResolver.ResolveAsync(provider, clientToken, context.RequestAborted).ConfigureAwait(false);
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
            else if (provider.Kind == ProviderKind.WorkBuddyOAuth)
            {
                // The WorkBuddy account is resolved by its adapter. The stable
                // provider ID still partitions stored replay history correctly.
                oauthAccountId = provider.Id;
            }
            else
            {
                apiKey = runtime.GetProviderApiKey(provider.Id);
            }
        }
        catch (Exception exception) when (exception is KeyNotFoundException or CryptographicException or FormatException or InvalidOperationException)
        {
            await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable,
                "The provider credential is not configured or could not be decrypted.", "provider_credential_missing").ConfigureAwait(false);
            return;
        }

        var upstreamProtocol = provider.Kind switch
        {
            ProviderKind.SenseNovaLegacyApiKey => UpstreamProtocol.ChatCompletions,
            ProviderKind.SenseNovaResponsesApiKey => UpstreamProtocol.Responses,
            _ => providerModel.ProtocolOverride ?? provider.Protocol
        };
        var upstreamModelId = directMapping.ResolveModelId(providerModel);
        var preserveNativeState = provider.Kind == ProviderKind.CodexOAuth ||
            (provider.Kind != ProviderKind.AntigravityOAuth && provider.Kind != ProviderKind.WorkBuddyOAuth && upstreamProtocol == UpstreamProtocol.Responses &&
             provider.Kind != ProviderKind.SenseNovaResponsesApiKey && !CommandCodeProviderIdentity.IsCommandCode(provider));
        // A remote compaction turn needs the Gateway's own synthetic item, so it
        // is prepared against a summarizer request and its answer is rewritten.
        var isCompactionTurn = (portableContextEnabled || provider.Kind != ProviderKind.CodexOAuth) && CodexCompaction.IsCompactionTurn(rawJson);
        // A provider/model record ID can survive endpoint or protocol edits.
        // Include the effective upstream identity so a response ID from the
        // old route is replayed instead of being sent to a different endpoint.
        // Hash the descriptor because a configured BaseUrl may contain query
        // parameters that should not be retained verbatim in the cache key.
        var routeDescriptor = JsonSerializer.Serialize(new
        {
            ProviderId = provider.Id,
            ProviderKind = provider.Kind,
            ProviderModelId = providerModel.Id,
            UpstreamModelId = upstreamModelId,
            BaseUrl = provider.BaseUrl,
            Protocol = upstreamProtocol,
            OAuthAccountId = oauthAccountId
        });
        Diagnostics.DiagnosticSession.Current?.Route(provider, providerModel, upstreamModelId, upstreamProtocol.ToString());
        var routeKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(routeDescriptor)));
        var replayStores = context.RequestServices.GetRequiredService<ResponsesReplayStores>();
        var replayStore = portableContextEnabled ? replayStores.Portable : replayStores.DirectLegacy;
        PreparedResponsesContext? portableRequest = null;
        string preparedJson;
        // Partition replay history per authenticated Local API Key without
        // retaining the raw credential in memory-cache keys or logs.
        var conversationPartition = context.Request.Headers.Authorization.ToString();
        try
        {
            if (portableContextEnabled)
            {
                portableRequest = replayStore.PreparePortableRequest(
                    rawJson,
                    routeKey,
                    conversationPartition,
                    includeNativeToolReasoning: preserveNativeState, preserveNativeIfSameRoute: preserveNativeState,
                    allowNativeOnlyItems: provider.Kind == ProviderKind.CodexOAuth);
                preparedJson = portableRequest.UpstreamRequestJson;
            }
            else
            {
                preparedJson = replayStore.PrepareRequest(
                    rawJson,
                    routeKey,
                    statelessUpstream: provider.Kind == ProviderKind.SenseNovaResponsesApiKey ||
                        (upstreamProtocol == UpstreamProtocol.Responses && CommandCodeProviderIdentity.IsCommandCode(provider)) ||
                        upstreamProtocol == UpstreamProtocol.AnthropicMessages ||
                        (provider.Kind != ProviderKind.CodexOAuth && upstreamProtocol == UpstreamProtocol.ChatCompletions),
                    conversationPartition,
                    preserveNativeCompaction: provider.Kind == ProviderKind.CodexOAuth,
                    preserveNativeAgentMessages: provider.Kind == ProviderKind.CodexOAuth);
            }
        }
        catch (ProtocolAdapterException exception)
        {
            ResponsesReplayDiagnostics.LogRejected(logger, rawJson, exception, requestId,
                provider.Kind == ProviderKind.CodexOAuth, portableContextEnabled, routeKey);
            Diagnostics.DiagnosticSession.Current?.CaptureReplayRejected(rawJson, exception);
            await WriteErrorAsync(context, Diagnostics.DiagnosticSession.ProtocolAdapterStatus(exception),
                exception.Message, exception.Code, exception.Parameter).ConfigureAwait(false);
            return;
        }

        if (portableRequest?.NativeAgentMessageCount is > 0)
            Diagnostics.DiagnosticSession.Current?.Set(
                "replay.native_agent_message_count",
                portableRequest.NativeAgentMessageCount);
        Diagnostics.DiagnosticSession.Current?.CaptureRequest(preparedJson, "replay_prepared");
        // Replay can add media from previous_response_id even when the new turn is text-only.
        // Inspect the prepared upstream input after validating history and credentials.
        using (var preparedDocument = JsonDocument.Parse(preparedJson))
        {
            if (ContainsResponsesImageInput(preparedDocument.RootElement) &&
                providerModel.Capabilities.GetState(Capability.Vision) == CapabilityState.Unsupported)
            {
                await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity,
                    "The mapped provider model does not support this request's required capabilities: Vision.",
                    "provider_model_capability_mismatch").ConfigureAwait(false);
                return;
            }
            if (ContainsResponsesVideoInput(preparedDocument.RootElement) &&
                providerModel.Capabilities.GetState(Capability.Video) == CapabilityState.Unsupported)
            {
                await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity,
                    "The mapped provider model does not support this request's required capabilities: Video.",
                    "provider_model_capability_mismatch").ConfigureAwait(false);
                return;
            }
        }

        var upstreamJson = ReplaceModelId(preparedJson, upstreamModelId);
        void SnapshotRejected(string code, string? parameter)
        {
            logger.LogWarning("Responses snapshot omitted request={RequestId} stage=store code={Code} parameter={Parameter} route={Route}",
                requestId, code, parameter, routeKey);
            Diagnostics.DiagnosticSession.Current?.Set("replay.snapshot_rejected_code", code);
            Diagnostics.DiagnosticSession.Current?.Set("replay.snapshot_rejected_parameter", parameter);
        }
        bool StorePortableReplay(string payload, bool streaming) => replayStore.TryStorePortableCompleted(
            portableRequest!, payload, streaming, routeKey, conversationPartition,
            captureNativeToolReasoning: preserveNativeState, onRejected: SnapshotRejected,
            isSyntheticCheckpoint: isCompactionTurn, disablesNativeContinuation: isCompactionTurn);
        usageCapture.StoreCompletedReplay = (payload, streaming) => portableRequest is not null
            ? StorePortableReplay(payload, streaming)
            : replayStore.TryStoreCompleted(rawJson, payload, streaming, routeKey, conversationPartition,
                allowNativeOnlyItems: provider.Kind == ProviderKind.CodexOAuth);
        if (isThreadTitleRequest)
        {
            // A title helper call is an isolated Codex task, not a conversation turn.
            usageCapture.StoreCompletedReplay = null;
            Diagnostics.DiagnosticSession.Current?.Set("gateway.session_title_replay_storage", "skipped");
        }
        // A compaction response must be stored only after the summarizer reply is
        // rewritten to the Gateway checkpoint, never as ordinary conversation output.
        if (isCompactionTurn) usageCapture.StoreCompletedReplay = null;
        
        if (provider.Kind == ProviderKind.CodexOAuth)
        {
            codexExecutionCapture = new CodexExecutionCapture
            {
                AllowThreadTitleQuotaFallback = markThreadTitle && CodexThreadTitleMarker.SupportsQuotaFallback(rawJson)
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

        MemoryStream? compactionBuffer = null;
        Stream? originalResponseBody = null;
        var compactionUpstreamStreaming = requestWasStreaming;
        if (isCompactionTurn)
        {
            var codexPortableCompaction = portableContextEnabled && provider.Kind == ProviderKind.CodexOAuth;
            upstreamJson = CodexCompaction.PrepareUpstreamRequest(upstreamJson, forceStreaming: codexPortableCompaction);
            // The summarizer answer is collected in full so it can be rewritten
            // as the single compaction item Codex requires.
            compactionUpstreamStreaming = provider.Kind == ProviderKind.CodexOAuth
                ? requestWasStreaming || codexPortableCompaction
                : false;
        }

        var canEnforceExplicitOutputBudget = provider.Kind != ProviderKind.CodexOAuth;
        var contextBudget = ResponsesContextBudgetAssessment.Assess(
            upstreamJson,
            providerModel.ContextWindowTokens,
            enforceExplicitOutputBudget: canEnforceExplicitOutputBudget);
        Diagnostics.DiagnosticSession.Current?.Set("context_budget.context_window_tokens", contextBudget.ContextWindowTokens);
        Diagnostics.DiagnosticSession.Current?.Set("context_budget.input_utf8_bytes_observed", contextBudget.InputUtf8Bytes);
        Diagnostics.DiagnosticSession.Current?.Set("context_budget.prepared_request_utf8_bytes_observed", contextBudget.PreparedRequestUtf8Bytes);
        Diagnostics.DiagnosticSession.Current?.Set("context_budget.explicit_max_output_tokens", contextBudget.ExplicitMaxOutputTokens);
        Diagnostics.DiagnosticSession.Current?.Set("context_budget.output_limit_enforced", canEnforceExplicitOutputBudget);
        Diagnostics.DiagnosticSession.Current?.Set("context_budget.tokenizer_estimate", "unavailable");
        if (contextBudget.IsProvablyOverBudget)
        {
            await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity,
                "max_output_tokens must leave room for input within the mapped model's advertised context window.",
                ResponsesContextBudgetAssessment.OverBudgetCode, "max_output_tokens").ConfigureAwait(false);
            return;
        }

        if (isCompactionTurn)
        {
            originalResponseBody = context.Response.Body;
            compactionBuffer = new MemoryStream();
            context.Response.Body = compactionBuffer;
        }

        var httpClient = httpClientFactory.CreateClient("ResponsesProxy");
        CancellationTokenSource? providerTimeout = null;
        var upstreamCancellationToken = context.RequestAborted;
        if (UpstreamRequestTimeoutPolicy.ResolveSeconds(provider) is int timeoutSeconds)
        {
            providerTimeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            providerTimeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            upstreamCancellationToken = providerTimeout.Token;
        }

        var titleResponseWritten = false;
        if (markThreadTitle)
        {
            titleOriginalResponseBody = context.Response.Body;
            titleResponseBuffer = new MemoryStream();
            context.Response.Body = titleResponseBuffer;
        }

        void RestoreResponseBuffers()
        {
            // A compaction turn buffers the summarizer answer; every error path
            // has to put the real response stream back before writing anything.
            if (originalResponseBody is not null)
            {
                context.Response.Body = originalResponseBody;
                originalResponseBody = null;
            }

            // A title request may also buffer its complete response for the
            // narrow marker rewrite. Error paths must target the real client.
            if (!titleResponseWritten && titleOriginalResponseBody is not null)
            {
                context.Response.Body = titleOriginalResponseBody;
            }
        }

        try
        {
            if (provider.Kind == ProviderKind.CodexOAuth)
            {
                var downstreamSessionId = ExtractDownstreamSessionId(context, rawJson);
                await ForwardCodexAsync(context, provider, oauthAccountId!, upstreamJson, compactionUpstreamStreaming, codexResponsesExecutor, upstreamCancellationToken, usageCapture, providerModel.UseFastMode, codexExecutionCapture, downstreamSessionId).ConfigureAwait(false);
            }
            else if (provider.Kind == ProviderKind.AntigravityOAuth)
            {
                var adapted = await antigravityResponsesAdapter.ExecuteAsync(
                    context,
                    provider,
                    isCompactionTurn ? upstreamJson : preparedJson,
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
            else if (provider.Kind == ProviderKind.WorkBuddyOAuth)
            {
                if (workBuddyResponsesAdapter is null)
                {
                    throw new InvalidOperationException("The WorkBuddy Responses adapter is not configured.");
                }

                var adapted = await workBuddyResponsesAdapter.ExecuteAsync(
                    context,
                    provider,
                    isCompactionTurn ? upstreamJson : preparedJson,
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
            else if (upstreamProtocol == UpstreamProtocol.AnthropicMessages)
            {
                if (responsesAnthropicMessagesAdapter is null)
                {
                    throw new InvalidOperationException("The Anthropic Messages Responses adapter is not configured.");
                }

                var adapted = await responsesAnthropicMessagesAdapter.ExecuteAsync(
                    context,
                    provider,
                    isCompactionTurn ? upstreamJson : preparedJson,
                    modelId,
                    providerModel.ModelId,
                    apiKey,
                    compactionUpstreamStreaming,
                    upstreamCancellationToken).ConfigureAwait(false);
                usageCapture.Tokens = adapted.Tokens;
                usageCapture.ResponsePayload = adapted.Body;
                if (!adapted.IsSuccessStatusCode) usageCapture.TransportFailureCode = adapted.StatusCode;
                if (isCompactionTurn)
                {
                    usageCapture.ResponseStreaming = false;
                }
            }
            else if (upstreamProtocol == UpstreamProtocol.ChatCompletions)
            {
                var adapted = await responsesChatCompletionsAdapter.ExecuteAsync(
                    context,
                    provider,
                    // A compaction turn must hand the adapter the prepared
                    // summarizer request, not the client's original body,
                    // which still carries the compaction trigger item.
                    isCompactionTurn ? upstreamJson : preparedJson,
                    modelId,
                    providerModel.ModelId,
                    apiKey,
                    compactionUpstreamStreaming,
                    upstreamCancellationToken).ConfigureAwait(false);
                usageCapture.Tokens = adapted.Tokens;
                usageCapture.ResponsePayload = adapted.Body;
                if (!adapted.IsSuccessStatusCode) usageCapture.TransportFailureCode = adapted.StatusCode;
                if (isCompactionTurn)
                {
                    usageCapture.ResponseStreaming = false;
                }
            }
            else
            {
                await ForwardAsync(context, provider, upstreamJson, apiKey, httpClient, upstreamCancellationToken, usageCapture, upstreamModelId,
                    allowCompactionServerErrorRetry: isCompactionTurn &&
                        upstreamProtocol == UpstreamProtocol.Responses &&
                        CommandCodeProviderIdentity.IsCommandCode(provider)).ConfigureAwait(false);
            }

            if (markThreadTitle &&
                titleResponseBuffer is not null &&
                codexExecutionCapture?.AllowThreadTitleQuotaFallback == true &&
                string.Equals(codexExecutionCapture.FailureReason, "codex_quota_protection_blocked", StringComparison.Ordinal))
            {
                ApplyThreadTitleQuotaFallback(context, titleResponseBuffer, requestWasStreaming, upstreamModelId, usageCapture);
                Diagnostics.DiagnosticSession.Current?.Set("gateway.session_title_response_path", "local_quota_fallback");
            }

            if (titleResponseBuffer is not null && titleOriginalResponseBody is not null)
            {
                await TryWriteMarkedThreadTitleAsync(context, titleOriginalResponseBody, titleResponseBuffer, usageCapture).ConfigureAwait(false);
                titleResponseWritten = true;
            }

            if (isCompactionTurn && compactionBuffer is not null && originalResponseBody is not null)
            {
                // The client never sees the summarizer answer itself, only the
                // single compaction item Codex stores and replays later.
                CodexCompactionRelay.ReplayPayload? compactPayload = null;
                var compactionError = "The upstream model returned no compaction summary.";
                var compactionErrorCode = "compaction_summary_unavailable";
                CodexCompactionText.CheckpointBudgetDiagnostic? compactionBudgetDiagnostic = null;
                var upstreamPayload = usageCapture.ResponsePayload ?? Encoding.UTF8.GetString(compactionBuffer.ToArray());
                var upstreamStreaming = usageCapture.ResponseStreaming ?? false;
                var upstreamStatusCode = context.Response.StatusCode;
                var failedUpstreamBody = upstreamStatusCode is < 200 or >= 300
                    ? compactionBuffer.ToArray()
                    : null;
                if (upstreamStatusCode is >= 200 and < 300 &&
                    CodexCompaction.IsSuccessfulSummarizerResponse(upstreamPayload, upstreamStreaming))
                {
                    if (!CodexCompactionRelay.TryBuild(
                        upstreamPayload,
                        upstreamStreaming,
                        downstreamStreaming: requestWasStreaming,
                        publicModelId: modelId,
                        out compactPayload,
                        out compactionError,
                        out compactionErrorCode,
                        out compactionBudgetDiagnostic,
                        exactRecentUserMessages: CodexCompaction.ExtractRecentUserMessages(portableRequest?.PortableRequestJson ?? upstreamJson),
                        priorCheckpoints: CodexCompaction.ExtractPriorCheckpoints(portableRequest?.PortableRequestJson ?? upstreamJson)))
                    {
                        compactPayload = null;
                        CodexCompactionRelay.CaptureBudgetDiagnostic(compactionBudgetDiagnostic);
                    }
                }

                try
                {
                    compactionBuffer.Dispose();
                }
                catch (Exception)
                {
                    // Disposing a MemoryStream cannot fail; never mask the turn result.
                }

                compactionBuffer = null;
                context.Response.Body = originalResponseBody;
                originalResponseBody = null;
                if (compactPayload is null)
                {
                    if (upstreamStatusCode is < 200 or >= 300)
                    {
                        // ForwardAsync captured failed upstream bodies in the compaction
                        // buffer. Preserve the actual upstream status and error payload;
                        // turning it into a generic summary error hides useful context.
                        if (failedUpstreamBody is { Length: > 0 })
                        {
                            await context.Response.Body.WriteAsync(failedUpstreamBody, context.RequestAborted).ConfigureAwait(false);
                        }

                        return;
                    }

                    await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                        compactionError, compactionErrorCode).ConfigureAwait(false);
                    return;
                }

                usageCapture.ResponsePayload = compactPayload.ResponsePayload;
                if (requestWasStreaming)
                {
                    context.Response.ContentType = "text/event-stream";
                    context.Response.Headers.CacheControl = "no-cache";
                }
                else
                {
                    context.Response.ContentType = "application/json";
                }

                await context.Response.WriteAsync(compactPayload.ResponsePayload, context.RequestAborted).ConfigureAwait(false);
            }

            if (!isThreadTitleRequest && !usageCapture.ReplayStored &&
                context.Response.StatusCode is >= 200 and < 300 && usageCapture.ResponsePayload is { } responsePayload)
            {
                if (portableRequest is not null)
                {
                    _ = StorePortableReplay(responsePayload, requestWasStreaming);
                }
                else
                {
                    _ = replayStore.TryStoreCompleted(rawJson, responsePayload, requestWasStreaming, routeKey, conversationPartition,
                        allowNativeOnlyItems: provider.Kind == ProviderKind.CodexOAuth);
                }
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client closed the connection; there is no response to write.
        }
        catch (OperationCanceledException) when (providerTimeout?.IsCancellationRequested == true)
        {
            usageCapture.TransportFailureCode = StatusCodes.Status504GatewayTimeout;
            RestoreResponseBuffers();
            if (!context.Response.HasStarted && usageCapture.Delivery?.Completed != true)
            {
                await WriteErrorAsync(context, StatusCodes.Status504GatewayTimeout,
                    "The upstream Responses request timed out.", "upstream_timeout").ConfigureAwait(false);
            }
        }
        catch (CodexTransportException exception)
        {
            usageCapture.TransportFailureCode = StatusCodes.Status502BadGateway;
            usageCapture.FailureReason = exception.Code;
            logger.LogWarning(exception,
                "Codex Responses upstream send failed request={RequestId} attempts={Attempts} code={Code}",
                requestId, exception.SendAttempts, exception.Code);
            RestoreResponseBuffers();
            if (!context.Response.HasStarted && usageCapture.Delivery?.Completed != true)
            {
                await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                    "The upstream Responses request could not be completed.", exception.Code).ConfigureAwait(false);
            }
        }
        catch (AntigravityTransportException exception)
        {
            usageCapture.TransportFailureCode = StatusCodes.Status502BadGateway;
            usageCapture.FailureReason = exception.Code;
            logger.LogWarning(exception,
                "Antigravity Responses upstream send failed request={RequestId} attempts={Attempts} code={Code}",
                requestId, exception.SendAttempts, exception.Code);
            RestoreResponseBuffers();
            if (!context.Response.HasStarted && usageCapture.Delivery?.Completed != true)
            {
                await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                    "The Antigravity upstream request could not be completed.", exception.Code).ConfigureAwait(false);
            }
        }
        catch (HttpRequestException exception)
        {
            usageCapture.TransportFailureCode = StatusCodes.Status502BadGateway;
            logger.LogWarning(exception, "Responses upstream transport failed request={RequestId}", requestId);
            RestoreResponseBuffers();
            if (!context.Response.HasStarted && usageCapture.Delivery?.Completed != true)
            {
                await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                    "The upstream Responses request could not be completed.", "upstream_request_failed").ConfigureAwait(false);
            }
        }
        catch (TaskCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            usageCapture.TransportFailureCode = StatusCodes.Status504GatewayTimeout;
            RestoreResponseBuffers();
            if (!context.Response.HasStarted && usageCapture.Delivery?.Completed != true)
            {
                await WriteErrorAsync(context, StatusCodes.Status504GatewayTimeout,
                    "The upstream Responses request timed out.", "upstream_timeout").ConfigureAwait(false);
            }
        }
        catch (UpstreamResponseTooLargeException)
        {
            upstreamResponseTooLarge = true;
            RestoreResponseBuffers();
            if (!context.Response.HasStarted)
            {
                await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                    "The upstream provider response exceeds the 20 MiB gateway limit.", "upstream_response_too_large").ConfigureAwait(false);
            }
        }
        catch (OAuthTokenException exception)
        {
            RestoreResponseBuffers();
            if (!context.Response.HasStarted)
            {
                await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable,
                    "The OAuth provider credential is unavailable; login may be required.", exception.Code).ConfigureAwait(false);
            }
        }
        catch (ProtocolAdapterException exception)
        {
            if (Environment.GetEnvironmentVariable("LLMGATEWAY_COMPACTION_PROBE") == "1")
            {
                Console.WriteLine($"[compaction-probe] adapter rejected: code={exception.Code} param={exception.Parameter} message={exception.Message}");
            }

            RestoreResponseBuffers();
            if (!context.Response.HasStarted)
            {
                await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity,
                    exception.Message, exception.Code, exception.Parameter).ConfigureAwait(false);
            }
        }
        catch (AntigravityProtocolException exception)
        {
            RestoreResponseBuffers();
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
            usageCapture.TransportFailureCode = StatusCodes.Status502BadGateway;
            logger.LogError(exception, "Responses request failed unexpectedly request={RequestId}", requestId);
            RestoreResponseBuffers();
            if (!context.Response.HasStarted && usageCapture.Delivery?.Completed != true)
            {
                // Normalize transport/client implementation failures to the
                // gateway's upstream error contract without leaking exception text.
                await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                    "The upstream Responses request could not be completed.", "upstream_request_failed").ConfigureAwait(false);
            }
        }
        finally
        {
            providerTimeout?.Dispose();
            if (!titleResponseWritten && titleOriginalResponseBody is not null)
            {
                context.Response.Body = titleOriginalResponseBody;
            }

            titleResponseBuffer?.Dispose();
            // A failed or cancelled compaction turn must not leave the buffering
            // stream installed as the response body.
            if (originalResponseBody is not null)
            {
                context.Response.Body = originalResponseBody;
            }

            compactionBuffer?.Dispose();
        }
        }
        finally
        {
            if (context.Items.TryGetValue(typeof(RaceResponsesRelay.NativeRaceExecution), out var nativeResult)
                && nativeResult is RaceResponsesRelay.NativeRaceExecution native)
            {
                selectedProvider = native.Provider;
                selectedProviderModel = native.Model;
                usageCapture = native.Usage;
                codexExecutionCapture = native.Capture;
            }
            if (codexExecutionCapture is not null)
            {
                if (usageCapture.Tokens == UsageTokens.Unknown && codexExecutionCapture.Tokens != UsageTokens.Unknown)
                {
                    usageCapture.Tokens = codexExecutionCapture.Tokens;
                }
                usageCapture.OAuthAccountScopeKey ??= codexExecutionCapture.OAuthAccountScopeKey;
                if (codexExecutionCapture.ProtocolFailed)
                {
                    usageCapture.TransportFailureCode = StatusCodes.Status502BadGateway;
                }
                usageCapture.Attempts = codexExecutionCapture.Attempts.Attempts;
                usageCapture.FailureReason ??= codexExecutionCapture.FailureReason;
                usageCapture.TimeToFirstMeaningfulOutputMilliseconds ??=
                    codexExecutionCapture.TimeToFirstMeaningfulOutputMilliseconds;
            }
            else if (antigravityExecutionCapture is not null)
            {
                if (usageCapture.Tokens == UsageTokens.Unknown && antigravityExecutionCapture.Tokens != UsageTokens.Unknown)
                {
                    usageCapture.Tokens = antigravityExecutionCapture.Tokens;
                }
                usageCapture.OAuthAccountScopeKey ??= antigravityExecutionCapture.OAuthAccountScopeKey;
                if (antigravityExecutionCapture.ProtocolFailed)
                {
                    usageCapture.TransportFailureCode = StatusCodes.Status502BadGateway;
                }
                usageCapture.Attempts = antigravityExecutionCapture.Attempts.Attempts;
                usageCapture.FailureReason ??= antigravityExecutionCapture.FailureReason;
                usageCapture.TimeToFirstMeaningfulOutputMilliseconds ??=
                    antigravityExecutionCapture.TimeToFirstMeaningfulOutputMilliseconds;
            }

            var statusCode = upstreamResponseTooLarge
                ? StatusCodes.Status502BadGateway
                : usageCapture.Delivery is { } delivery
                ? delivery.ResolveStatus(context.Response.StatusCode, context.RequestAborted.IsCancellationRequested, usageCapture.TransportFailureCode)
                : usageCapture.TransportFailureCode is { } transportFailure
                ? transportFailure
                : context.RequestAborted.IsCancellationRequested && context.Response.StatusCode is < 400
                ? StatusCodes.Status499ClientClosedRequest
                : context.Response.StatusCode == 0 ? StatusCodes.Status500InternalServerError : context.Response.StatusCode;
            try
            {
                var cost = selectedProviderModel is null
                    ? null
                    : CostCalculator.Calculate(usageCapture.Tokens, selectedProviderModel.Pricing);
                IReadOnlyList<UsageAttempt> attempts;
                if (selectedProvider is null || selectedProviderModel is null)
                {
                    attempts = Array.Empty<UsageAttempt>();
                }
                else if (codexExecutionCapture is not null)
                {
                    attempts = CodexUsageAttemptMapper.Map(
                        selectedProvider.Id, selectedProviderModel.Id, selectedProviderModel.ModelId,
                        statusCode, statusCode == StatusCodes.Status499ClientClosedRequest, usageCapture.Tokens,
                        usageCapture.TimeToFirstMeaningfulOutputMilliseconds, stopwatch.ElapsedMilliseconds,
                        selectedProviderModel.Pricing, usageCapture.Attempts ?? [], usageCapture.FailureReason,
                        usageCapture.OAuthAccountScopeKey);
                }
                else if (antigravityExecutionCapture is not null)
                {
                    attempts = AntigravityUsageAttemptMapper.Map(
                        selectedProvider.Id, selectedProviderModel.Id, selectedProviderModel.ModelId,
                        statusCode, statusCode == StatusCodes.Status499ClientClosedRequest, usageCapture.Tokens,
                        usageCapture.TimeToFirstMeaningfulOutputMilliseconds, stopwatch.ElapsedMilliseconds,
                        selectedProviderModel.Pricing, usageCapture.Attempts ?? [], usageCapture.FailureReason,
                        usageCapture.OAuthAccountScopeKey);
                }
                else
                {
                    attempts = CodexUsageAttemptMapper.Map(
                        selectedProvider.Id,
                        selectedProviderModel.Id,
                        selectedProviderModel.ModelId,
                        statusCode,
                        statusCode == StatusCodes.Status499ClientClosedRequest,
                        usageCapture.Tokens,
                        usageCapture.TimeToFirstMeaningfulOutputMilliseconds,
                        stopwatch.ElapsedMilliseconds,
                        selectedProviderModel.Pricing,
                        usageCapture.Attempts ?? [],
                        usageCapture.FailureReason,
                        usageCapture.OAuthAccountScopeKey);
                }
                var finalStatus = statusCode == StatusCodes.Status499ClientClosedRequest
                    ? LogicalRequestStatus.Cancelled
                    : statusCode is >= 200 and < 300
                        ? LogicalRequestStatus.Succeeded
                        : selectedProvider is null
                            ? LogicalRequestStatus.Rejected
                            : LogicalRequestStatus.Failed;
                // Race responses are already accounted for by RaceExecutionService.
                // Its synthetic request shares this TraceIdentifier; writing this
                // fallback record would erase the real attempts in SQLite.
                if (!context.Items.ContainsKey(RaceExecutionService.UsageRecordedItemKey))
                {
                    Diagnostics.DiagnosticSession.Current?.CaptureUsage(attempts);
                    await usageLedger.RecordAsync(new UsageRecord(
                        requestId,
                        startedAt,
                        publicModelId,
                        requestWasStreaming,
                        statusCode,
                        stopwatch.ElapsedMilliseconds,
                        attempts,
                        finalStatus), CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception exception)
            {
                // Usage persistence must never replace the API response, but it must remain observable.
                logger.LogWarning(
                    exception,
                    "Failed to persist Responses usage for request {RequestId}, provider {ProviderId}, model {ModelId}, status {StatusCode}.",
                    requestId,
                    selectedProvider?.Id ?? "unknown",
                    selectedProviderModel?.Id ?? "unknown",
                    statusCode);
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

    private static string? ExtractDownstreamSessionId(HttpContext context, string rawJson)
        => CodexSessionAffinity.Resolve(rawJson, name => context.Request.Headers[name].FirstOrDefault());

    private static async Task TryWriteMarkedThreadTitleAsync(
        HttpContext context,
        Stream originalResponseBody,
        MemoryStream responseBuffer,
        UsageCapture? usageCapture = null)
    {
        responseBuffer.Position = 0;
        var originalPayload = await ReadBufferTextAsync(responseBuffer, context.RequestAborted).ConfigureAwait(false);
        var payload = originalPayload;
        var markerResult = CodexThreadTitleMarker.MarkResult.UpstreamNotCompleted;

        if (context.Response.StatusCode is >= 200 and < 300)
        {
            var contentType = context.Response.ContentType ?? string.Empty;
            var streamed = contentType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);
            Diagnostics.DiagnosticSession.Current?.Set("gateway.session_title_response_format", streamed ? "sse" : "json");
            markerResult = streamed
                ? CodexThreadTitleMarker.TryMarkStreamWithResult(originalPayload, out payload)
                : CodexThreadTitleMarker.TryMarkJsonWithResult(originalPayload, out payload);
            if (markerResult != CodexThreadTitleMarker.MarkResult.Marked)
            {
                payload = originalPayload;
            }
        }

        Diagnostics.DiagnosticSession.Current?.Set(
            "gateway.session_title_mark_result",
            CodexThreadTitleMarker.DiagnosticResultCode(markerResult));
        Diagnostics.DiagnosticSession.Current?.SetThreadTitleResult(
            CodexThreadTitleMarker.DiagnosticResultCode(markerResult));

        if (usageCapture is not null)
        {
            usageCapture.ResponsePayload = payload;
        }

        context.Response.Body = originalResponseBody;
        await context.Response.WriteAsync(payload, context.RequestAborted).ConfigureAwait(false);
    }

    private static void ApplyThreadTitleQuotaFallback(
        HttpContext context,
        MemoryStream responseBuffer,
        bool streaming,
        string modelId,
        UsageCapture usageCapture)
    {
        responseBuffer.SetLength(0);
        responseBuffer.Position = 0;
        var fallbackResponse = CodexThreadTitleMarker.CreateFallbackResponse(streaming, modelId);
        var bytes = Encoding.UTF8.GetBytes(fallbackResponse);
        responseBuffer.Write(bytes);
        responseBuffer.Position = 0;

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = streaming ? "text/event-stream; charset=utf-8" : "application/json; charset=utf-8";
        context.Response.ContentLength = null;
        foreach (var header in new[] { "Content-Encoding", "Content-Range", "ETag", "Content-MD5", "Retry-After", "WWW-Authenticate" })
        {
            context.Response.Headers.Remove(header);
        }
        if (streaming)
        {
            context.Response.Headers.CacheControl = "no-cache";
        }

        usageCapture.ResponsePayload = fallbackResponse;
        usageCapture.ResponseStreaming = streaming;
    }

    private static string DescribeTitleMetadata(string? metadata)
    {
        if (string.IsNullOrWhiteSpace(metadata)) return "missing";
        try
        {
            using var doc = JsonDocument.Parse(metadata);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return "invalid";
            // Record only known field states, never caller-provided strings.
            return string.Join(";", new[] { "thread_source", "turn_trigger" }.Select(key =>
                key + "=" + (!doc.RootElement.TryGetProperty(key, out var value) ? "missing" :
                    value.ValueKind != JsonValueKind.String ? "invalid" :
                    value.GetString() == "thread_title" ? "thread_title" : "other")));
        }
        catch (JsonException) { return "invalid"; }
    }

    private static string MetadataSourceCode(CodexThreadTitleMarker.MetadataSource source)
        => source switch
        {
            CodexThreadTitleMarker.MetadataSource.Body => "body",
            CodexThreadTitleMarker.MetadataSource.Header => "header",
            CodexThreadTitleMarker.MetadataSource.Both => "body_and_header",
            CodexThreadTitleMarker.MetadataSource.Conflict => "conflict",
            _ => "none"
        };

    private static async Task<string> ReadBufferTextAsync(MemoryStream buffer, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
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
        await using var response = await executor.ExecuteAsync(provider, accountId, upstreamJson, streaming, useFastMode, allowTransportRetry: true, executionCapture, sessionId, cancellationToken).ConfigureAwait(false);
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
        string upstreamJson,
        string apiKey,
        HttpClient httpClient,
        CancellationToken cancellationToken,
        UsageCapture usageCapture,
        string? upstreamModelId = null,
        bool allowCompactionServerErrorRetry = false)
    {
        if (provider.Kind == ProviderKind.SenseNovaResponsesApiKey)
        {
            upstreamJson = LLMGateway.Server.Compatibility.SenseNovaResponsesRequestNormalizer.Normalize(upstreamJson);
        }
        else if (CommandCodeProviderIdentity.IsCommandCode(provider))
        {
            upstreamJson = CommandCodeRequestPolicy.NormalizeResponsesRequest(upstreamJson, upstreamModelId);
        }
        var baseUrl = provider.BaseUrl.TrimEnd('/');
        var candidates = baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? new[] { baseUrl + "/responses" }
            : new[] { baseUrl + "/responses", baseUrl + "/v1/responses" };

        var attemptCollector = new UpstreamAttemptCollector();
        var execution = new UpstreamExecutionContext(
            provider.Kind,
            provider.BaseUrl,
            upstreamModelId,
            UpstreamProtocol.Responses,
            AllowRetry: true,
            attemptCollector,
            AllowCompactionServerErrorRetry: allowCompactionServerErrorRetry);

        var providerHeaders = ProviderUpstreamRequestFactory.UpstreamHeaders(
            provider, context.Request.Headers, context.TraceIdentifier, upstreamJson);

        var upstreamClient = new OpenAiCompatibleUpstreamClient(httpClient);
        UpstreamResponse? upstreamResponse = null;
        try
        {
            foreach (var candidate in candidates)
            {
                var request = new UpstreamRequest(
                    new Uri(candidate),
                    apiKey,
                    upstreamJson,
                    IsStreaming: true,
                    providerHeaders,
                    UpstreamAuthentication.Bearer,
                    execution);

                upstreamResponse = await upstreamClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                // Only probe the alternate base-path form for the conventional
                // route-not-found responses. An authentication, quota, or server
                // error must be returned as-is instead of being masked by a second
                // request.
                if (upstreamResponse.IsSuccessStatusCode ||
                    ((int)upstreamResponse.StatusCode is not (StatusCodes.Status404NotFound or StatusCodes.Status405MethodNotAllowed)) ||
                    candidate == candidates[^1])
                {
                    break;
                }

                upstreamResponse.Dispose();
                upstreamResponse = null;
            }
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

            // 成功响应镜像一份文本（上限内）用于提取 usage；字节仍原样写回客户端。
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

    /// <summary>写入客户端的同时镜像字节到内存（上限内），用于事后提取 usage。</summary>
    internal static async Task CopyResponsesBodyAsync(HttpContext context, HttpContent content, bool streaming,
        CancellationToken cancellationToken, UsageCapture capture)
    {
        capture.Delivery = new ResponsesDeliveryTracker(streaming);
        capture.ResponseStreaming = streaming;
        using var mirror = new MemoryStream();
        string? mirroredPayload = null;
        var mirroredPayloadLength = -1;
        string GetMirroredPayload()
        {
            var currentLength = checked((int)mirror.Length);
            if (mirroredPayload is null || mirroredPayloadLength != currentLength)
            {
                mirroredPayload = Encoding.UTF8.GetString(mirror.GetBuffer(), 0, currentLength);
                mirroredPayloadLength = currentLength;
            }

            return mirroredPayload;
        }

        void StoreCompletedReplay()
        {
            if (!capture.ReplayStored && capture.Delivery.Completed && !capture.Delivery.Failed)
                capture.ReplayStored = capture.StoreCompletedReplay?.Invoke(GetMirroredPayload(), streaming) ?? false;
        }
        await using var mirroredBody = new MirroredWriteStream(context.Response.Body, mirror, capture.Delivery, streaming, StoreCompletedReplay);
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
            if (fullyCopied) capture.Delivery.Finish(GetMirroredPayload());
            if (fullyCopied) StoreCompletedReplay();
            capture.Tokens = capture.Delivery.Tokens;
            capture.ResponsePayload = GetMirroredPayload();
        }
    }

    private sealed class MirroredWriteStream(Stream inner, MemoryStream mirror, ResponsesDeliveryTracker delivery,
        bool flushEachWrite, Action storeCompletedReplay) : Stream
    {
        private const long MaxMirrorBytes = UpstreamResponseReader.MaxResponseBodyBytes;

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
            AppendMirror(buffer, offset, count);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await inner.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            AppendMirror(buffer, offset, count);
            if (flushEachWrite)
            {
                await inner.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            var remaining = (int)Math.Min(buffer.Length, Math.Max(0, MaxMirrorBytes - mirror.Length));
            mirror.Write(buffer.Span[..remaining]);
            delivery.Append(buffer.Span);
            storeCompletedReplay();
            if (flushEachWrite)
            {
                await inner.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private void AppendMirror(byte[] buffer, int offset, int count)
        {
            if (mirror.Length >= MaxMirrorBytes)
            {
                return;
            }

            var remaining = (int)Math.Min(count, MaxMirrorBytes - mirror.Length);
            mirror.Write(buffer, offset, remaining);
            delivery.Append(buffer.AsSpan(offset, count));
            storeCompletedReplay();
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
        var root = document.RootElement.Clone();
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
            {
                if (string.Equals(property.Name, "model", StringComparison.OrdinalIgnoreCase))
                {
                    writer.WriteString("model", upstreamModelId);
                }
                else
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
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
        bool retryAfterCompaction)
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
        session.Fail(statusCode, code, "request_read");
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
        internal bool ReplayStored { get; set; }
        internal IReadOnlyList<UpstreamTransportAttempt>? Attempts { get; set; }
        internal int? TransportFailureCode { get; set; }
        internal bool? ResponseStreaming { get; set; }
        internal long? TimeToFirstMeaningfulOutputMilliseconds { get; set; }
        internal string? OAuthAccountScopeKey { get; set; }
        internal string? FailureReason { get; set; }
        public UsageTokens Tokens { get; set; } = UsageTokens.Unknown;

        public string? ResponsePayload { get; set; }
    }
}

