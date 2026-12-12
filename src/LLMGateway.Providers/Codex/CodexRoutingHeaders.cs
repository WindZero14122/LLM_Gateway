using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Providers.Codex;

/// <summary>End-to-end Codex routing fields that never replace gateway-managed headers.</summary>
public static class CodexRoutingHeaders
{
    public static IReadOnlyList<string> Names { get; } = Array.AsReadOnly<string>(
    [
        "x-codex-turn-state",
        "thread-id",
        "x-client-request-id",
        "x-codex-turn-metadata",
        "x-codex-window-id",
        "x-codex-parent-thread-id",
        "x-codex-beta-features"
    ]);

    public static bool IsAllowed(string name) => Names.Contains(name, StringComparer.OrdinalIgnoreCase);

    // Opaque routing values may contain ordinary spaces (for example, JSON metadata).
    // Reject controls and values the default HTTP transport cannot encode.
    public static bool IsValidValue(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.All(static ch => ch is >= ' ' and <= '~');

    public static string ResolveSessionId(string rawJson, string? sessionId)
        => IsValidValue(sessionId) && sessionId!.Trim().Length <= 512
            ? sessionId.Trim()
            : CodexSessionAffinity.Resolve(rawJson) is { } fromBody && IsValidValue(fromBody)
                ? fromBody
                : Guid.NewGuid().ToString("D");

    public static string ResolveSessionId(JsonElement root, string? sessionId)
        => IsValidValue(sessionId) && sessionId!.Trim().Length <= 512
            ? sessionId.Trim()
            : CodexSessionAffinity.Resolve(root) is { } fromBody && IsValidValue(fromBody)
                ? fromBody
                : Guid.NewGuid().ToString("D");

    public static IReadOnlyDictionary<string, string>? Snapshot(IReadOnlyDictionary<string, string>? source)
    {
        if (source is null || source.Count == 0) return null;

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in source)
        {
            if (IsAllowed(name) && IsValidValue(value))
                result.TryAdd(name, value);
        }

        return result.Count == 0 ? null : result;
    }
}
