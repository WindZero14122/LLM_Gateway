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

    private static readonly IReadOnlyList<ReasoningEffort> CodexOAuthReasoningEfforts = Array.AsReadOnly(new[]
    {
        ReasoningEffort.Low,
        ReasoningEffort.Medium,
        ReasoningEffort.High,
        ReasoningEffort.XHigh,
        ReasoningEffort.Max
    });

    public static IReadOnlyList<ReasoningEffort>? GetProviderSpecificNewModelReasoningEfforts(ProviderKind providerKind)
        => providerKind == ProviderKind.CodexOAuth
            ? CodexOAuthReasoningEfforts
            : null;

    /// <summary>
    /// Returns the reasoning ladder required for this provider kind. OpenAI
    /// OAuth exposes every editor tier for all existing and newly imported
    /// models; callers still get no override when provider reasoning is
    /// explicitly unsupported.
    /// </summary>
    public static IReadOnlyList<ReasoningEffort>? GetProviderReasoningEfforts(ProviderKind providerKind)
        => providerKind == ProviderKind.CodexOAuth
            ? CodexOAuthReasoningEfforts
            : null;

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
        bool? visionEnabled)
    {
        ArgumentNullException.ThrowIfNull(storedProfile);
        ArgumentNullException.ThrowIfNull(editedStates);

        var states = new Dictionary<Capability, CapabilityState>(storedProfile.States);
        foreach (var (capability, state) in editedStates)
            states[capability] = state;
        if (modelType == ModelType.TextGeneration)
            states[Capability.TextGeneration] = CapabilityState.Supported;
        if (visionEnabled is { } vision)
            states[Capability.Vision] = vision ? CapabilityState.Supported : CapabilityState.Unsupported;
        return new CapabilityProfile(states);
    }

    /// <summary>Projects an audio/video binary switch without converting an unchanged unknown to unsupported.</summary>
    public static CapabilityState? ResolveMediaToggleEdit(CapabilityState storedState, bool enabled)
        => enabled == (storedState == CapabilityState.Supported)
            ? null
            : enabled ? CapabilityState.Supported : CapabilityState.Unsupported;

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

    public static IReadOnlyList<ReasoningEffort> ResolveProviderReasoningEfforts(
        CapabilityState reasoningState,
        IReadOnlyList<ReasoningEffort>? configuredEfforts,
        ProviderKind providerKind)
    {
        var required = GetProviderReasoningEfforts(providerKind);
        if (reasoningState == CapabilityState.Unsupported)
        {
            return ResolveReasoningEfforts(reasoningState, configuredEfforts);
        }

        return required ?? ResolveReasoningEfforts(reasoningState, configuredEfforts);
    }
}
