using System.Diagnostics;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Providers;
using LLMGateway.Server.Testing;

namespace LLMGateway.Server;

/// <summary>
/// Executes an explicitly configured race model. Candidates are all launched
/// in parallel; the first one to produce meaningful transferable output wins,
/// then all losing requests are cancelled. A winner is never switched later.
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
    DeepSeekReasoningCache? deepSeekReasoningCache = null)
{
    private readonly GatewayCatalog _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    private readonly IProviderCredentialResolver _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    private readonly IUpstreamClient _upstreamClient = upstreamClient ?? throw new ArgumentNullException(nameof(upstreamClient));
    private readonly IMeaningfulOutputDetector _meaningfulOutputDetector = meaningfulOutputDetector ?? throw new ArgumentNullException(nameof(meaningfulOutputDetector));
    private readonly IAuditSink _auditSink = auditSink ?? throw new ArgumentNullException(nameof(auditSink));
    private readonly IUsageLedger _usageLedger = usageLedger ?? throw new ArgumentNullException(nameof(usageLedger));
    // 竞争候选复用按 Provider 的并发闸门（与测试中心同一套），防止大池 + 高 QPS 打爆上游。
    private readonly TestConcurrencyGate _concurrencyGate = concurrencyGate ?? throw new ArgumentNullException(nameof(concurrencyGate));
    private readonly GatewayRuntimeConfiguration? _runtimeConfiguration = runtimeConfiguration;
    private readonly DeepSeekReasoningCache _deepSeekReasoningCache = deepSeekReasoningCache ?? new DeepSeekReasoningCache();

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
        var selection = new RaceCandidateSelector().Select(raceModel.RaceConfig, requirements, _catalog);
        var prepared = PrepareCandidates(selection.Candidates, rawJson, context.Request.Headers, requestId);
        if (prepared.Count == 0)
        {
            await RecordRejectedAsync(raceModel, isStreaming, startedAt, stopwatch, requestId, StatusCodes.Status422UnprocessableEntity).ConfigureAwait(false);
            await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity, "No enabled race candidate can satisfy this request.", "no_eligible_race_candidate", "model").ConfigureAwait(false);
            return;
        }

        var winnerSource = new TaskCompletionSource<RaceWinner>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var clientCancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var sessions = prepared.Select(candidate => new CandidateSession(
            candidate,
            CancellationTokenSource.CreateLinkedTokenSource(clientCancellation.Token),
            new CandidateOutcome(),
            Stopwatch.StartNew())).ToArray();
        var candidateTasks = sessions.Select(session => RunToFirstMeaningfulOutputAsync(session, isStreaming, winnerSource)).ToArray();

        RaceWinner? winner = null;
        var clientCancelled = context.RequestAborted.IsCancellationRequested;
        var outputFailed = false;
        try
        {
            var allCandidates = Task.WhenAll(candidateTasks);
            await Task.WhenAny(winnerSource.Task, allCandidates).ConfigureAwait(false);
            if (winnerSource.Task.IsCompletedSuccessfully)
            {
                winner = await winnerSource.Task.ConfigureAwait(false);
            }
            else
            {
                await allCandidates.ConfigureAwait(false);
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
            }

            if (winner.IsStreaming)
            {
                var responseBody = await CopyWinningStreamAsync(context, winner, context.RequestAborted).ConfigureAwait(false);
                winner.Outcome.DurationMilliseconds = winner.Stopwatch.ElapsedMilliseconds;
                if (_runtimeConfiguration?.DetailedRequestLoggingEnabled == true)
                {
                    await DetailedBodyLogger.WriteAsync(
                        raceModel.PublicModelId,
                        winner.Candidate.Provider.Id,
                        winner.Candidate.RaceCandidate.UpstreamModelId,
                        rawJson,
                        winner.Outcome.StatusCode,
                        true,
                        responseBody,
                        context.RequestAborted).ConfigureAwait(false);
                }
            }
            else
            {
                if (winner.ReasoningText is not null && winner.ReasoningToolCallIds is not null)
                {
                    _deepSeekReasoningCache.Remember(
                        winner.Candidate.Provider.Id,
                        winner.ReasoningToolCallIds,
                        winner.ReasoningText.ToString());
                }

                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(winner.CompletedBody!, context.RequestAborted).ConfigureAwait(false);
                if (_runtimeConfiguration?.DetailedRequestLoggingEnabled == true)
                {
                    await DetailedBodyLogger.WriteAsync(
                        raceModel.PublicModelId,
                        winner.Candidate.Provider.Id,
                        winner.Candidate.RaceCandidate.UpstreamModelId,
                        rawJson,
                        winner.Outcome.StatusCode,
                        false,
                        winner.CompletedBody,
                        context.RequestAborted).ConfigureAwait(false);
                }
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
            if (!context.Response.HasStarted)
            {
                await WriteErrorAsync(context, StatusCodes.Status502BadGateway,
                    "The upstream provider response exceeds the 20 MiB gateway limit.", "upstream_response_too_large").ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            clientCancelled = true;
            // The client chose to close the connection. There is no response
            // left to write, but the independent usage record is still kept.
        }
        finally
        {
            clientCancelled |= context.RequestAborted.IsCancellationRequested;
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
                    session.Cancellation.Dispose();
                }
            }

            if (winner is not null)
            {
                await winner.DisposeAsync().ConfigureAwait(false);
            }

            await RecordUsageAsync(winner, sessions, raceModel, isStreaming, startedAt, stopwatch, requestId, clientCancelled, outputFailed).ConfigureAwait(false);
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
        bool outputFailed)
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
        var attempts = sessions.Select(session =>
        {
            var isWinner = winner is not null && ReferenceEquals(session.Candidate, winner.Candidate);
            var pricing = session.Candidate.RaceCandidate.ProviderModel.Pricing;
            var cost = CostCalculator.Calculate(session.Outcome.Tokens, pricing);
            return new UsageAttempt(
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
                ToPriceSnapshot(pricing),
                cost?.CostSource);
        }).ToArray();

        try
        {
            await _usageLedger.RecordAsync(new UsageRecord(
                requestId,
                startedAt,
                raceModel.PublicModelId,
                isStreaming,
                finalStatusCode,
                stopwatch.ElapsedMilliseconds,
                attempts,
                finalStatus), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Usage recording must never break the already produced response.
            try
            {
                _auditSink.Record(new AuditEvent(DateTimeOffset.UtcNow, "usage.record.failed", null, requestId, null, stopwatch.ElapsedMilliseconds, "usage_record_failed"));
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

    private static UsagePriceSnapshot? ToPriceSnapshot(ProviderModelPricing? pricing)
        => pricing is null
            ? null
            : new UsagePriceSnapshot(
                pricing.InputPerMillionTokens,
                pricing.CachedReadPerMillionTokens,
                pricing.CacheWritePerMillionTokens,
                pricing.OutputPerMillionTokens,
                pricing.Currency);

    private List<PreparedCandidate> PrepareCandidates(
        IEnumerable<RaceCandidate> candidates,
        string rawJson,
        IHeaderDictionary incomingHeaders,
        string requestId)
    {
        var prepared = new List<PreparedCandidate>();
        foreach (var candidate in candidates)
        {
            var provider = _catalog.FindProviderById(candidate.ProviderModel.ProviderId);
            if (provider is null || !provider.IsEnabled)
            {
                continue;
            }

            try
            {
                var apiKey = _configuration.GetProviderApiKey(provider.Id);
                var requestJson = OpenAiRequestJson.ReplaceModelId(rawJson, candidate.UpstreamModelId);
                // 竞投成员同样可能是 DeepSeek 官方源：工具循环的 reasoning_content 也要补齐，
                // 否则该成员必然 400，等于白占一个候选位。
                if (_runtimeConfiguration is { } runtime &&
                    DeepSeekThinkingReplay.IsDeepSeekHost(provider.BaseUrl, runtime.ThinkingReplayHosts) &&
                    DeepSeekThinkingReplay.NeedsReplay(requestJson))
                {
                    var providerId = provider.Id;
                    requestJson = DeepSeekThinkingReplay.Apply(
                        requestJson,
                        toolCallId => _deepSeekReasoningCache.TryGetReasoning(providerId, toolCallId));
                }

                requestJson = ProviderUpstreamRequestFactory.AdaptChatRequest(provider, requestJson);
                var providerHeaders = ProviderUpstreamRequestFactory.OpenCodeHeaders(provider, incomingHeaders, requestId, requestJson);
                prepared.Add(new PreparedCandidate(candidate, provider, apiKey, requestJson, providerHeaders));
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
        TaskCompletionSource<RaceWinner> winnerSource)
    {
        UpstreamResponse? response = null;
        IAsyncEnumerator<ServerSentEvent>? enumerator = null;
        CancellationTokenSource? providerTimeout = null;
        IDisposable? gateLease = null;
        try
        {
            var requestCancellationToken = session.Cancellation.Token;
            if (UpstreamRequestTimeoutPolicy.ResolveSeconds(session.Candidate.Provider) is int timeoutSeconds)
            {
                providerTimeout = CancellationTokenSource.CreateLinkedTokenSource(session.Cancellation.Token);
                providerTimeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                requestCancellationToken = providerTimeout.Token;
            }

            // 候选请求遵循该 Provider 的并发上限，避免大池高并发打爆上游。
            gateLease = await _concurrencyGate.AcquireAsync(
                session.Candidate.Provider.Id,
                session.Candidate.Provider.TestConcurrency,
                requestCancellationToken).ConfigureAwait(false);

            response = await _upstreamClient.SendAsync(
                new UpstreamRequest(
                    ProviderUpstreamRequestFactory.ChatCompletionsEndpoint(session.Candidate.Provider),
                    session.Candidate.ApiKey,
                    session.Candidate.RequestJson,
                    isStreaming,
                    session.Candidate.Headers),
                requestCancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                session.Outcome.StatusCode = (int)response.StatusCode;
                return;
            }

            session.Outcome.StatusCode = StatusCodes.Status200OK;
            var reasoningEnabled = _runtimeConfiguration is { } runtimeConfiguration &&
                                    DeepSeekThinkingReplay.IsDeepSeekHost(session.Candidate.Provider.BaseUrl, runtimeConfiguration.ThinkingReplayHosts);
            if (!isStreaming)
            {
                var body = await UpstreamResponseReader.ReadUtf8StringAsync(response.Content, requestCancellationToken).ConfigureAwait(false);
                body = ProviderUpstreamRequestFactory.AdaptChatResponse(session.Candidate.Provider, body);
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

                    winnerSource.TrySetResult(completeWinner);
                }

                return;
            }

            var stream = await response.OpenStreamAsync(requestCancellationToken).ConfigureAwait(false);
            enumerator = ServerSentEvents.ReadAsync(stream, requestCancellationToken).GetAsyncEnumerator(requestCancellationToken);
            var buffered = new List<ServerSentEvent>();
            var reasoningText = reasoningEnabled ? new StringBuilder() : null;
            var reasoningToolCallIds = reasoningEnabled ? new List<string>() : null;
            while (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                var @event = enumerator.Current with
                {
                    Data = ProviderUpstreamRequestFactory.AdaptChatStreamingData(
                        session.Candidate.Provider,
                        enumerator.Current.Data)
                };
                buffered.Add(@event);
                if (reasoningText is not null && reasoningToolCallIds is not null)
                {
                    DeepSeekReasoningReader.ReadChunk(@event.Data, reasoningText, reasoningToolCallIds);
                }

                var candidateTokens = OpenAiUsageParser.Parse(@event.Data);
                if (HasUsage(candidateTokens))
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

                if (winnerSource.TrySetResult(winner))
                {
                    response = null;
                    enumerator = null;
                }
                else
                {
                    await winner.DisposeAsync().ConfigureAwait(false);
                }

                return;
            }
        }
        catch (OperationCanceledException) when (providerTimeout?.IsCancellationRequested == true && !session.Cancellation.IsCancellationRequested)
        {
            // A provider-specific timeout is an upstream failure, not a client
            // cancellation. Preserve it in the attempt ledger for diagnosis.
            session.Outcome.StatusCode = StatusCodes.Status504GatewayTimeout;
            session.Outcome.WasCancelled = false;
        }
        catch (OperationCanceledException)
        {
            // Expected for candidates that lost the race or when the client left.
            session.Outcome.WasCancelled = true;
            if (session.Outcome.StatusCode == 0)
            {
                session.Outcome.StatusCode = StatusCodes.Status499ClientClosedRequest;
            }
        }
        catch (UpstreamResponseTooLargeException)
        {
            session.Outcome.StatusCode = StatusCodes.Status502BadGateway;
            session.Outcome.ResponseTooLarge = true;
        }
        catch (Exception)
        {
            // Failure is aggregated at the race-model level. Never leak the
            // upstream body or credential details through the gateway response.
            if (session.Outcome.StatusCode == 0)
            {
                session.Outcome.StatusCode = StatusCodes.Status502BadGateway;
            }
        }
        finally
        {
            session.Outcome.DurationMilliseconds = session.Stopwatch.ElapsedMilliseconds;
            if (enumerator is not null)
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }

            if (response is not null)
            {
                await response.DisposeAsync().ConfigureAwait(false);
            }

            gateLease?.Dispose();
            providerTimeout?.Dispose();
        }
    }

    private async Task<string> CopyWinningStreamAsync(HttpContext context, RaceWinner winner, CancellationToken cancellationToken)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false), leaveOpen: true);
        var bodyLog = new StringBuilder(64 * 1024);

        foreach (var @event in winner.BufferedEvents)
        {
            AppendBodyLog(bodyLog, @event);
            await WriteEventAsync(writer, @event, cancellationToken).ConfigureAwait(false);
        }

        var enumerator = winner.StreamEnumerator!;
        while (await enumerator.MoveNextAsync().ConfigureAwait(false))
        {
            var @event = enumerator.Current with
            {
                Data = ProviderUpstreamRequestFactory.AdaptChatStreamingData(
                    winner.Candidate.Provider,
                    enumerator.Current.Data)
            };
            if (winner.ReasoningText is not null && winner.ReasoningToolCallIds is not null)
            {
                DeepSeekReasoningReader.ReadChunk(@event.Data, winner.ReasoningText, winner.ReasoningToolCallIds);
            }

            var candidateTokens = OpenAiUsageParser.Parse(@event.Data);
            if (HasUsage(candidateTokens))
            {
                winner.Outcome.Tokens = candidateTokens;
            }

            AppendBodyLog(bodyLog, @event);
            await WriteEventAsync(writer, @event, cancellationToken).ConfigureAwait(false);
        }

        if (winner.ReasoningText is not null && winner.ReasoningToolCallIds is not null)
        {
            _deepSeekReasoningCache.Remember(
                winner.Candidate.Provider.Id,
                winner.ReasoningToolCallIds,
                winner.ReasoningText.ToString());
        }

        return bodyLog.ToString();
    }

    private static void AppendBodyLog(StringBuilder bodyLog, ServerSentEvent @event)
    {
        const int maxLogChars = 1_000_000;
        if (bodyLog.Length >= maxLogChars)
        {
            return;
        }

        var eventText = new StringBuilder();
        if (!string.IsNullOrEmpty(@event.Event))
        {
            eventText.Append("event: ").Append(@event.Event).Append('\n');
        }

        if (!string.IsNullOrEmpty(@event.Id))
        {
            eventText.Append("id: ").Append(@event.Id).Append('\n');
        }

        eventText.Append("data: ").Append(@event.Data).Append("\n\n");
        var remaining = maxLogChars - bodyLog.Length;
        bodyLog.Append(eventText.ToString(), 0, Math.Min(remaining, eventText.Length));
    }

    private static bool HasUsage(UsageTokens tokens)
        => tokens.InputTokens is not null || tokens.CachedReadTokens is not null || tokens.CacheWriteTokens is not null ||
           tokens.OutputTokens is not null || tokens.ReasoningTokens is not null || tokens.TotalTokens is not null;


    private static async Task WriteEventAsync(StreamWriter writer, ServerSentEvent @event, CancellationToken cancellationToken)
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
        IReadOnlyDictionary<string, string>? Headers);

    /// <summary>Mutable outcome container filled while a candidate runs. Defaults: no HTTP response (0), not cancelled, unknown tokens.</summary>
    private sealed class CandidateOutcome
    {
        public int StatusCode { get; set; }

        public bool WasCancelled { get; set; }

        public bool ResponseTooLarge { get; set; }

        public UsageTokens Tokens { get; set; } = UsageTokens.Unknown;

        public long? TimeToFirstMeaningfulOutputMilliseconds { get; set; }

        public long DurationMilliseconds { get; set; }
    }

    private sealed record CandidateSession(PreparedCandidate Candidate, CancellationTokenSource Cancellation, CandidateOutcome Outcome, Stopwatch Stopwatch);

    private sealed class RaceWinner : IAsyncDisposable
    {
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

        public bool IsStreaming { get; }

        public string? CompletedBody { get; }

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
            if (StreamEnumerator is not null)
            {
                await StreamEnumerator.DisposeAsync().ConfigureAwait(false);
            }

            if (Response is not null)
            {
                await Response.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
