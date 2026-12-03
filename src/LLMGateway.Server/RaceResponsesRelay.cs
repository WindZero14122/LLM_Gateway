using System.Text;
using System.Text.Json;
using System.Net.Http.Headers;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;
using LLMGateway.Providers.Codex;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Server;

/// <summary>Adapts Responses requests and replies around the shared race-pool execution path.</summary>
public sealed class RaceResponsesRelay(GatewayCatalog catalog, RaceExecutionService raceService, ResponsesReplayStores? replayStores = null)
{
    private const int MaxBodyBytes = 20 * 1024 * 1024;
    private static readonly string[] ForwardedHeaders =
    [
        "x-opencode-client", "x-opencode-project", "x-opencode-session", "x-opencode-request",
        "x-session-affinity", "x-session-id", "x-conversation-id", "session-id", "session_id",
        .. CodexRoutingHeaders.Names
    ];

    private readonly GatewayCatalog _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    private readonly RaceExecutionService _raceService = raceService ?? throw new ArgumentNullException(nameof(raceService));
    private readonly ResponsesReplayStores _replayStores = replayStores ?? new ResponsesReplayStores();

    public async Task ForwardAsync(
        HttpContext context,
        ExposedModel pool,
        string rawResponsesJson,
        bool portableContextEnabled = false,
        bool storeCompletedReplay = true)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(rawResponsesJson);
        if (!pool.IsRace || pool.RaceConfig is null)
            throw new ArgumentException("Responses relay requires a race model.", nameof(pool));
        context.RequestAborted.ThrowIfCancellationRequested();

        if (Encoding.UTF8.GetByteCount(rawResponsesJson) > MaxBodyBytes)
        {
            await WriteErrorAsync(context, StatusCodes.Status413PayloadTooLarge,
                "Request body exceeds the 20 MiB gateway limit.", "request_too_large").ConfigureAwait(false);
            return;
        }

