namespace LLMGateway.Core;

/// <summary>Shared type classification; each destination decides how to represent the item.</summary>
public static class ResponsesReplayItemPolicy
{
    public static bool IsToolSearchItem(string? type)
        => string.Equals(type, "tool_search_call", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(type, "tool_search_output", StringComparison.OrdinalIgnoreCase);
}
