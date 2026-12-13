using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Providers.Antigravity;

namespace LLMGateway.Server;

/// <summary>
/// A trusted, request-local override for reusable pools. Defaults are applied only after
/// candidate selection so unsupported members remain available as ordinary fallbacks.
/// </summary>
internal sealed record RequestReasoningDefault(ReasoningEffort? Effort)
{
    public static string? Resolve(ReasoningEffort? configured, ProviderModel model, ProviderKind kind,
        string? upstreamModelId = null)
    {
        if (ReasoningDefaults.Normalize(configured) is not { } effort ||
            model.Capabilities.GetState(Capability.Reasoning) == CapabilityState.Unsupported)
            return null;

        // Explicit declarations and provider-specific ladders take precedence. If there is
        // no declared ladder, allow the operator's choice rather than guessing a lower tier.
        if (model.ReasoningEfforts is { Count: > 0 } levels && !levels.Contains(effort))
            return null;
        // Argon rejects higher tiers even for manually added models with no ladder.
        if (kind == ProviderKind.AntigravityOAuth &&
            effort is not (ReasoningEffort.Low or ReasoningEffort.Medium or ReasoningEffort.High) &&
            AntigravityRequestAdapter.IsArgonModel(upstreamModelId ?? model.ModelId))
            return null;
        var providerLevels = ModelCapabilityEditorDefaults.GetProviderReasoningEfforts(kind);
        return providerLevels is { Count: > 0 } && !providerLevels.Contains(effort)
            ? null : effort.ToString().ToLowerInvariant();
    }

    public static bool HasExplicitControl(JsonElement request)
        => request.TryGetProperty("reasoning_effort", out _) ||
           request.TryGetProperty("reasoning_mode", out _) ||
           request.TryGetProperty("thinking", out _) ||
           request.TryGetProperty("enable_thinking", out _) ||
           (request.TryGetProperty("reasoning", out var reasoning) &&
            (reasoning.ValueKind != JsonValueKind.Object || reasoning.TryGetProperty("effort", out _) ||
             reasoning.TryGetProperty("mode", out _) || reasoning.TryGetProperty("enabled", out _)));

    // Native Codex continuations can retain a configuration_update item rather
    // than projecting it to top-level reasoning.effort as the Chat adapter does.
    public static bool HasResponsesControl(JsonElement request)
        => HasExplicitControl(request) ||
           (request.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Array &&
            input.EnumerateArray().Any(static item => item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                type.ValueEquals("configuration_update")));

    public static string Apply(string json, string? wireEffort, bool responses = false)
    {
        if (wireEffort is null) return json;
        using var document = JsonDocument.Parse(json);
        if (responses ? HasResponsesControl(document.RootElement) : HasExplicitControl(document.RootElement))
            return json;
        var request = JsonNode.Parse(json)!.AsObject();
        if (responses)
        {
            request["reasoning"] ??= new JsonObject();
            request["reasoning"]!["effort"] = wireEffort;
        }
        else
        {
            request["reasoning_effort"] = wireEffort;
        }
        return request.ToJsonString();
    }
}
