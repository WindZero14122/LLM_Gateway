using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server.Testing;

namespace LLMGateway.Server;

/// <summary>
/// Executes configured competition followed by optional fallback stages.
/// The first meaningful output wins; delivered streaming output is never replaced.
/// </summary>
public sealed class RaceExecutionService(
    GatewayCatalog catalog,
    IProviderCredentialResolver configuration,
    IUpstreamClient upstreamClient,
    IMeaningfulOutputDetector meaningfulOutputDetector,
    IAuditSink auditSink,
    IUsageLedger usageLedger,
    TestConcurrencyGate concurrencyGate,
    GatewayRuntimeConfiguration? runtimeConfiguration = null,
    DeepSeekReasoningCache? deepSeekReasoningCache = null,
    RaceCandidateTransport? candidateTransport = null,
    IDataDirectoryProvider? dataDirectories = null)
{
    internal static readonly object UsageRecordedItemKey = new();
    internal sealed class BufferedUsage
    {
        internal UsageRecord? Record { get; set; }
    }
    private static readonly object StreamingOutputStartedKey = new();
    private readonly GatewayCatalog _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    private readonly IProviderCredentialResolver _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    private readonly IUpstreamClient _upstreamClient = upstreamClient ?? throw new ArgumentNullException(nameof(upstreamClient));
    private readonly IMeaningfulOutputDetector _meaningfulOutputDetector = meaningfulOutputDetector ?? throw new ArgumentNullException(nameof(meaningfulOutputDetector));
    private readonly IAuditSink _auditSink = auditSink ?? throw new ArgumentNullException(nameof(auditSink));
    private readonly IUsageLedger _usageLedger = usageLedger ?? throw new ArgumentNullException(nameof(usageLedger));
    // 竞争候选复用按 Provider 的并发闸门（与测试中心同一套），防止大池 + 高 QPS 打爆上游。
    private readonly TestConcurrencyGate _concurrencyGate = concurrencyGate ?? throw new ArgumentNullException(nameof(concurrencyGate));
    internal TestConcurrencyGate ConcurrencyGate => _concurrencyGate;
    private readonly GatewayRuntimeConfiguration? _runtimeConfiguration = runtimeConfiguration;
    private readonly DeepSeekReasoningCache _deepSeekReasoningCache = deepSeekReasoningCache ?? new DeepSeekReasoningCache();
    private readonly RaceCandidateTransport? _candidateTransport = candidateTransport;
    // Resolve the shared default inside the optional body-logging helper so
    // ordinary race execution does not inspect a data root at construction.
    private readonly IDataDirectoryProvider? _dataDirectories = dataDirectories;

    public async Task ForwardAsync(HttpContext context, ExposedModel raceModel, string rawJson, CapabilityRequirements requirements)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(raceModel);
        ArgumentNullException.ThrowIfNull(requirements);
        if (!raceModel.IsRace || raceModel.RaceConfig is null)
        {
            throw new ArgumentException("Race execution requires a race exposed model.", nameof(raceModel));
        }

        var stopwatch = Stopwatch.StartNew();
        var startedAt = DateTimeOffset.UtcNow;
        var requestId = context.TraceIdentifier;
        var isStreaming = OpenAiRequestJson.IsStreamingRequest(rawJson);
        var defaultEffort = context.Features.Get<RequestReasoningDefault>() is { } feature
            ? feature.Effort : raceModel.RaceConfig.DefaultReasoningEffort;
        using (var request = JsonDocument.Parse(rawJson))
        {
            if (defaultEffort is not null && RequestReasoningDefault.HasExplicitControl(request.RootElement))
                defaultEffort = null;
            if (!request.RootElement.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array ||
                messages.GetArrayLength() == 0 ||
                (request.RootElement.TryGetProperty("stream", out var streaming) && streaming.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
            {
                await RecordRejectedAsync(raceModel, isStreaming, startedAt, stopwatch, requestId, StatusCodes.Status400BadRequest).ConfigureAwait(false);
                context.Items[UsageRecordedItemKey] = true;
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "A non-empty messages array and a boolean stream value are required.", "invalid_request").ConfigureAwait(false);
                return;
            }
        }
        Diagnostics.DiagnosticSession.Current?.Set("race.public_model", raceModel.PublicModelId);
        Diagnostics.DiagnosticSession.Current?.Set("race.fallback_mode", raceModel.RaceConfig.FallbackMode);
        Diagnostics.DiagnosticSession.Current?.Set("race.competition_timeout_seconds", raceModel.RaceConfig.CompetitionFirstOutputTimeoutSeconds);
        Diagnostics.DiagnosticSession.Current?.Set("race.fallback_timeout_seconds", raceModel.RaceConfig.FallbackFirstOutputTimeoutSeconds);
        var selection = new RaceCandidateSelector().Select(raceModel.RaceConfig, requirements, _catalog);
        foreach (var candidate in selection.Candidates.Take(128))
            Diagnostics.DiagnosticSession.Current?.Set("race.member." + candidate.ProviderModelId, candidate.Member.Stage);
        foreach (var rejected in selection.Rejected.Take(128))
            Diagnostics.DiagnosticSession.Current?.Set("race.rejected." + rejected.Member.ProviderModelId, rejected.Reason);
        var caller = GatewayAuthenticationPartitionAccessor.Get(context);
        var prepared = PrepareCandidates(selection.Candidates, rawJson, context.Request.Headers, requestId, caller, defaultEffort);
        if (prepared.Count == 0)
        {
            await RecordRejectedAsync(raceModel, isStreaming, startedAt, stopwatch, requestId, StatusCodes.Status422UnprocessableEntity).ConfigureAwait(false);
            context.Items[UsageRecordedItemKey] = true;
            await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity, "No enabled race candidate can satisfy this request.", "no_eligible_race_candidate", "model").ConfigureAwait(false);
            return;
        }

        using var clientCancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var sessions = new List<CandidateSession>();
        var candidateTasks = new List<Task>();

        RaceWinner? winner = null;
        var clientCancelled = context.RequestAborted.IsCancellationRequested;
        var outputFailed = false;
        var outputSucceeded = false;
        try
        {
            winner = await SelectCompletedStageAsync(
                prepared.Where(static candidate => candidate.RaceCandidate.Member.Stage == RaceMemberStage.Competition),
                raceModel.RaceConfig.CompetitionFirstOutputTimeoutSeconds).ConfigureAwait(false);
            if (winner is null)
            {
                var fallback = prepared.Where(static candidate => candidate.RaceCandidate.Member.Stage == RaceMemberStage.Fallback).ToArray();
                if (raceModel.RaceConfig.FallbackMode == RaceFallbackMode.Race)
                    winner = await SelectCompletedStageAsync(fallback, raceModel.RaceConfig.FallbackFirstOutputTimeoutSeconds).ConfigureAwait(false);
                else
                    foreach (var candidate in fallback)
                    {
                        winner = await SelectCompletedStageAsync([candidate], raceModel.RaceConfig.FallbackFirstOutputTimeoutSeconds).ConfigureAwait(false);
                        if (winner is not null) break;
                    }
            }
            if (winner is null)
            {
                context.RequestAborted.ThrowIfCancellationRequested();
                var anyOversizedResponse = sessions.Any(static session => session.Outcome.ResponseTooLarge);
                await WriteErrorAsync(
                    context,
                    StatusCodes.Status502BadGateway,
                    anyOversizedResponse
                        ? "The upstream provider response exceeds the 20 MiB gateway limit."
                        : "All race candidates failed before producing meaningful output.",
                    anyOversizedResponse ? "upstream_response_too_large" : "race_no_meaningful_output").ConfigureAwait(false);
                return;
            }

            foreach (var session in sessions)
            {
                if (!ReferenceEquals(session.Candidate, winner.Candidate))
                {
                    session.Cancellation.Cancel();
                }
                else if (session.TransportResponse?.TurnBoundary is { } turnBoundary)
                {
                    context.Features.Set(turnBoundary);
                }
            }

            string? detailedResponseBody;
            if (winner.IsStreaming)
            {
                detailedResponseBody = await CopyWinningStreamAsync(context, winner, context.RequestAborted).ConfigureAwait(false);
                if (context.Features.Get<IRaceStreamDeliveryFeature>() is { } delivery)
                {
                    await delivery.CompleteAsync(context.RequestAborted).ConfigureAwait(false);
                    if (delivery.DeliveredTerminal is RaceStreamTerminalKind.Failed or RaceStreamTerminalKind.Incomplete)
                    {
                        outputFailed = true;
                        winner.Outcome.StatusCode = StatusCodes.Status502BadGateway;
                        winner.Outcome.FailureReason = "incomplete_response";
                    }
                }
                winner.Outcome.DurationMilliseconds = winner.Stopwatch.ElapsedMilliseconds;
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(winner.CompletedBody!, context.RequestAborted).ConfigureAwait(false);
                detailedResponseBody = winner.CompletedBody;
            }

            outputSucceeded = !outputFailed;
            if (_runtimeConfiguration?.DetailedRequestLoggingEnabled == true)
            {
                await DetailedBodyLogger.WriteAsync(
                    raceModel.PublicModelId,
                    winner.Candidate.Provider.Id,
                    winner.Candidate.RaceCandidate.UpstreamModelId,
                    rawJson,
                    winner.Outcome.StatusCode,
                    winner.IsStreaming,
                    detailedResponseBody,
                    context.RequestAborted,
                    _dataDirectories).ConfigureAwait(false);
            }
            _auditSink.Record(new AuditEvent(
                DateTimeOffset.UtcNow,
                "chat.completions.race",
                winner.Candidate.Provider.Id,
                requestId,
                StatusCodes.Status200OK,
                stopwatch.ElapsedMilliseconds));
        }
        catch (UpstreamResponseTooLargeException)
        {
            outputFailed = true;
            if (winner is not null)
            {
                winner.Outcome.StatusCode = StatusCodes.Status502BadGateway;
            }

            _auditSink.Record(new AuditEvent(
                DateTimeOffset.UtcNow,
                "chat.completions.race.failed",
                winner?.Candidate.Provider.Id,
                requestId,
                StatusCodes.Status502BadGateway,
                stopwatch.ElapsedMilliseconds,
                "upstream_response_too_large"));
            if (!context.Response.HasStarted && !context.Items.ContainsKey(StreamingOutputStartedKey))
            {
                await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                    "The upstream provider response exceeds the 20 MiB gateway limit.", "upstream_response_too_large").ConfigureAwait(false);
            }
            else
            {
                if (!context.Response.HasStarted) context.Response.StatusCode = StatusCodes.Status502BadGateway;
                context.Abort();
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            if (!outputSucceeded) clientCancelled = true;
            // The client chose to close the connection. There is no response
            // left to write, but the independent usage record is still kept.
        }
        catch (Exception exception)
        {
            outputFailed = true;
            if (winner is not null)
            {
                winner.Outcome.StatusCode = StatusCodes.Status502BadGateway;
                winner.Outcome.FailureReason = "incomplete_response";
            }
            _auditSink.Record(new AuditEvent(DateTimeOffset.UtcNow, "race.output.failed", winner?.Candidate.Provider.Id,
                requestId, StatusCodes.Status502BadGateway, stopwatch.ElapsedMilliseconds, exception.GetType().Name));
            if (!context.Response.HasStarted && !context.Items.ContainsKey(StreamingOutputStartedKey))
            {
                await WriteErrorAsync(context, StatusCodes.Status502BadGateway, "The selected upstream failed to complete its response.", "race_output_failed").ConfigureAwait(false);
            }
            else
            {
                if (!context.Response.HasStarted) context.Response.StatusCode = StatusCodes.Status502BadGateway;
                context.Abort();
            }
        }
        finally
        {
            clientCancelled |= context.RequestAborted.IsCancellationRequested && !outputFailed && !outputSucceeded;
            foreach (var session in sessions)
            {
                if (winner is null || !ReferenceEquals(session.Candidate, winner.Candidate))
                {
                    session.Cancellation.Cancel();
                }
            }

            try
            {
                await Task.WhenAll(candidateTasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // The client chose to close the request. The losing requests are
                // already being cancelled and no response should be written.
            }
            catch (Exception exception)
            {
                // Candidate failures are represented in the attempt ledger; a
                // cleanup exception must not prevent the winner/usage finalizer.
                try
                {
                    _auditSink.Record(new AuditEvent(DateTimeOffset.UtcNow, "race.candidate.cleanup.failed", null, requestId, null, stopwatch.ElapsedMilliseconds, exception.GetType().Name));
                }
                catch
                {
                    // Audit is best effort.
                }
            }
            finally
            {
                // Do not dispose a CTS while a candidate task may still be
                // observing its token. Await all tasks first, then release the
                // sources.
                foreach (var session in sessions)
                {
                    if (session.TransportResponse is not null)
                    {
                        try { await session.TransportResponse.DisposeAsync().ConfigureAwait(false); }
                        catch
                        {
                            if (!outputSucceeded && session.Outcome.StatusCode is >= 200 and < 300)
                            {
                                session.Outcome.StatusCode = StatusCodes.Status502BadGateway;
                                session.Outcome.FailureReason = "incomplete_response";
                                if (winner is not null && ReferenceEquals(session.Candidate, winner.Candidate)) outputFailed = true;
                            }
                        }
                        var captured = session.TransportResponse.Usage?.Attempts.FirstOrDefault(a => a.IsWinner) ?? session.TransportResponse.Usage?.Attempts.LastOrDefault();
                        if (captured is not null && captured.Tokens.HasAnyValue) session.Outcome.Tokens = captured.Tokens;
                    }
                    if (outputSucceeded && winner is { ReasoningText: not null, ReasoningToolCallIds: not null } &&
                        ReferenceEquals(session.Candidate, winner.Candidate))
                    {
                        var credentialId = session.TransportResponse?.Usage?.Attempts.LastOrDefault(a => a.IsWinner)?.ProviderCredentialId
                            ?? session.Candidate.ProviderCredentialId;
                        _deepSeekReasoningCache.Remember(caller, session.Candidate.Provider.Id, winner.ReasoningToolCallIds,
                            winner.ReasoningText.ToString(), credentialId);
                    }
                    session.ProviderTimeout.Dispose();
                    session.GateLease?.Dispose();
                    session.Cancellation.Dispose();
                }
            }

            if (winner is not null)
            {
                try { await winner.DisposeAsync().ConfigureAwait(false); }
                catch { winner.Outcome.FailureReason ??= "cleanup_failed"; }
            }

            await RecordUsageAsync(winner, sessions, raceModel, isStreaming, startedAt, stopwatch, requestId, clientCancelled, outputFailed,
                context.Features.Get<BufferedUsage>()).ConfigureAwait(false);
            context.Items[UsageRecordedItemKey] = true;
        }

        async Task<RaceWinner?> SelectCompletedStageAsync(IEnumerable<PreparedCandidate> candidates, int firstOutputTimeoutSeconds)
        {
            var selected = await SelectStageAsync(candidates, firstOutputTimeoutSeconds).ConfigureAwait(false);
            if (selected is null || isStreaming || !selected.IsStreaming) return selected;
            try
            {
                selected.CompletedBody = await CollectWinningStreamAsync(selected, raceModel.PublicModelId, context.RequestAborted).ConfigureAwait(false);
                selected.IsStreaming = false;
                return selected;
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { throw; }
            catch
            {
                selected.Outcome.StatusCode = StatusCodes.Status502BadGateway;
                selected.Outcome.FailureReason = "incomplete_response";
                var failedSession = sessions.First(session => ReferenceEquals(session.Candidate, selected.Candidate));
                failedSession.Cancellation.Cancel();
                try { await selected.DisposeAsync().ConfigureAwait(false); } catch { }
                if (failedSession.TransportResponse is not null)
                {
                    try { await failedSession.TransportResponse.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                failedSession.ProviderTimeout.Dispose();
                failedSession.ProviderTimeout = default;
                failedSession.GateLease?.Dispose();
                failedSession.GateLease = null;
                return null;
            }
        }

        async Task<RaceWinner?> SelectStageAsync(IEnumerable<PreparedCandidate> candidates, int firstOutputTimeoutSeconds)
        {
            clientCancellation.Token.ThrowIfCancellationRequested();
            var winnerSource = new TaskCompletionSource<RaceWinner>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stageSessions = candidates.Select(candidate => new CandidateSession(candidate,
                CancellationTokenSource.CreateLinkedTokenSource(clientCancellation.Token), new CandidateOutcome(), Stopwatch.StartNew(), context.RequestAborted)).ToArray();
            if (stageSessions.Length == 0) return null;
            sessions.AddRange(stageSessions);
            foreach (var session in stageSessions) session.Cancellation.CancelAfter(TimeSpan.FromSeconds(firstOutputTimeoutSeconds));
            var internalStream = !isStreaming || context.Features.Get<IRaceStreamDeliveryFeature>() is not null;
            var tasks = stageSessions.Select(session => RunToFirstMeaningfulOutputAsync(
                session, isStreaming || _candidateTransport is not null, internalStream, winnerSource,
                raceModel.PublicModelId, rawJson, context.Request.Headers, requestId, caller)).ToArray();
            candidateTasks.AddRange(tasks);
            var all = Task.WhenAll(tasks);
            await Task.WhenAny(winnerSource.Task, all).ConfigureAwait(false);
            var selected = winnerSource.Task.IsCompletedSuccessfully ? await winnerSource.Task.ConfigureAwait(false) : null;
            foreach (var session in stageSessions)
            {
                if (selected is not null && ReferenceEquals(session.Candidate, selected.Candidate))
                    session.Cancellation.CancelAfter(Timeout.InfiniteTimeSpan);
                else
                    session.Cancellation.Cancel();
            }
            if (selected is null) { await all.ConfigureAwait(false); }
            clientCancellation.Token.ThrowIfCancellationRequested();
            return selected;
        }
    }

    private async Task RecordUsageAsync(
        RaceWinner? winner,
        IReadOnlyList<CandidateSession> sessions,
        ExposedModel raceModel,
        bool isStreaming,
        DateTimeOffset startedAt,
        Stopwatch stopwatch,
        string requestId,
        bool clientCancelled,
        bool outputFailed,
        BufferedUsage? bufferedUsage)
    {
        var finalStatus = clientCancelled
            ? LogicalRequestStatus.Cancelled
            : outputFailed
            ? LogicalRequestStatus.Failed
            : winner is not null
            ? LogicalRequestStatus.Succeeded
            : LogicalRequestStatus.Failed;
        var finalStatusCode = clientCancelled
            ? StatusCodes.Status499ClientClosedRequest
            : outputFailed
            ? StatusCodes.Status502BadGateway
            : winner is not null
            ? StatusCodes.Status200OK
            : StatusCodes.Status502BadGateway;
        var attempts = new List<UsageAttempt>();
        foreach (var session in sessions)
        {
            var isWinner = winner is not null && ReferenceEquals(session.Candidate, winner.Candidate);
            var pricing = session.Candidate.RaceCandidate.ProviderModel.Pricing;
            var capturedAttempts = session.TransportResponse?.Usage?.Attempts;
            if (capturedAttempts is { Count: > 0 })
            {
                var winnerIndex = capturedAttempts.Count - 1;
                for (var j = winnerIndex; j >= 0; j--)
                {
                    if (!capturedAttempts[j].IsWinner) continue;
                    winnerIndex = j;
                    break;
                }
                for (var i = 0; i < capturedAttempts.Count; i++)
                {
                    var ca = capturedAttempts[i];
                    attempts.Add(ProjectCapturedAttempt(ca, isWinner && i == winnerIndex,
                        session.Outcome.Tokens, session.Outcome.TimeToFirstMeaningfulOutputMilliseconds, pricing) with
                    {
                        ProviderId = session.Candidate.Provider.Id,
                        ProviderModelId = session.Candidate.RaceCandidate.ProviderModel.Id,
                        UpstreamModelId = session.Candidate.RaceCandidate.UpstreamModelId,
                        PoolStage = session.Candidate.RaceCandidate.Member.Stage.ToString(),
                        FailureReason = ca.FailureReason ?? session.Outcome.FailureReason,
                        ProviderCredentialId = ca.ProviderCredentialId ?? session.Candidate.ProviderCredentialId
                    });
                }
            }
            else
            {
                var cost = CostCalculator.Calculate(session.Outcome.Tokens, pricing);
                attempts.Add(new UsageAttempt(
                    session.Candidate.Provider.Id,
                    session.Candidate.RaceCandidate.ProviderModel.Id,
                    session.Candidate.RaceCandidate.UpstreamModelId,
                    session.Outcome.StatusCode,
                    isWinner,
                    session.Outcome.WasCancelled,
                    session.Outcome.Tokens,
                    session.Outcome.TimeToFirstMeaningfulOutputMilliseconds,
                    session.Outcome.DurationMilliseconds,
                    cost?.CalculatedCost,
                    UsagePriceSnapshot.FromPricing(pricing),
                    cost?.CostSource,
                    session.Candidate.RaceCandidate.Member.Stage.ToString(),
                    session.Outcome.FailureReason,
                    ProviderCredentialId: session.Candidate.ProviderCredentialId));
            }
        }

        var record = new UsageRecord(requestId, startedAt, raceModel.PublicModelId, isStreaming,
            finalStatusCode, stopwatch.ElapsedMilliseconds, attempts, finalStatus);
        if (bufferedUsage is not null)
        {
            bufferedUsage.Record = record;
            return;
        }
        await PersistUsageAsync(record).ConfigureAwait(false);
    }

    internal static UsageAttempt ProjectCapturedAttempt(UsageAttempt captured, bool isWinner,
        UsageTokens deliveredTokens, long? deliveredTtft, ProviderModelPricing? pricing)
    {
        // A candidate may have incurred cost even if the caller didn't see its response.
        // Never copy another attempt's delivery statistics to a retry or cancelled loser.
        var useDeliveredTokens = isWinner && !captured.Tokens.HasAnyValue && deliveredTokens.HasAnyValue;
        var tokens = useDeliveredTokens ? deliveredTokens : captured.Tokens;
        var cost = CostCalculator.Calculate(tokens, pricing);
        return captured with
        {
            IsWinner = isWinner,
            Tokens = tokens,
            TimeToFirstMeaningfulOutputMilliseconds = isWinner
                ? deliveredTtft ?? captured.TimeToFirstMeaningfulOutputMilliseconds
                : null,
            EstimatedCost = captured.EstimatedCost ?? cost?.CalculatedCost,
            PriceSnapshot = captured.PriceSnapshot ?? UsagePriceSnapshot.FromPricing(pricing),
            CostSource = captured.CostSource ?? cost?.CostSource
        };
    }

    internal async Task PersistUsageAsync(UsageRecord record)
    {
        Diagnostics.DiagnosticSession.Current?.CaptureUsage(record.Attempts);
        try
        {
            await _usageLedger.RecordAsync(record, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Usage recording must never break the already produced response.
            try
            {
                _auditSink.Record(new AuditEvent(DateTimeOffset.UtcNow, "usage.record.failed", null, record.RequestId, null, record.DurationMilliseconds, "usage_record_failed"));
            }
            catch
            {
                // Audit is best effort as well.
            }
        }
    }

    private async Task RecordRejectedAsync(
        ExposedModel raceModel,
        bool isStreaming,
        DateTimeOffset startedAt,
        Stopwatch stopwatch,
        string requestId,
        int statusCode)
    {
        try
        {
            await _usageLedger.RecordAsync(new UsageRecord(
                requestId,
                startedAt,
                raceModel.PublicModelId,
                isStreaming,
                statusCode,
                stopwatch.ElapsedMilliseconds,
                Array.Empty<UsageAttempt>(),
                LogicalRequestStatus.Rejected), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A rejected response must remain deterministic even if telemetry
            // storage is temporarily unavailable.
        }
    }

    private List<PreparedCandidate> PrepareCandidates(
        IEnumerable<RaceCandidate> candidates,
        string rawJson,
        IHeaderDictionary incomingHeaders,
        string requestId,
        GatewayAuthenticationPartition? caller,
        ReasoningEffort? defaultEffort)
    {
        var prepared = new List<PreparedCandidate>();
        foreach (var candidate in candidates)
        {
            var provider = _catalog.FindProviderById(candidate.ProviderModel.ProviderId);
            if (provider is null || !provider.IsEnabled || BailianSystemOneProtocol.IsRoute(provider, candidate.ProviderModel))
            {
                continue;
            }

            try
            {
                var wireEffort = RequestReasoningDefault.Resolve(defaultEffort, candidate.ProviderModel, provider.Kind);
                if (_candidateTransport is not null)
                {
                    prepared.Add(new PreparedCandidate(candidate, provider, string.Empty, rawJson, null, DefaultEffort: wireEffort));
                    continue;
                }
                var resolvedCredential = ProviderCredentialSelector.ResolveForExecution(
                    _runtimeConfiguration,
                    _configuration,
                    provider);
                var apiKey = resolvedCredential.ApiKey;
                var requestJson = OpenAiRequestJson.ReplaceModelId(rawJson, candidate.UpstreamModelId);
                requestJson = RequestReasoningDefault.Apply(requestJson, wireEffort);
                // 竞投成员同样可能是 DeepSeek 官方源：工具循环的 reasoning_content 也要补齐，
                // 否则该成员必然 400，等于白占一个候选位。
                if (_runtimeConfiguration is { } runtime &&
                    DeepSeekThinkingReplay.IsDeepSeekHost(provider.BaseUrl, runtime.ThinkingReplayHosts) &&
                    DeepSeekThinkingReplay.NeedsReplay(requestJson))
                {
                    var providerId = provider.Id;
                    var providerCredentialId = resolvedCredential.CredentialId;
                    requestJson = DeepSeekThinkingReplay.Apply(
                        requestJson,
                        toolCallId => _deepSeekReasoningCache.TryGetReasoning(caller, providerId, toolCallId, providerCredentialId));
                }

                requestJson = ProviderUpstreamRequestFactory.AdaptChatRequest(provider, requestJson);
                var providerHeaders = ProviderUpstreamRequestFactory.UpstreamHeaders(provider, incomingHeaders, requestId, requestJson);
                prepared.Add(new PreparedCandidate(candidate, provider, apiKey, requestJson, providerHeaders,
                    resolvedCredential.CredentialId, resolvedCredential.Selection.CredentialRevision));
            }
            catch (Exception)
            {
                // A missing/decryption-failed credential makes only this member
                // ineligible. Do not expose provider configuration details.
            }
        }

        return prepared;
    }

    private async Task RunToFirstMeaningfulOutputAsync(
        CandidateSession session,
        bool isStreaming,
        bool internalStream,
        TaskCompletionSource<RaceWinner> winnerSource,
        string publicModelId, string rawJson, IHeaderDictionary incomingHeaders, string requestId,
        GatewayAuthenticationPartition? caller)
    {
        UpstreamResponse? response = null;
        IAsyncEnumerator<ServerSentEvent>? enumerator = null;
        UpstreamTimeoutScope providerTimeout = default;
        IDisposable? gateLease = null;
        try
        {
            if (_candidateTransport is null)
            {
                providerTimeout = UpstreamRequestTimeoutPolicy.BeginScope(session.Candidate.Provider, session.Cancellation.Token);
            }
            var requestCancellationToken = _candidateTransport is null ? providerTimeout.Token : session.Cancellation.Token;

            // 候选请求遵循该 Provider 的并发上限，避免大池高并发打爆上游。
            gateLease = await _concurrencyGate.AcquireAsync(
                session.Candidate.Provider.Id,
                session.Candidate.Provider.TestConcurrency,
                requestCancellationToken).ConfigureAwait(false);

            if (_candidateTransport is not null)
            {
                var request = JsonNode.Parse(rawJson)!.AsObject();
                if (session.Candidate.DefaultEffort is { } effort)
                    request["reasoning_effort"] = effort;
                request["stream"] = isStreaming;
                // Responses adapters always capture usage for the ledger. For public Chat SSE
                // preserve the caller's opt-in; only internal bridges need an artificial usage chunk.
                var fromResponses = session.Candidate.Provider.Kind == ProviderKind.CodexOAuth ||
                    UpstreamProtocolResolver.Resolve(session.Candidate.Provider, session.Candidate.RaceCandidate.ProviderModel) == UpstreamProtocol.Responses;
                if (isStreaming && (internalStream || !fromResponses))
                    request["stream_options"] = new JsonObject { ["include_usage"] = true };
                session.TransportResponse = await _candidateTransport.OpenAsync(session.Candidate.RaceCandidate.ProviderModel,
                    publicModelId, request.ToJsonString(), incomingHeaders, requestId, requestCancellationToken,
                    session.Candidate.RaceCandidate.UpstreamModelId, caller).ConfigureAwait(false);
                response = session.TransportResponse.Response;
            }
            else response = await _upstreamClient.SendAsync(
                new UpstreamRequest(
                    ProviderUpstreamRequestFactory.ChatCompletionsEndpoint(session.Candidate.Provider),
                    session.Candidate.ApiKey,
                    session.Candidate.RequestJson,
                    isStreaming,
                    session.Candidate.Headers,
                    UpstreamAuthentication.Bearer,
                    new UpstreamExecutionContext(
                        session.Candidate.Provider.Kind,
                        session.Candidate.Provider.BaseUrl,
                        session.Candidate.RaceCandidate.UpstreamModelId,
                        UpstreamProtocol.ChatCompletions,
                        AllowRetry: true,
                        NetworkOptions: session.Candidate.Provider.NetworkOptions,
                        ProviderCredentialId: session.Candidate.ProviderCredentialId,
                        ProviderId: session.Candidate.Provider.Id,
                        ProviderCredentialRevision: session.Candidate.ProviderCredentialRevision,
                        ProviderProtocol: session.Candidate.Provider.Protocol)),
                requestCancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                session.Outcome.StatusCode = (int)response.StatusCode;
                session.Outcome.FailureReason = "upstream_http_error";
                return;
            }

            session.Outcome.StatusCode = StatusCodes.Status200OK;
            var reasoningEnabled = _runtimeConfiguration is { } runtimeConfiguration &&
                                    DeepSeekThinkingReplay.IsDeepSeekHost(session.Candidate.Provider.BaseUrl, runtimeConfiguration.ThinkingReplayHosts);
            if (!isStreaming)
            {
                var body = await UpstreamResponseReader.ReadUtf8StringAsync(response.Content, requestCancellationToken).ConfigureAwait(false);
                if (_candidateTransport is null) body = ProviderUpstreamRequestFactory.AdaptChatResponse(session.Candidate.Provider, body);
                session.Outcome.Tokens = OpenAiUsageParser.Parse(body);
                if (_meaningfulOutputDetector.Detect(body, OutputFormat.Json).IsMeaningful)
                {
                    session.Outcome.TimeToFirstMeaningfulOutputMilliseconds = session.Stopwatch.ElapsedMilliseconds;
                    var completeWinner = RaceWinner.ForComplete(session.Candidate, body, session.Outcome, session.Stopwatch);
                    if (reasoningEnabled)
                    {
                        completeWinner.ReasoningText = new StringBuilder();
                        completeWinner.ReasoningToolCallIds = [];
                        DeepSeekReasoningReader.ReadMessage(body, completeWinner.ReasoningText, completeWinner.ReasoningToolCallIds);
                    }

                    requestCancellationToken.ThrowIfCancellationRequested();
                    session.Cancellation.CancelAfter(Timeout.InfiniteTimeSpan);
                    winnerSource.TrySetResult(completeWinner);
                }
                else
                {
                    session.Outcome.StatusCode = StatusCodes.Status502BadGateway;
                    session.Outcome.FailureReason = "no_meaningful_output";
                }

                return;
            }

            var stream = await response.OpenStreamAsync(requestCancellationToken).ConfigureAwait(false);
            enumerator = ServerSentEvents.ReadAsync(UpstreamResponseReader.Limit(stream), requestCancellationToken).GetAsyncEnumerator(requestCancellationToken);
            var buffered = new List<ServerSentEvent>();
            long bufferedBytes = 0;
            var reasoningText = reasoningEnabled ? new StringBuilder() : null;
            var reasoningToolCallIds = reasoningEnabled ? new List<string>() : null;
            while (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                var @event = enumerator.Current with
                {
                    Data = _candidateTransport is not null ? enumerator.Current.Data : ProviderUpstreamRequestFactory.AdaptChatStreamingData(
                        session.Candidate.Provider,
                        enumerator.Current.Data)
                };
                buffered.Add(@event);
                bufferedBytes += Encoding.UTF8.GetByteCount(@event.Data) + Encoding.UTF8.GetByteCount(@event.Event ?? string.Empty) + 32;
                if (bufferedBytes > 20 * 1024 * 1024) throw new UpstreamResponseTooLargeException();
                if (OpenAiStreamSignals.IsRaceErrorEvent(@event))
                {
                    session.Outcome.StatusCode = StatusCodes.Status502BadGateway;
                    session.Outcome.FailureReason = "upstream_stream_error";
                    return;
                }
                if (reasoningText is not null && reasoningToolCallIds is not null)
                {
                    DeepSeekReasoningReader.ReadChunk(@event.Data, reasoningText, reasoningToolCallIds);
                }

                var candidateTokens = OpenAiUsageParser.Parse(@event.Data);
                if (candidateTokens.HasAnyValue)
                {
                    session.Outcome.Tokens = candidateTokens;
                }

                if (!_meaningfulOutputDetector.Detect(@event.Data, OutputFormat.Json).IsMeaningful)
                {
                    continue;
                }

                session.Outcome.TimeToFirstMeaningfulOutputMilliseconds ??= session.Stopwatch.ElapsedMilliseconds;
                var winner = RaceWinner.ForStream(session.Candidate, response, enumerator, buffered, session.Outcome, session.Stopwatch);
                if (reasoningText is not null && reasoningToolCallIds is not null)
                {
                    // Fully initialize the winner before publishing it through the
                    // TaskCompletionSource. Writes after TrySetResult are racy.
                    winner.ReasoningText = reasoningText;
                    winner.ReasoningToolCallIds = reasoningToolCallIds;
                }

                requestCancellationToken.ThrowIfCancellationRequested();
                session.Cancellation.CancelAfter(Timeout.InfiniteTimeSpan);
                if (winnerSource.TrySetResult(winner))
                {
                    session.ProviderTimeout = providerTimeout;
                    session.GateLease = gateLease;
                    providerTimeout = default;
                    gateLease = null;
                    response = null;
                    enumerator = null;
                }
                else
                {
                    await winner.DisposeAsync().ConfigureAwait(false);
                }

                return;
            }
            session.Outcome.StatusCode = StatusCodes.Status502BadGateway;
            session.Outcome.FailureReason = "no_meaningful_output";
        }
        catch (OperationCanceledException) when (providerTimeout.IsTimedOut && !session.Cancellation.IsCancellationRequested)
        {
            // A provider-specific timeout is an upstream failure, not a client
            // cancellation. Preserve it in the attempt ledger for diagnosis.
            session.Outcome.StatusCode = StatusCodes.Status504GatewayTimeout;
            session.Outcome.WasCancelled = false;
            session.Outcome.FailureReason = "provider_timeout";
        }
        catch (OperationCanceledException)
        {
            // Expected for candidates that lost the race or when the client left.
            var superseded = winnerSource.Task.IsCompletedSuccessfully;
            var clientLeft = session.ClientToken.IsCancellationRequested;
            session.Outcome.WasCancelled = superseded || clientLeft;
            session.Outcome.StatusCode = superseded || clientLeft ? StatusCodes.Status499ClientClosedRequest : StatusCodes.Status504GatewayTimeout;
            session.Outcome.FailureReason = clientLeft ? "client_cancelled" : superseded ? "race_lost" : "first_output_timeout";
        }
        catch (UpstreamResponseTooLargeException)
        {
            session.Outcome.StatusCode = StatusCodes.Status502BadGateway;
            session.Outcome.ResponseTooLarge = true;
            session.Outcome.FailureReason = "response_too_large";
        }
        catch (Exception)
        {
            // Failure is aggregated at the race-model level. Never leak the
            // upstream body or credential details through the gateway response.
            session.Outcome.StatusCode = StatusCodes.Status502BadGateway;
            session.Outcome.FailureReason = "upstream_request_failed";
        }
        finally
        {
            session.Outcome.DurationMilliseconds = session.Stopwatch.ElapsedMilliseconds;
            if (enumerator is not null)
            {
                try { await enumerator.DisposeAsync().ConfigureAwait(false); }
                catch { session.Outcome.FailureReason ??= "cleanup_failed"; }
            }

            if (response is not null)
            {
                try { await response.DisposeAsync().ConfigureAwait(false); }
                catch { session.Outcome.FailureReason ??= "cleanup_failed"; }
            }

            gateLease?.Dispose();
            providerTimeout.Dispose();
        }
    }

    private async Task<string> CopyWinningStreamAsync(HttpContext context, RaceWinner winner, CancellationToken cancellationToken)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false), leaveOpen: true);
        var bodyLog = new StringBuilder(64 * 1024);
        var completed = false;

        foreach (var @event in winner.BufferedEvents)
        {
            if (OpenAiStreamSignals.IsRaceErrorEvent(@event)) throw new IOException("The selected upstream returned a stream error.");
            var isTerminal = OpenAiStreamSignals.IsRaceTerminalEvent(@event);
            context.Items[StreamingOutputStartedKey] = true;
            await SseResponseWriter.WriteEventAsync(writer, @event, bodyLog, cancellationToken).ConfigureAwait(false);
            if (isTerminal) completed = true;
        }

        var enumerator = winner.StreamEnumerator!;
        while (await enumerator.MoveNextAsync().ConfigureAwait(false))
        {
            var @event = enumerator.Current with
            {
                Data = _candidateTransport is not null ? enumerator.Current.Data : ProviderUpstreamRequestFactory.AdaptChatStreamingData(
                    winner.Candidate.Provider,
                    enumerator.Current.Data)
            };
            if (OpenAiStreamSignals.IsRaceErrorEvent(@event)) throw new IOException("The selected upstream returned a stream error.");
            var isTerminal = OpenAiStreamSignals.IsRaceTerminalEvent(@event);
            if (winner.ReasoningText is not null && winner.ReasoningToolCallIds is not null)
            {
                DeepSeekReasoningReader.ReadChunk(@event.Data, winner.ReasoningText, winner.ReasoningToolCallIds);
            }

            var candidateTokens = OpenAiUsageParser.Parse(@event.Data);
            if (candidateTokens.HasAnyValue)
            {
                winner.Outcome.Tokens = candidateTokens;
            }

            context.Items[StreamingOutputStartedKey] = true;
            if (isTerminal)
            {
                completed = true;
            }

            try
            {
                await SseResponseWriter.WriteEventAsync(writer, @event, bodyLog, cancellationToken).ConfigureAwait(false);
                if (@event.IsDone || OpenAiStreamSignals.IsResponsesTerminalType(@event.Event))
                {
                    // Terminal event was forwarded and flushed; complete the stream without waiting for upstream EOF.
                    break;
                }
            }
            catch (OperationCanceledException) when (completed)
            {
                // Terminal event was already observed; downstream client may disconnect immediately upon seeing it.
                break;
            }
        }

        if (!completed) throw new IOException("The selected upstream stream ended without a terminal event.");

        return bodyLog.ToString();
    }

    private async Task<string> CollectWinningStreamAsync(RaceWinner winner, string publicModelId, CancellationToken cancellationToken)
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter(publicModelId, collectTrailingUsage: true);
        string? completedResponse = null;
        var terminal = false;
        long bytes = 0;
        void Collect(ServerSentEvent item)
        {
            bytes += Encoding.UTF8.GetByteCount(item.Data) + 32;
            if (bytes > 20 * 1024 * 1024) throw new IOException("The selected upstream response exceeded the gateway limit.");
            if (OpenAiStreamSignals.IsRaceErrorEvent(item)) throw new IOException("The selected upstream returned a stream error.");
            terminal |= OpenAiStreamSignals.IsRaceTerminalEvent(item);
            var usage = OpenAiUsageParser.Parse(item.Data);
            if (usage.HasAnyValue) winner.Outcome.Tokens = usage;
            if (winner.ReasoningText is not null && winner.ReasoningToolCallIds is not null)
                DeepSeekReasoningReader.ReadChunk(item.Data, winner.ReasoningText, winner.ReasoningToolCallIds);
            foreach (var converted in adapter.Convert(item))
            {
                if (converted.Event == "response.completed")
                {
                    using var document = JsonDocument.Parse(converted.Data);
                    completedResponse = document.RootElement.GetProperty("response").GetRawText();
                }
            }
        }
        foreach (var item in winner.BufferedEvents) Collect(item);
        while (await winner.StreamEnumerator!.MoveNextAsync().ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = winner.StreamEnumerator.Current;
            if (_candidateTransport is null) item = item with { Data = ProviderUpstreamRequestFactory.AdaptChatStreamingData(winner.Candidate.Provider, item.Data) };
            Collect(item);
        }
        if (terminal)
        {
            foreach (var converted in adapter.Complete())
            {
                if (converted.Event != "response.completed") continue;
                using var document = JsonDocument.Parse(converted.Data);
                completedResponse = document.RootElement.GetProperty("response").GetRawText();
            }
        }
        if (!terminal || adapter.HasError || completedResponse is null) throw new IOException("The selected upstream response did not complete.");
        var result = JsonNode.Parse(OpenAiProtocolAdapter.ResponsesToChatCompletions(completedResponse, publicModelId))!.AsObject();
        var tokens = winner.Outcome.Tokens;
        if (tokens.HasAnyValue) result["usage"] = new JsonObject
        {
            ["prompt_tokens"] = tokens.InputTokens,
            ["completion_tokens"] = tokens.OutputTokens,
            ["total_tokens"] = tokens.TotalTokens,
            ["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = tokens.CachedReadTokens },
            ["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = tokens.ReasoningTokens }
        };
        if (winner.ReasoningText is { Length: > 0 } reasoning && result["choices"]?[0]?["message"] is JsonObject message)
            message["reasoning_content"] = reasoning.ToString();
        winner.Outcome.DurationMilliseconds = winner.Stopwatch.ElapsedMilliseconds;
        return result.ToJsonString();
    }

    private static async Task WriteErrorAsync(HttpContext context, int statusCode, string message, string code, string? parameter = null)
    {
        context.Response.StatusCode = statusCode;
        await Results.Json(OpenAiApiErrorResponse.Create(message, code, param: parameter), statusCode: statusCode)
            .ExecuteAsync(context)
            .ConfigureAwait(false);
    }

    private sealed record PreparedCandidate(
        RaceCandidate RaceCandidate,
        Provider Provider,
        string ApiKey,
        string RequestJson,
        IReadOnlyDictionary<string, string>? Headers,
        string? ProviderCredentialId = null,
        int? ProviderCredentialRevision = null,
        string? DefaultEffort = null);

    /// <summary>Mutable outcome container filled while a candidate runs. Defaults: no HTTP response (0), not cancelled, unknown tokens.</summary>
    private sealed class CandidateOutcome
    {
        public int StatusCode { get; set; }

        public bool WasCancelled { get; set; }

        public bool ResponseTooLarge { get; set; }

        public UsageTokens Tokens { get; set; } = UsageTokens.Unknown;

        public long? TimeToFirstMeaningfulOutputMilliseconds { get; set; }

        public long DurationMilliseconds { get; set; }
        public string? FailureReason { get; set; }
    }

    private sealed record CandidateSession(PreparedCandidate Candidate, CancellationTokenSource Cancellation, CandidateOutcome Outcome, Stopwatch Stopwatch, CancellationToken ClientToken)
    {
        public RaceCandidateTransport.RaceCandidateResponse? TransportResponse { get; set; }
        public UpstreamTimeoutScope ProviderTimeout { get; set; }
        public IDisposable? GateLease { get; set; }
    }

    private sealed class RaceWinner : IAsyncDisposable
    {
        private int _disposed;
        private RaceWinner(
            PreparedCandidate candidate,
            bool isStreaming,
            string? completedBody,
            UpstreamResponse? response,
            IAsyncEnumerator<ServerSentEvent>? streamEnumerator,
            IReadOnlyList<ServerSentEvent>? bufferedEvents,
            CandidateOutcome outcome,
            Stopwatch stopwatch)
        {
            Candidate = candidate;
            IsStreaming = isStreaming;
            CompletedBody = completedBody;
            Response = response;
            StreamEnumerator = streamEnumerator;
            BufferedEvents = bufferedEvents ?? Array.Empty<ServerSentEvent>();
            Outcome = outcome;
            Stopwatch = stopwatch;
        }

        public PreparedCandidate Candidate { get; }

        public bool IsStreaming { get; set; }

        public string? CompletedBody { get; set; }

        public UpstreamResponse? Response { get; }

        public IAsyncEnumerator<ServerSentEvent>? StreamEnumerator { get; }

        public IReadOnlyList<ServerSentEvent> BufferedEvents { get; }

        public CandidateOutcome Outcome { get; }

        public Stopwatch Stopwatch { get; }

        public StringBuilder? ReasoningText { get; set; }

        public List<string>? ReasoningToolCallIds { get; set; }

        public static RaceWinner ForComplete(PreparedCandidate candidate, string body, CandidateOutcome outcome, Stopwatch stopwatch)
            => new(candidate, false, body, null, null, null, outcome, stopwatch);

        public static RaceWinner ForStream(
            PreparedCandidate candidate,
            UpstreamResponse response,
            IAsyncEnumerator<ServerSentEvent> streamEnumerator,
            IReadOnlyList<ServerSentEvent> bufferedEvents,
            CandidateOutcome outcome,
            Stopwatch stopwatch)
            => new(candidate, true, null, response, streamEnumerator, bufferedEvents, outcome, stopwatch);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                if (StreamEnumerator is not null)
                    await StreamEnumerator.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (Response is not null)
                    await Response.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
