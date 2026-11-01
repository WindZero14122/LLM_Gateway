namespace LLMGateway.Core;

public static class CodexSubagentSettingKeys
{
    public const string ConfigurationKey = "Codex.SubagentConfiguration";
}

/// <summary>Desired Codex subagent mode for a Gateway integration synchronization.</summary>
public enum CodexSubagentSelectionKind
{
    /// <summary>Keep the current managed or native subagent settings unchanged.</summary>
    Preserve,

    /// <summary>Remove Gateway management and restore Codex's prior native settings.</summary>
    Native,

    /// <summary>Let Codex use the same model and reasoning settings as the main agent.</summary>
    FollowMain,

    /// <summary>Use a Gateway catalog model and optional reasoning effort.</summary>
    Model,

    /// <summary>Use a model from Codex's installed first-party catalog.</summary>
    NativeModel,
}

public enum CodexSubagentModelSource
{
    Gateway,
    Native,
}

/// <summary>A user-selected subagent policy applied together with the main Codex integration.</summary>
public sealed record CodexSubagentSelection(
    CodexSubagentSelectionKind Kind,
    string? ModelSlug = null,
    string? ReasoningEffort = null,
    bool FollowMainModel = false,
    bool FollowMainReasoning = false,
    CodexSubagentModelSource ModelSource = CodexSubagentModelSource.Gateway,
    string? NativeModelSlug = null,
    string? NativeReasoningEffort = null)
{
    public static CodexSubagentSelection Preserve { get; } = new(CodexSubagentSelectionKind.Preserve);
    public static CodexSubagentSelection Native { get; } = new(CodexSubagentSelectionKind.Native);
    public static CodexSubagentSelection FollowMain { get; } = new(CodexSubagentSelectionKind.FollowMain);
}

/// <summary>
/// High-level lifecycle state for Gateway-managed Codex subagent integration.
/// </summary>
public enum CodexSubagentStatus
{
    /// <summary>Subagents are not managed by the Gateway; Codex uses its local default settings.</summary>
    NotManaged,

    /// <summary>Subagent settings were written to config.toml; awaiting Codex restart or execution.</summary>
    AppliedAwaitingRestart,

    /// <summary>Subagent settings were applied, but a custom agent or project config overrides the default.</summary>
    OverrideDetected,

    /// <summary>A successful subagent request matching the target model was recorded by the Gateway.</summary>
    Verified,
}

/// <summary>
/// Persisted options for Gateway-managed Codex subagent defaults.
/// Enabled and timestamps are compatibility metadata; config.toml determines actual management.
/// </summary>
public sealed record CodexSubagentOptions(
    int Revision,
    bool Enabled,
    bool FollowMainAgent,
    string? TargetExposedModelId,
    string? TargetProviderModelId,
    string? TargetPublicModelId,
    string? ReasoningEffort,
    DateTimeOffset? LastAppliedAt,
    DateTimeOffset? LastVerifiedAt,
    bool? ModelFollowsMain = null,
    bool? ReasoningFollowsMain = null,
    CodexSubagentModelSource ModelSource = CodexSubagentModelSource.Gateway,
    string? NativeModelSlug = null,
    string? NativeReasoningEffort = null)
{
    public bool EffectiveModelFollowsMain => ModelFollowsMain ?? FollowMainAgent;
    public bool EffectiveReasoningFollowsMain => ReasoningFollowsMain ?? FollowMainAgent;

    public static CodexSubagentOptions Default { get; } = new(
        Revision: 1,
        Enabled: false,
        FollowMainAgent: true,
        TargetExposedModelId: null,
        TargetProviderModelId: null,
        TargetPublicModelId: null,
        ReasoningEffort: null,
        LastAppliedAt: null,
        LastVerifiedAt: null,
        ModelFollowsMain: true,
        ReasoningFollowsMain: true,
        ModelSource: CodexSubagentModelSource.Native,
        NativeModelSlug: null,
        NativeReasoningEffort: null);
}
