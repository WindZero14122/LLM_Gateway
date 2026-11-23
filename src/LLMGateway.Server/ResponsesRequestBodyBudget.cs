using System.Text;
using LLMGateway.Core;

namespace LLMGateway.Server;

/// <summary>Byte budgets for the Responses request body and serialized upstream payloads.</summary>
internal static class ResponsesRequestBodyBudget
{
    internal const long OrdinaryLimitBytes = 20L * 1024 * 1024;
    internal const long CodexLimitBytes = 64L * 1024 * 1024;

    internal static long GetIngressLimit(bool authenticatedCodexClient)
        => authenticatedCodexClient ? CodexLimitBytes : OrdinaryLimitBytes;

    internal static long GetRoutedLimit(bool authenticatedCodexClient, ProviderKind providerKind)
        => authenticatedCodexClient && providerKind == ProviderKind.CodexOAuth
            ? CodexLimitBytes
            : OrdinaryLimitBytes;

    internal static long GetUtf8ByteCount(string value)
        => Encoding.UTF8.GetByteCount(value);

    internal static RequestBodyTooLargeException CreateSerializedBodyTooLargeException(
        long observedBytes,
        long maxBytes = CodexLimitBytes)
        => new(maxBytes, Math.Max(observedBytes, maxBytes + 1),
            RequestBodyTooLargeFailurePhase.SerializedBody);

    internal static RequestBodyTooLargeException CreateRoutedBodyTooLargeException(
        long observedBytes,
        long maxBytes)
        => new(maxBytes, Math.Max(observedBytes, maxBytes + 1),
            RequestBodyTooLargeFailurePhase.RequestBody);
}