        var partition = ResponsesReplayStores.GetAuthenticatedPartition(context);
        var routeKey = "race:" + pool.PublicModelId;
        var replayStore = portableContextEnabled ? _replayStores.Portable : _replayStores.RaceLegacy;
        var compactionTurn = CodexCompaction.IsCompactionTurn(rawResponsesJson);
        var downstreamStreaming = IsStreaming(rawResponsesJson);
        var hasOpaqueAgentMessage = ResponsesRaceRelayPolicy.ContainsEncryptedAgentMessage(rawResponsesJson);
        // Native-only input must select its actual route before preparing replay.
        // Permission to retain native items does not make them Chat-compatible.
        if (hasOpaqueAgentMessage || _replayStores.Portable.HasNativeAgentHistory(rawResponsesJson, partition))
        {
            await RecoverEncryptedAgentMessageAsync(context, pool, rawResponsesJson,
                downstreamStreaming, ResponsesAgentMessagePortability.OpaqueMessageNotPortable("input"),
                "input", storeCompletedReplay).ConfigureAwait(false);
            return;
        }
        PreparedResponsesContext? portableRequest = null;
        string? priorCompactionEnvelope = null;
        Action<string>? observeCheckpoint = compactionTurn ? value => priorCompactionEnvelope = value : null;
        string preparedJson;
        try
        {
            if (portableContextEnabled)
            {
                portableRequest = replayStore.PreparePortableRequest(
                    rawResponsesJson,
                    routeKey,
                    partition,
                    includeNativeToolReasoning: false,
                    preserveNativeIfSameRoute: true,
                    allowNativeOnlyItems: hasOpaqueAgentMessage,
                    observeCheckpoint: observeCheckpoint);
                preparedJson = portableRequest.UpstreamRequestJson;
            }
            else
            {
                preparedJson = replayStore.PrepareRequest(
                    rawResponsesJson,
                    routeKey,
                    statelessUpstream: true,
                    conversationPartition: partition,
                    preserveNativeAgentMessages: hasOpaqueAgentMessage,
                    observeCheckpoint: observeCheckpoint);
            }
        }
        catch (ProtocolAdapterException exception)
        {
            if (exception.Code == "opaque_agent_message_not_portable")
            {
                await RecoverEncryptedAgentMessageAsync(context, pool, rawResponsesJson,
                    downstreamStreaming, exception, exception.Parameter, storeCompletedReplay).ConfigureAwait(false);
                return;
            }
            Diagnostics.DiagnosticSession.Current?.CaptureReplayRejected(rawResponsesJson, exception);
            await WriteErrorAsync(context, Diagnostics.DiagnosticSession.ProtocolAdapterStatus(exception),
                exception.Message, exception.Code, exception.Parameter).ConfigureAwait(false);
            return;
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                "Invalid Responses request body.", "invalid_request").ConfigureAwait(false);
            return;
        }

        try
        {
            var compactionEvidenceJson = portableRequest?.PortableRequestJson ?? preparedJson;
            if (compactionTurn)
                preparedJson = CodexCompaction.PrepareUpstreamRequest(preparedJson);

            if (hasOpaqueAgentMessage &&
                portableRequest is not { AllowNativeOnlyItems: true })
                throw new ProtocolAdapterException(
                    "opaque_agent_message_not_portable",
                    "Encrypted first-party agent messages require their original native route.",
                    "input",
                    "agent_message");

            var chatJson = OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(
                preparedJson, pool.PublicModelId, out var toolNames);
            // client_metadata is intentionally absent on the Chat wire. Retain its identity
            // separately for the synthetic request and every candidate transport.
            context.Items[typeof(CodexSessionAffinity)] = CodexSessionAffinity.Resolve(
                rawResponsesJson, name => context.Request.Headers[name].FirstOrDefault());
            var requirements = DetectRequirements(chatJson);
            var selection = new RaceCandidateSelector().Select(pool.RaceConfig, requirements, _catalog);
            var eligibleModels = selection.Candidates
                .Select(static candidate => candidate.ProviderModel)
                .Where(model => _catalog.FindProviderById(model.ProviderId) is { IsEnabled: true } provider &&
                    !BailianSystemOneProtocol.IsRoute(provider, model))
                .ToArray();
            var eligibleWindows = eligibleModels
                .Select(static model => model.ContextWindowTokens)
                .Where(static window => window > 0)
                .ToArray();
            var smallestWindow = eligibleWindows.Length == 0 ? (int?)null : eligibleWindows.Min();
            var largestWindow = eligibleWindows.Length == 0 ? (int?)null : eligibleWindows.Max();
            var hasCodexOAuthCandidate = eligibleModels.Any(model =>
                _catalog.FindProviderById(model.ProviderId)?.Kind == ProviderKind.CodexOAuth);
            var canEnforceOutputLimit = !hasCodexOAuthCandidate && largestWindow is > 0;
            var contextBudget = ResponsesContextBudgetAssessment.Assess(
                preparedJson, smallestWindow, enforceExplicitOutputBudget: false);
            var enforceableBudget = ResponsesContextBudgetAssessment.Assess(
                preparedJson, largestWindow, enforceExplicitOutputBudget: canEnforceOutputLimit);
            Diagnostics.DiagnosticSession.Current?.Set("context_budget.context_window_tokens", contextBudget.ContextWindowTokens);
            Diagnostics.DiagnosticSession.Current?.Set("context_budget.max_eligible_context_window_tokens", largestWindow);
            Diagnostics.DiagnosticSession.Current?.Set("context_budget.input_utf8_bytes_observed", contextBudget.InputUtf8Bytes);
            Diagnostics.DiagnosticSession.Current?.Set("context_budget.prepared_request_utf8_bytes_observed", contextBudget.PreparedRequestUtf8Bytes);
            Diagnostics.DiagnosticSession.Current?.Set("context_budget.explicit_max_output_tokens", contextBudget.ExplicitMaxOutputTokens);
            Diagnostics.DiagnosticSession.Current?.Set("context_budget.tokenizer_estimate", "unavailable");
            Diagnostics.DiagnosticSession.Current?.Set("context_budget.output_limit_enforced", canEnforceOutputLimit);
            if (hasCodexOAuthCandidate)
                Diagnostics.DiagnosticSession.Current?.Set("context_budget.output_limit_skip_reason", "codex_oauth_candidate_strips_max_output_tokens");
            else if (largestWindow is not > 0)
                Diagnostics.DiagnosticSession.Current?.Set("context_budget.output_limit_skip_reason", "eligible_context_window_unavailable");
            if (enforceableBudget.IsProvablyOverBudget)
            {
                await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity,
                    "max_output_tokens must be below the context window of every eligible race model.",
                    ResponsesContextBudgetAssessment.OverBudgetCode, "max_output_tokens").ConfigureAwait(false);
                return;
            }

            if (downstreamStreaming && !compactionTurn)
            {
                await ForwardStreamingAsync(context, pool, rawResponsesJson, chatJson, toolNames,
                    requirements, routeKey, partition, replayStore, portableRequest, storeCompletedReplay).ConfigureAwait(false);
                return;
            }

            await ForwardBufferedAsync(context, pool, rawResponsesJson,
                compactionEvidenceJson, priorCompactionEnvelope, chatJson, toolNames,
                requirements, routeKey, partition, compactionTurn, downstreamStreaming,
                replayStore, portableRequest, storeCompletedReplay).ConfigureAwait(false);
        }
        catch (ProtocolAdapterException exception)
        {
            if (exception.Code == "opaque_agent_message_not_portable")
            {
                await RecoverEncryptedAgentMessageAsync(context, pool, rawResponsesJson,
                    downstreamStreaming, exception, exception.Parameter, storeCompletedReplay).ConfigureAwait(false);
                return;
            }
            if (context.Response.HasStarted) throw;
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                exception.Message, exception.Code, exception.Parameter).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            if (context.Response.HasStarted) throw;
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                "Invalid Responses request body.", "invalid_request").ConfigureAwait(false);
        }
    }

    private async Task RecoverEncryptedAgentMessageAsync(
        HttpContext context,
        ExposedModel pool,
        string rawResponsesJson,
        bool downstreamStreaming,
        ProtocolAdapterException? rejection,
        string? parameter,
        bool storeCompletedReplay = true)
    {
        Diagnostics.DiagnosticSession.Current?.Set("replay.recovery.reason", rejection?.Code ?? "native_route_probe");
        var selections = new List<(Provider Provider, ProviderModel Model, RaceCandidate Candidate, CodexReplayAccountBinding Binding)>();
        var rejectedReasons = new List<string>();

        // Only explicit members of this pool may receive the encrypted task. A
        // matching first-party model elsewhere in the catalog is not equivalent
        // provenance and must not be silently used.
        var clientToken = CodexClientToken.GetAuthenticated(context);
        foreach (var member in pool.RaceConfig!.Members)
        {
            if (!member.IsEnabled) continue;
            if (_catalog.FindById(member.ProviderModelId) is not { IsEnabled: true } model) continue;
            if (_catalog.FindProviderById(model.ProviderId) is not { IsEnabled: true } provider ||
                provider.Kind != ProviderKind.CodexOAuth)
            {
                continue;
            }

            if (clientToken is null)
            {
                rejectedReasons.Add("client_account_unavailable");
                continue;
            }

            var resolver = context.RequestServices.GetService<CodexAccountResolver>();
            if (resolver is null)
            {
                rejectedReasons.Add("account_resolver_unavailable");
                continue;
            }

            var account = await resolver.ResolveExactAccountAsync(provider, clientToken, context.RequestAborted)
                .ConfigureAwait(false);
            if (account is null)
            {
                rejectedReasons.Add("account_provenance_mismatch");
                continue;
            }

            selections.Add((provider, model, new RaceCandidate(member, model), CodexReplayAccountBinding.FromAccount(account)));
        }

        foreach (var reason in rejectedReasons.Distinct(StringComparer.Ordinal).Take(16))
            Diagnostics.DiagnosticSession.Current?.Set("replay.recovery.detail." + reason, true);

        if (selections.Count != 1)
        {
            Diagnostics.DiagnosticSession.Current?.Set("replay.recovery.first_party_candidates", selections.Count);
            Diagnostics.DiagnosticSession.Current?.Set("replay.recovery.upstream_sent", false);
            Diagnostics.DiagnosticSession.Current?.Set("replay.recovery.third_party_sent", false);
            if (rejection is not null)
                Diagnostics.DiagnosticSession.Current?.CaptureReplayRejected(rawResponsesJson, rejection);
            Diagnostics.DiagnosticSession.Current?.Set("replay.recovery.unavailable", true);
            await WriteErrorAsync(context,
                StatusCodes.Status409Conflict,
                "Encrypted first-party agent messages can be continued only by exactly one enabled Codex OAuth member of this pool with the same authenticated account. Add an eligible first-party member or resend the subagent task as plaintext.",
                "opaque_agent_message_requires_native_route",
                parameter).ConfigureAwait(false);
            return;
        }

        var selected = selections[0];
        var upstreamModelId = selected.Candidate.UpstreamModelId;
        var upstreamProtocol = selected.Model.ProtocolOverride ?? selected.Provider.Protocol;
        var routeKey = ResponsesReplayStores.CreateRouteKey(selected.Provider, selected.Model, upstreamModelId,
            upstreamProtocol, selected.Binding.AccountId, selected.Binding);
        var partition = ResponsesReplayStores.GetAuthenticatedPartition(context);
        var replayStore = _replayStores.Portable;
        PreparedResponsesContext portableRequest;
        try
        {
            portableRequest = replayStore.PreparePortableRequest(
                rawResponsesJson,
                routeKey,
                partition,
                includeNativeToolReasoning: true,
                preserveNativeIfSameRoute: true,
                allowNativeOnlyItems: true);
        }
        catch (ProtocolAdapterException exception)
        {
            Diagnostics.DiagnosticSession.Current?.CaptureReplayRejected(rawResponsesJson, exception);
            await WriteErrorAsync(context, Diagnostics.DiagnosticSession.ProtocolAdapterStatus(exception),
                exception.Message, exception.Code, exception.Parameter).ConfigureAwait(false);
            return;
        }

        var upstreamJson = ResponsesEndpoint.ReplaceModelId(portableRequest.UpstreamRequestJson, upstreamModelId);
        var usage = new ResponsesEndpoint.UsageCapture
        {
            StoreCompletedReplay = (payload, streaming) => storeCompletedReplay && replayStore.TryStorePortableCompleted(
                portableRequest,
                payload,
                streaming,
                routeKey,
                partition,
                captureNativeToolReasoning: true),
            ResponseStreaming = downstreamStreaming,
        };
        Diagnostics.DiagnosticSession.Current?.Route(
            selected.Provider, selected.Model, upstreamModelId, upstreamProtocol.ToString());
        Diagnostics.DiagnosticSession.Current?.Set("replay.recovery.first_party_candidates", 1);
        Diagnostics.DiagnosticSession.Current?.Set("replay.recovery.account_sha256",
            Diagnostics.DiagnosticSession.Fingerprint(CodexClientToken.GetAuthenticated(context)!.AccountId));
        using var gateLease = await ResponsesEndpoint.AcquireProviderSlotAsync(context, selected.Provider,
            _raceService.ConcurrencyGate).ConfigureAwait(false);
        if (gateLease is null)
        {
            Diagnostics.DiagnosticSession.Current?.Set("replay.recovery.upstream_sent", false);
            return;
        }

        Diagnostics.DiagnosticSession.Current?.Set("replay.recovery.upstream_sent", true);
        Diagnostics.DiagnosticSession.Current?.Set("replay.recovery.third_party_sent", false);
        Diagnostics.DiagnosticSession.Current?.Set("replay.recovery.encrypted_preserved", true);

        var capture = new CodexExecutionCapture { ReplayAccountBinding = selected.Binding };
        context.Items[typeof(NativeRaceExecution)] = new NativeRaceExecution(
            selected.Provider, selected.Model, usage, capture);
        await ResponsesEndpoint.ForwardCodexAsync(
            context,
            selected.Provider,
            selected.Binding.AccountId,
            upstreamJson,
            downstreamStreaming,
            context.RequestServices.GetRequiredService<ICodexResponsesExecutor>(),
            context.RequestAborted,
            usage,
            selected.Model.UseFastMode,
            capture,
            CodexSessionAffinity.Resolve(rawResponsesJson,
                name => context.Request.Headers[name].FirstOrDefault())).ConfigureAwait(false);
    }
    internal sealed record NativeRaceExecution(
        Provider Provider, ProviderModel Model,
        ResponsesEndpoint.UsageCapture Usage, CodexExecutionCapture Capture);

    private async Task ForwardBufferedAsync(
        HttpContext context,
        ExposedModel pool,
        string originalRequest,
        string compactionEvidenceJson,
        string? priorCompactionEnvelope,
        string chatJson,
        ResponsesToolNameMap toolNames,
        CapabilityRequirements requirements,
        string routeKey,
        string partition,
        bool compactionTurn,
        bool downstreamStreaming,
        ResponsesConversationReplayStore replayStore,
        PreparedResponsesContext? portableRequest,
        bool storeCompletedReplay)
    {
        await using var body = new BoundedMemoryStream(MaxBodyBytes);
        var synthetic = CreateRaceContext(context, body);
        if (compactionTurn)
        {
            var bufferedUsage = new RaceExecutionService.BufferedUsage();
            synthetic.Features.Set(bufferedUsage);
            var delivered = false;
            var localFallback = false;
            int? finalStatus = null;
            try
            {
                await _raceService.ForwardAsync(synthetic, pool, chatJson, requirements).ConfigureAwait(false);
                context.RequestAborted.ThrowIfCancellationRequested();
                var status = synthetic.Response.StatusCode;
                var payload = Encoding.UTF8.GetString(body.ToArray());
                string? summary = null;
                string? reason = null;
                if (status is >= 200 and < 300)
                {
                    try { summary = OpenAiProtocolAdapter.ChatCompletionsResponseToResponses(payload, pool.PublicModelId, toolNames); }
                    catch (Exception exception) when (exception is ProtocolAdapterException or JsonException)
                    { reason = "summary_invalid"; }
                }
                else if (bufferedUsage.Record is { Attempts.Count: > 0 } usage &&
                         usage.Attempts.Any(static attempt => CodexCompactionRelay.IsTransientStatus(attempt.StatusCode)) &&
                         usage.Attempts.All(static attempt => !CodexCompactionRelay.IsNonRecoverableAttempt(attempt.StatusCode, attempt.FailureReason)) &&
                         CodexCompactionRelay.IsRecoverableSummaryFailure(status, payload))
                {
                    reason = "summary_upstream_error";
                }
                if ((summary is not null || reason is not null) &&
                    CodexCompactionRelay.TryBuildResume(compactionEvidenceJson, priorCompactionEnvelope, summary,
                        false, downstreamStreaming, pool.PublicModelId, reason, out var compact))
                {
                    localFallback = compact.IsLocal;
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = compact.Payload.Streaming ? "text/event-stream" : "application/json";
                    if (compact.Payload.Streaming) context.Response.Headers.CacheControl = "no-cache";
                    await WriteBoundedAsync(context.Response.Body, Encoding.UTF8.GetBytes(compact.Payload.ResponsePayload), context.RequestAborted).ConfigureAwait(false);
                    delivered = true;
                    if (storeCompletedReplay && !context.RequestAborted.IsCancellationRequested)
                        StoreCompleted(replayStore, originalRequest, portableRequest, compact.Payload.ResponsePayload,
                            compact.Payload.Streaming, routeKey, partition, isSyntheticCheckpoint: true);
                    return;
                }
                finalStatus = status is >= 200 and < 300 ? StatusCodes.Status502BadGateway : status;
                if (status is >= 200 and < 300)
                    await WriteErrorAsync(context, finalStatus.Value, "No readable context was available to finish compaction.", "compaction_summary_unavailable").ConfigureAwait(false);
                else
                {
                    context.Response.StatusCode = status;
                    context.Response.ContentType = synthetic.Response.ContentType ?? "application/json";
                    await WriteBoundedAsync(context.Response.Body, Encoding.UTF8.GetBytes(payload), context.RequestAborted).ConfigureAwait(false);
                }
            }
            finally
            {
                PropagateUsageRecorded(synthetic, context);
                if (bufferedUsage.Record is { } record)
                {
                    var cancelled = !delivered && context.RequestAborted.IsCancellationRequested;
                    await _raceService.PersistUsageAsync(record with
                    {
                        IsStreaming = downstreamStreaming,
                        FinalStatusCode = delivered ? 200 : cancelled ? 499 : finalStatus ?? 502,
                        FinalStatus = delivered ? LogicalRequestStatus.Succeeded : cancelled ? LogicalRequestStatus.Cancelled : LogicalRequestStatus.Failed,
                        Attempts = localFallback ? record.Attempts.Select(static attempt => attempt with { IsWinner = false }).ToArray() : record.Attempts
                    }).ConfigureAwait(false);
                }
            }
            return;
        }
        await _raceService.ForwardAsync(synthetic, pool, chatJson, requirements).ConfigureAwait(false);
        PropagateUsageRecorded(synthetic, context);
        context.RequestAborted.ThrowIfCancellationRequested();
        context.Response.StatusCode = synthetic.Response.StatusCode;

        var chatResponse = Encoding.UTF8.GetString(body.ToArray());
        if (synthetic.Response.StatusCode is < 200 or >= 300)
        {
            context.Response.ContentType = synthetic.Response.ContentType ?? "application/json";
            await WriteBoundedAsync(context.Response.Body, Encoding.UTF8.GetBytes(chatResponse), context.RequestAborted).ConfigureAwait(false);
            return;
        }

        string responseJson;
        try
        {
            responseJson = OpenAiProtocolAdapter.ChatCompletionsResponseToResponses(
                chatResponse, pool.PublicModelId, toolNames);
        }
        catch (ProtocolAdapterException exception)
        {
            await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                "The race pool returned an invalid Chat Completions response.", exception.Code).ConfigureAwait(false);
            return;
        }
        if (synthetic.Features.Get<RaceResponsesTurnBoundary>() is { } turnBoundary)
            responseJson = turnBoundary.Apply(responseJson, streaming: false);
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json";
        await WriteBoundedAsync(context.Response.Body, Encoding.UTF8.GetBytes(responseJson), context.RequestAborted).ConfigureAwait(false);

        if (storeCompletedReplay)
        {
            StoreCompleted(replayStore, originalRequest, portableRequest, responseJson, false,
                routeKey, partition, isSyntheticCheckpoint: false);
        }
    }

    private async Task ForwardStreamingAsync(
        HttpContext context,
        ExposedModel pool,
        string originalRequest,
        string chatJson,
        ResponsesToolNameMap toolNames,
        CapabilityRequirements requirements,
        string routeKey,
        string partition,
        ResponsesConversationReplayStore replayStore,
        PreparedResponsesContext? portableRequest,
        bool storeCompletedReplay)
    {
        var synthetic = CreateRaceContext(context, Stream.Null);
        var stored = false;
        void OnCompleted(string completedPayload)
        {
            if (stored) return;
            stored = true;
            if (storeCompletedReplay)
            {
                StoreCompleted(replayStore, originalRequest, portableRequest, completedPayload, streaming: true,
                    routeKey, partition, isSyntheticCheckpoint: false);
            }
        }
        var bridge = new ChatToResponsesStream(
            context,
            synthetic,
            pool.PublicModelId,
            toolNames,
            ResponsesChatCompletionsAdapter.RequiresStructuredTextOutput(originalRequest),
            onCompleted: OnCompleted);
        synthetic.Response.Body = bridge;
        synthetic.Features.Set<IRaceStreamDeliveryFeature>(bridge);
        try
        {
            await _raceService.ForwardAsync(synthetic, pool, chatJson, requirements).ConfigureAwait(false);
            context.RequestAborted.ThrowIfCancellationRequested();
            if (bridge.HasForwardedConvertedOutput &&
                (synthetic.Response.StatusCode < 200 || synthetic.Response.StatusCode >= 300) &&
                bridge.DeliveredTerminal == RaceStreamTerminalKind.None)
            {
                context.Abort();
                throw new IOException("The race Responses stream was truncated after output had already been forwarded.");
            }

            await bridge.CompleteAsync(context.RequestAborted).ConfigureAwait(false);
            if (!bridge.HasForwardedOutput)
                context.Response.StatusCode = synthetic.Response.StatusCode;
            if (bridge.IsPassThrough)
            {
                if (!bridge.HasForwardedOutput)
                    context.Response.ContentType = synthetic.Response.ContentType ?? "application/json";
                return;
            }

            if (!bridge.HasForwardedOutput)
            {
                context.Response.ContentType = "text/event-stream";
                context.Response.Headers.CacheControl = "no-cache";
            }
            if (synthetic.Response.StatusCode is >= 200 and < 300 && bridge.CompletedCapture is { } completed)
            {
                OnCompleted(completed);
            }
        }
        finally
        {
            PropagateUsageRecorded(synthetic, context);
            await bridge.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static void StoreCompleted(
        ResponsesConversationReplayStore replayStore,
        string originalRequest,
        PreparedResponsesContext? portableRequest,
        string responsePayload,
        bool streaming,
        string routeKey,
        string partition,
        bool isSyntheticCheckpoint)
    {
        if (portableRequest is null)
        {
            _ = replayStore.TryStoreCompleted(originalRequest, responsePayload, streaming, routeKey, partition,
                disablesNativeContinuation: true);
            return;
        }

        _ = replayStore.TryStorePortableCompleted(
            portableRequest,
            responsePayload,
            streaming,
            routeKey,
            partition,
            disablesNativeContinuation: true,
            isSyntheticCheckpoint: isSyntheticCheckpoint);
    }

    private static DefaultHttpContext CreateRaceContext(HttpContext source, Stream body)
    {
        var synthetic = new DefaultHttpContext
        {
            RequestServices = source.RequestServices,
            RequestAborted = source.RequestAborted,
            TraceIdentifier = source.TraceIdentifier
        };
        GatewayAuthenticationPartitionAccessor.Set(synthetic, GatewayAuthenticationPartitionAccessor.Get(source));
        synthetic.Request.Method = HttpMethods.Post;
        synthetic.Request.ContentType = "application/json";
        foreach (var header in ForwardedHeaders)
        {
            if (source.Request.Headers.TryGetValue(header, out var value) &&
                (!CodexRoutingHeaders.IsAllowed(header) ||
                    (value.Count == 1 && CodexRoutingHeaders.IsValidValue(value[0]))))
                synthetic.Request.Headers[header] = value;
        }
        synthetic.Response.Body = body;
        if (source.Items.TryGetValue(typeof(CodexSessionAffinity), out var identity) && identity is string sessionId)
            synthetic.Request.Headers["session-id"] = sessionId;
        return synthetic;
    }

    private static void PropagateUsageRecorded(HttpContext raceContext, HttpContext downstreamContext)
    {
        if (raceContext.Items.ContainsKey(RaceExecutionService.UsageRecordedItemKey))
            downstreamContext.Items[RaceExecutionService.UsageRecordedItemKey] = true;
    }

    private static CapabilityRequirements DetectRequirements(string chatJson)
    {
        using var document = JsonDocument.Parse(chatJson);
        var root = document.RootElement;
        var required = new HashSet<Capability>();
        if (root.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() > 0)
            required.Add(Capability.ToolCalling);
        if (root.TryGetProperty("response_format", out var format) && format.ValueKind == JsonValueKind.Object &&
            format.TryGetProperty("type", out var type) && type.GetString() == "json_schema")
            required.Add(Capability.StructuredOutput);
        if (root.TryGetProperty("messages", out var messages) && ContainsMediaContent(messages, "image_url", "input_image"))
            required.Add(Capability.Vision);
        if (root.TryGetProperty("messages", out messages) && ContainsMediaContent(messages, "video_url", "input_video"))
            required.Add(Capability.Video);
        return new CapabilityRequirements(required);
    }

    private static bool ContainsMediaContent(JsonElement messages, string chatType, string responsesType)
    {
        if (messages.ValueKind != JsonValueKind.Array) return false;
        foreach (var message in messages.EnumerateArray())
        {
            if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) continue;
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("type", out var type) &&
                    type.ValueKind == JsonValueKind.String &&
                    (type.GetString() == chatType || type.GetString() == responsesType))
                    return true;
            }
        }
        return false;
    }

    private static bool IsStreaming(string rawJson)
    {
        using var document = JsonDocument.Parse(rawJson);
        return document.RootElement.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True;
    }

    private static async Task WriteErrorAsync(HttpContext context, int statusCode, string message, string code, string? parameter = null)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json";
        var body = JsonSerializer.Serialize(new
        {
            error = new { message, type = "invalid_request_error", code, param = parameter }
        });
        await WriteBoundedAsync(context.Response.Body, Encoding.UTF8.GetBytes(body), context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task WriteBoundedAsync(Stream destination, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        if (bytes.Length > MaxBodyBytes)
            throw new InvalidDataException("The Responses relay body exceeds the 20 MiB gateway limit.");
        await destination.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    private sealed class BoundedMemoryStream(long maximumBytes) : MemoryStream
    {
        private void Check(int count)
        {
            if (count < 0 || Position + count > maximumBytes)
                throw new InvalidDataException("The race response exceeds the 20 MiB gateway limit.");
        }

        public override void Write(byte[] buffer, int offset, int count) { Check(count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length); base.Write(buffer); }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        { Check(count); return base.WriteAsync(buffer, offset, count, cancellationToken); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        { Check(buffer.Length); return base.WriteAsync(buffer, cancellationToken); }
        public override void SetLength(long value)
        {
            if (value > maximumBytes) throw new InvalidDataException("The race response exceeds the 20 MiB gateway limit.");
            base.SetLength(value);
        }
    }

    internal sealed class ChatToResponsesStream : Stream, IRaceStreamDeliveryFeature
    {
        private readonly HttpContext _downstream;
        private readonly HttpContext _raceContext;
        private readonly ChatCompletionsResponsesStreamAdapter _adapter;
        private readonly MemoryStream _frame = new();
        private int _scanned;
        private long _inputBytes;
        private long _outputBytes;
        private bool _started;
        private bool _passThrough;
        private bool _hasForwardedOutput;
        private bool _hasForwardedConvertedOutput;
        private bool _discardAfterOutput;
        private bool _completed;
        private bool _disposed;
        private string? _completedCapture;
        private readonly Action<string>? _onCompleted;
        private RaceStreamTerminalKind _deliveredTerminal;

        public ChatToResponsesStream(HttpContext downstream, HttpContext raceContext, string model, ResponsesToolNameMap toolNames, bool failEmptyCompletion = false, Action<string>? onCompleted = null)
        {
            _downstream = downstream;
            _raceContext = raceContext;
            _adapter = new ChatCompletionsResponsesStreamAdapter(model, toolNames, failEmptyCompletion,
                requireTrustedFinish: true, collectTrailingUsage: true);
            _onCompleted = onCompleted;
        }

        public bool IsPassThrough => _passThrough;
        public bool HasForwardedOutput => _hasForwardedOutput;
        public bool HasForwardedConvertedOutput => _hasForwardedConvertedOutput;
        public string? CompletedCapture => _completedCapture;
        public bool OutputStarted => _hasForwardedOutput;
        public RaceStreamTerminalKind DeliveredTerminal => _deliveredTerminal;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _downstream.Response.Body.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _downstream.Response.Body.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
            => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => ProcessWriteAsync(buffer, cancellationToken);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ProcessWriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private async ValueTask ProcessWriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _inputBytes += bytes.Length;
            if (_inputBytes > MaxBodyBytes)
                throw new InvalidDataException("The race stream exceeds the 20 MiB gateway limit.");

            if (_discardAfterOutput) return;
            if (_hasForwardedOutput && !_passThrough && !IsEventStream(_raceContext.Response.ContentType))
            {
                // RaceExecutionService's synthetic DefaultHttpContext never
                // observes a real server response start. Its error writer can
                // therefore append JSON after this bridge already emitted SSE.
                _discardAfterOutput = true;
                _frame.SetLength(0);
                return;
            }

            if (_passThrough)
            {
                await WriteDownstreamAsync(bytes, cancellationToken).ConfigureAwait(false);
                return;
            }

            _frame.Position = _frame.Length;
            await _frame.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            while (TryTakeFrame(out var frame))
                await ProcessFrameAsync(frame, cancellationToken).ConfigureAwait(false);
        }

        private bool TryTakeFrame(out byte[] frame)
        {
            var buffer = _frame.GetBuffer();
            var length = (int)_frame.Length;
            for (var index = _scanned; index < length; index++)
            {
                var delimiterStart = -1;
                if (buffer[index] == (byte)'\n' && index > 0 && buffer[index - 1] == (byte)'\n')
                    delimiterStart = index - 1;
                else if (buffer[index] == (byte)'\n' && index >= 3 &&
                         buffer[index - 1] == (byte)'\r' && buffer[index - 2] == (byte)'\n' && buffer[index - 3] == (byte)'\r')
                    delimiterStart = index - 3;
                if (delimiterStart < 0) continue;
                var remainingStart = index + 1;
                frame = buffer.AsSpan(0, delimiterStart).ToArray();
                var remaining = buffer.AsSpan(remainingStart, length - remainingStart).ToArray();
                _frame.SetLength(0);
                _frame.Position = 0;
                _frame.Write(remaining);
                _scanned = 0;
                return true;
            }

            _scanned = Math.Max(0, length - 1);
            frame = [];
            return false;
        }

        private async Task ProcessFrameAsync(byte[] bytes, CancellationToken cancellationToken)
        {
            if (bytes.Length == 0) return;
            var raw = Encoding.UTF8.GetString(bytes);
            if (!IsEventStream(_raceContext.Response.ContentType))
            {
                if (_hasForwardedOutput && !_passThrough)
                {
                    _discardAfterOutput = true;
                    return;
                }

                _passThrough = true;
                if (!_hasForwardedOutput && !_downstream.Response.HasStarted)
                {
                    _downstream.Response.StatusCode = _raceContext.Response.StatusCode;
                    _downstream.Response.ContentType = _raceContext.Response.ContentType ?? "application/json";
                }
                await WriteDownstreamAsync(bytes, cancellationToken).ConfigureAwait(false);
                return;
            }

            var parsed = ParseEvent(raw);
            if (parsed is null) return;
            if (!_started)
            {
                _started = true;
                _downstream.Response.StatusCode = _raceContext.Response.StatusCode;
                _downstream.Response.ContentType = "text/event-stream";
                _downstream.Response.Headers.CacheControl = "no-cache";
                foreach (var item in _adapter.Start())
                    await EmitAsync(item, cancellationToken).ConfigureAwait(false);
            }

            foreach (var item in _adapter.Convert(parsed))
                await EmitAsync(item, cancellationToken).ConfigureAwait(false);
        }

        private async Task EmitAsync(ServerSentEvent item, CancellationToken cancellationToken)
        {
            var isComplete = item.Event == "response.completed";
            var isFailed = item.Event == "response.failed";
            var isIncomplete = item.Event == "response.incomplete";
            if (isComplete && _raceContext.Features.Get<RaceResponsesTurnBoundary>() is { } turnBoundary)
                item = item with { Data = turnBoundary.Apply(item.Data, streaming: true) };
            var serialized = SerializeEvent(item);
            var data = Encoding.UTF8.GetBytes(serialized);
            await WriteDownstreamAsync(data, cancellationToken).ConfigureAwait(false);
            _hasForwardedConvertedOutput |= data.Length > 0;
            if (isComplete)
            {
                _completedCapture = serialized;
                _deliveredTerminal = RaceStreamTerminalKind.Completed;
                _onCompleted?.Invoke(serialized);
            }
            else if (isFailed)
            {
                _deliveredTerminal = RaceStreamTerminalKind.Failed;
            }
            else if (isIncomplete)
            {
                _deliveredTerminal = RaceStreamTerminalKind.Incomplete;
            }
        }

        private static string SerializeEvent(ServerSentEvent item)
        {
            var builder = new StringBuilder(item.Data.Length + 64);
            if (!string.IsNullOrEmpty(item.Event)) builder.Append("event: ").Append(item.Event).Append('\n');
            if (!string.IsNullOrEmpty(item.Id)) builder.Append("id: ").Append(item.Id).Append('\n');
            foreach (var line in item.Data.Split('\n')) builder.Append("data: ").Append(line).Append('\n');
            return builder.Append('\n').ToString();
        }

        private static ServerSentEvent? ParseEvent(string raw)
        {
            string? eventName = null;
            string? id = null;
            var data = new StringBuilder();
            using var reader = new StringReader(raw);
            while (reader.ReadLine() is { } line)
            {
                if (line.EndsWith('\r')) line = line[..^1];
                if (line.Length == 0 || line[0] == ':') continue;
                var separator = line.IndexOf(':');
                var field = separator < 0 ? line : line[..separator];
                var value = separator < 0 ? string.Empty : line[(separator + 1)..];
                if (value.StartsWith(' ')) value = value[1..];
                if (field == "data")
                {
                    if (data.Length > 0) data.Append('\n');
                    data.Append(value);
                }
                else if (field == "event") eventName = value;
                else if (field == "id") id = value;
            }
            return data.Length == 0 ? null : new ServerSentEvent(data.ToString(), eventName, id);
        }

        private async Task WriteDownstreamAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        {
            _outputBytes += bytes.Length;
            if (_outputBytes > MaxBodyBytes)
                throw new InvalidDataException("The converted Responses stream exceeds the 20 MiB gateway limit.");
            await _downstream.Response.Body.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            if (bytes.Length > 0) _hasForwardedOutput = true;
            if (!_passThrough) await _downstream.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        private static bool IsEventStream(string? contentType)
            => MediaTypeHeaderValue.TryParse(contentType, out var value) &&
               string.Equals(value.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);

        public async Task FailAsync(string code, string message, CancellationToken cancellationToken)
        {
            if (_completed || _deliveredTerminal != RaceStreamTerminalKind.None) return;
            _completed = true;
            if (_passThrough || _discardAfterOutput) return;
            if (!_started)
            {
                _started = true;
                _downstream.Response.StatusCode = _raceContext.Response.StatusCode;
                _downstream.Response.ContentType = "text/event-stream";
                _downstream.Response.Headers.CacheControl = "no-cache";
                foreach (var item in _adapter.Start())
                    await EmitAsync(item, cancellationToken).ConfigureAwait(false);
            }
            foreach (var item in _adapter.Fail(message, code))
                await EmitAsync(item, cancellationToken).ConfigureAwait(false);
        }

        public async Task CompleteAsync(CancellationToken cancellationToken)
        {
            if (_completed) return;
            _completed = true;
            if (_passThrough || _discardAfterOutput) return;
            if (_frame.Length > 0)
            {
                var final = _frame.ToArray();
                _frame.SetLength(0);
                if (_hasForwardedOutput && !_passThrough && !IsEventStream(_raceContext.Response.ContentType))
                {
                    _discardAfterOutput = true;
                    return;
                }

                await ProcessFrameAsync(final, cancellationToken).ConfigureAwait(false);
            }
            if (!_started || _adapter.HasError) return;
            foreach (var item in _adapter.Complete())
                await EmitAsync(item, cancellationToken).ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                _frame.Dispose();
            }
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
            return ValueTask.CompletedTask;
        }
    }
}
