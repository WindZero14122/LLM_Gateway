using System.Diagnostics;
using LLMGateway.Core;
using LLMGateway.Server.Testing;

namespace LLMGateway.Server;

/// <summary>
/// Shared provider concurrency admission helper wrapping <see cref="TestConcurrencyGate"/>
/// with queue-depth bounding, diagnostic latency tracking, and HTTP 429 reporting.
/// </summary>
internal static class ProviderAdmissionGate
{
    internal const int MaxQueuedRequestsPerProvider = 8;

    public static async Task<IDisposable?> AcquireOrRejectOpenAiAsync(
        HttpContext context,
        Provider provider,
        TestConcurrencyGate gate)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(gate);

        var (lease, queueFull) = await TryAcquireAsync(
            provider,
            gate,
            context.RequestAborted,
            recordDiagnostics: true).ConfigureAwait(false);
        if (queueFull)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await Results.Json(
                    OpenAiApiErrorResponse.Create(
                        "The provider request queue is full. Try again after an active request finishes.",
                        "provider_queue_full"),
                    statusCode: StatusCodes.Status429TooManyRequests)
                .ExecuteAsync(context)
                .ConfigureAwait(false);
            return null;
        }

        return lease;
    }

    public static async Task<(IDisposable? Lease, bool QueueFull)> TryAcquireAsync(
        Provider provider,
        TestConcurrencyGate gate,
        CancellationToken cancellationToken,
        bool recordDiagnostics = false)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(gate);

        var queueStarted = recordDiagnostics ? Stopwatch.GetTimestamp() : 0L;
        try
        {
            var acquisition = gate.TryAcquireAsync(
                provider.Id,
                provider.TestConcurrency,
                MaxQueuedRequestsPerProvider,
                cancellationToken);
            if (acquisition is null)
            {
                return (null, true);
            }

            var lease = await acquisition.ConfigureAwait(false);
            if (!cancellationToken.IsCancellationRequested)
            {
                return (lease, false);
            }

            lease.Dispose();
            return (null, false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (null, false);
        }
        finally
        {
            if (recordDiagnostics)
            {
                Diagnostics.DiagnosticSession.Current?.Set(
                    "gateway.provider_queue_ms",
                    (long)Stopwatch.GetElapsedTime(queueStarted).TotalMilliseconds);
            }
        }
    }
}
