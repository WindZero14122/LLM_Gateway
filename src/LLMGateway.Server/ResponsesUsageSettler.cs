using System.Diagnostics;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Server.Acp;
using LLMGateway.Server.Diagnostics;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Server;

/// <summary>
/// Merges OAuth/ACP/native captures, resolves final status and attempts, and
/// persists the immutable ledger record for Responses API executions.
/// </summary>
internal static class ResponsesUsageSettler
{
    public static async Task SettleAsync(
        HttpContext context,
        ILogger logger,
        IUsageLedger usageLedger,
        string requestId,
        DateTimeOffset startedAt,
        Stopwatch stopwatch,
        long? directExecutionStarted,
        string publicModelId,
        bool requestWasStreaming,
        Provider? selectedProvider,
        ProviderModel? selectedProviderModel,
        ResponsesEndpoint.UsageCapture usageCapture,
        CodexExecutionCapture? codexExecutionCapture,
        AntigravityExecutionCapture? antigravityExecutionCapture,
        AcpExecutionCapture? acpExecutionCapture,
        int? compactionAttemptStatus,
        bool compactionLocalFallback,
        bool compactionDelivered,
        bool upstreamResponseTooLarge,
        bool rejectedByProviderAdmission,
        bool rejectedByToolOutputValidation)
    {
        if (context.Items.TryGetValue(typeof(RaceResponsesRelay.NativeRaceExecution), out var nativeResult)
            && nativeResult is RaceResponsesRelay.NativeRaceExecution native)
        {
            selectedProvider = native.Provider;
            selectedProviderModel = native.Model;
            usageCapture = native.Usage;
            codexExecutionCapture = native.Capture;
        }

        MergeOAuthCapture(usageCapture, (IOAuthExecutionCapture?)codexExecutionCapture ?? antigravityExecutionCapture);
        if (acpExecutionCapture is not null)
        {
            usageCapture.Tokens = acpExecutionCapture.Tokens;
            usageCapture.TimeToFirstMeaningfulOutputMilliseconds = acpExecutionCapture.TimeToFirstMeaningfulOutputMilliseconds;
            usageCapture.FailureReason ??= acpExecutionCapture.FailureCode;
        }

        var acpBeforePrompt = selectedProvider?.Kind == ProviderKind.AcpAgent && acpExecutionCapture?.PromptSent != true;
        var statusCode = ResolveStatusCode(
            context,
            usageCapture,
            acpExecutionCapture,
            compactionDelivered,
            upstreamResponseTooLarge);
        var attemptStatus = compactionAttemptStatus ?? statusCode;
        try
        {
            var attemptDuration = directExecutionStarted is long timestamp
                ? (long)Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds
                : stopwatch.ElapsedMilliseconds;
            var attempts = BuildAttempts(
                context,
                selectedProvider,
                selectedProviderModel,
                usageCapture,
                codexExecutionCapture,
                antigravityExecutionCapture,
                acpExecutionCapture,
                acpBeforePrompt,
                rejectedByProviderAdmission,
                rejectedByToolOutputValidation,
                statusCode,
                attemptStatus,
                attemptDuration,
                compactionLocalFallback);
            var finalStatus = statusCode == StatusCodes.Status499ClientClosedRequest
                ? LogicalRequestStatus.Cancelled
                : statusCode is >= 200 and < 300
                    ? LogicalRequestStatus.Succeeded
                    : rejectedByProviderAdmission || acpBeforePrompt || selectedProvider is null
                        ? LogicalRequestStatus.Rejected
                        : LogicalRequestStatus.Failed;

            // Race responses are already accounted for by RaceExecutionService.
            // Its synthetic request shares this TraceIdentifier; writing this
            // fallback record would erase the real attempts in SQLite.
            if (!context.Items.ContainsKey(RaceExecutionService.UsageRecordedItemKey))
            {
                DiagnosticSession.Current?.CaptureUsage(attempts);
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

    private static void MergeOAuthCapture(
        ResponsesEndpoint.UsageCapture usageCapture,
        IOAuthExecutionCapture? capture)
    {
        if (capture is null)
        {
            return;
        }

        if (usageCapture.Tokens == UsageTokens.Unknown && capture.Tokens != UsageTokens.Unknown)
        {
            usageCapture.Tokens = capture.Tokens;
        }

        usageCapture.OAuthAccountScopeKey ??= capture.OAuthAccountScopeKey;
        if (capture.ProtocolFailed)
        {
            usageCapture.TransportFailureCode = StatusCodes.Status502BadGateway;
        }

        usageCapture.Attempts = capture.Attempts.Attempts;
        usageCapture.FailureReason ??= capture.FailureReason;
        usageCapture.TimeToFirstMeaningfulOutputMilliseconds ??= capture.TimeToFirstMeaningfulOutputMilliseconds;
    }

    private static int ResolveStatusCode(
        HttpContext context,
        ResponsesEndpoint.UsageCapture usageCapture,
        AcpExecutionCapture? acpExecutionCapture,
        bool compactionDelivered,
        bool upstreamResponseTooLarge)
    {
        if (compactionDelivered || acpExecutionCapture is { Completed: true })
        {
            return StatusCodes.Status200OK;
        }

        if (upstreamResponseTooLarge)
        {
            return StatusCodes.Status502BadGateway;
        }

        if (usageCapture.Delivery is { } delivery)
        {
            return delivery.ResolveStatus(
                context.Response.StatusCode,
                context.RequestAborted.IsCancellationRequested,
                usageCapture.TransportFailureCode);
        }

        if (usageCapture.TransportFailureCode is { } transportFailure)
        {
            return transportFailure;
        }

        if (context.RequestAborted.IsCancellationRequested && context.Response.StatusCode is < 400)
        {
            return StatusCodes.Status499ClientClosedRequest;
        }

        return context.Response.StatusCode == 0
            ? StatusCodes.Status500InternalServerError
            : context.Response.StatusCode;
    }

    private static IReadOnlyList<UsageAttempt> BuildAttempts(
        HttpContext context,
        Provider? selectedProvider,
        ProviderModel? selectedProviderModel,
        ResponsesEndpoint.UsageCapture usageCapture,
        CodexExecutionCapture? codexExecutionCapture,
        AntigravityExecutionCapture? antigravityExecutionCapture,
        AcpExecutionCapture? acpExecutionCapture,
        bool acpBeforePrompt,
        bool rejectedByProviderAdmission,
        bool rejectedByToolOutputValidation,
        int statusCode,
        int attemptStatus,
        long attemptDuration,
        bool compactionLocalFallback)
    {
        IReadOnlyList<UsageAttempt> attempts;
        var upstreamAttemptRecorded = usageCapture.Attempts is { Count: > 0 } ||
            usageCapture.AttemptCollector?.Attempts.Count > 0 ||
            codexExecutionCapture?.UpstreamRequestSent == true ||
            antigravityExecutionCapture?.Attempts.Attempts.Count > 0 ||
            acpExecutionCapture?.PromptSent == true;
        if (rejectedByProviderAdmission ||
            rejectedByToolOutputValidation ||
            acpBeforePrompt ||
            selectedProvider is null ||
            selectedProviderModel is null ||
            context.Items.ContainsKey(typeof(ResponsesRequestBodyBudget)) ||
            (codexExecutionCapture is { UpstreamRequestSent: false } &&
             usageCapture.Attempts is not { Count: > 0 }) ||
            (statusCode == StatusCodes.Status500InternalServerError && !upstreamAttemptRecorded))
        {
            attempts = Array.Empty<UsageAttempt>();
        }
        else if (codexExecutionCapture is { UpstreamRequestSent: true })
        {
            attempts = CodexUsageAttemptMapper.Map(
                selectedProvider.Id,
                selectedProviderModel.Id,
                selectedProviderModel.ModelId,
                attemptStatus,
                statusCode == StatusCodes.Status499ClientClosedRequest,
                usageCapture.Tokens,
                usageCapture.TimeToFirstMeaningfulOutputMilliseconds,
                attemptDuration,
                selectedProviderModel.Pricing,
                usageCapture.Attempts ?? [],
                usageCapture.FailureReason,
                usageCapture.OAuthAccountScopeKey);
        }
        else if (antigravityExecutionCapture is not null)
        {
            attempts = AntigravityUsageAttemptMapper.Map(
                selectedProvider.Id,
                selectedProviderModel.Id,
                selectedProviderModel.ModelId,
                attemptStatus,
                statusCode == StatusCodes.Status499ClientClosedRequest,
                usageCapture.Tokens,
                usageCapture.TimeToFirstMeaningfulOutputMilliseconds,
                attemptDuration,
                selectedProviderModel.Pricing,
                usageCapture.Attempts ?? [],
                usageCapture.FailureReason,
                usageCapture.OAuthAccountScopeKey);
        }
        else
        {
            attempts = CodexUsageAttemptMapper.Map(
                selectedProvider.Id,
                selectedProviderModel.Id,
                selectedProviderModel.ModelId,
                attemptStatus,
                statusCode == StatusCodes.Status499ClientClosedRequest,
                usageCapture.Tokens,
                usageCapture.TimeToFirstMeaningfulOutputMilliseconds,
                attemptDuration,
                selectedProviderModel.Pricing,
                usageCapture.Attempts ?? [],
                usageCapture.FailureReason,
                usageCapture.OAuthAccountScopeKey);
        }

        if (selectedProvider is { } provider)
        {
            if (provider.Kind == ProviderKind.CodexOAuth && codexExecutionCapture is { UpstreamRequestSent: true } capture)
            {
                attempts = CodexUsageAttemptMapper.ApplyObservedServiceTiers(
                    attempts,
                    capture.RequestedServiceTier,
                    compactionLocalFallback || capture.ProtocolFailed ? null : usageCapture.Delivery?.ReportedServiceTier);
            }

            attempts = CodexUsageAttemptMapper.ApplyVerifiedAutoReviewLocalAccounting(
                provider.Kind, codexExecutionCapture, attempts);
        }

        return compactionLocalFallback
            ? attempts.Select(static attempt => attempt with { IsWinner = false }).ToArray()
            : attempts;
    }
}
