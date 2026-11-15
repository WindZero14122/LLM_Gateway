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

    /// <summary>
    /// Returns the effective enabled state used by the editor. Unknown is
    /// permissive for image input.
    /// </summary>
    public static bool IsEnabled(Capability capability, CapabilityState state)
        => state switch
        {
            CapabilityState.Supported => true,
            CapabilityState.Unsupported => false,
            _ => capability is not (Capability.Video or Capability.Reasoning)
        };

    /// <summary>
    /// Applies the editor's single model type and image switch. For non-text
    /// models, an existing text declaration is preserved because this editor
    /// no longer exposes that separate capability.
    /// </summary>
    public static CapabilityProfile ResolveEditedCapabilities(
        CapabilityProfile storedProfile,
        ModelType modelType,
        IReadOnlyDictionary<Capability, CapabilityState> editedStates,
        bool visionEnabled)
    {
        ArgumentNullException.ThrowIfNull(storedProfile);
        ArgumentNullException.ThrowIfNull(editedStates);

        var states = new Dictionary<Capability, CapabilityState>(editedStates)
        {
            [Capability.TextGeneration] = modelType == ModelType.TextGeneration
                ? CapabilityState.Supported
                : storedProfile.GetState(Capability.TextGeneration),
            [Capability.Vision] = visionEnabled ? CapabilityState.Supported : CapabilityState.Unsupported
        };
        return new CapabilityProfile(states);
    }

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
