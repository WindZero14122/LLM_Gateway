namespace LLMGateway.Core;

/// <summary>
/// Shared defaults used by the model capability editor and integrations that
/// publish those declarations to downstream clients.
/// </summary>
public static class ModelCapabilityEditorDefaults
{
    private static readonly IReadOnlyList<ReasoningEffort> DefaultReasoningEfforts = Array.AsReadOnly(new[]
    {
        ReasoningEffort.Low,
        ReasoningEffort.High,
        ReasoningEffort.Max
    });

    /// <summary>Returns the initial switch value shown for an undeclared capability.</summary>
    public static bool IsEnabled(Capability capability, CapabilityState state)
        => state switch
        {
            CapabilityState.Supported => true,
            CapabilityState.Unsupported => false,
            _ => capability is not (Capability.Vision or Capability.Video)
        };

    /// <summary>
    /// Resolves reasoning tiers with the same explicit-value and default rules
    /// as the model editor.
    /// </summary>
    public static IReadOnlyList<ReasoningEffort> ResolveReasoningEfforts(
        CapabilityState reasoningState,
        IReadOnlyList<ReasoningEffort>? configuredEfforts)
    {
        if (configuredEfforts is { Count: > 0 })
        {
            return Array.AsReadOnly(configuredEfforts
                .Where(static effort => Enum.IsDefined(effort) && effort is not (ReasoningEffort.None or ReasoningEffort.Minimal))
                .Distinct()
                .ToArray());
        }

        return reasoningState == CapabilityState.Unsupported
            ? Array.Empty<ReasoningEffort>()
            : DefaultReasoningEfforts;
    }
}
