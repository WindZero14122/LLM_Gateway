using System.Text.Json;

namespace LLMGateway.Server;

/// <summary>
/// Completed response data observed from bytes successfully delivered to a
/// downstream client. The elements are clones and remain valid after parsing.
/// </summary>
internal sealed record ResponsesReplaySnapshot(
    JsonElement CompletedResponse,
    IReadOnlyList<JsonElement> StreamedOutputItems,
    bool Streaming);
