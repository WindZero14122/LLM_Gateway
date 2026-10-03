namespace LLMGateway.Core.Integrations;

/// <summary>Reasoning tiers one Gateway model can expose to a DSH model entry.</summary>
public sealed record DshReasoningEffortModel(
    string PublicModelId,
    IReadOnlyList<ReasoningEffort> ReasoningEfforts);

/// <summary>One model entry changed by a DSH profile synchronization preview.</summary>
public sealed record DshReasoningEffortChange(
    string PublicModelId,
    string Previous,
    string Updated);

/// <summary>The line-preserving YAML edit and the model entries it changed.</summary>
public sealed record DshReasoningEffortUpdate(
    string Text,
    IReadOnlyList<DshReasoningEffortChange> Changes);
