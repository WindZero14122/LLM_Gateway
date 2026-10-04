namespace LLMGateway.Core;

public static class CodexSubagentSettingKeys
{
    public const string ConfigurationKey = "Codex.SubagentConfiguration";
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
/// </summary>
public sealed record CodexSubagentOptions(
    int Revision,
    bool Enabled,
    bool FollowMainAgent,
    string? TargetExposedModelId,
    string? TargetPublicModelId,
    string? ReasoningEffort,
    DateTimeOffset? LastAppliedAt,
    DateTimeOffset? LastVerifiedAt)
{
    public static CodexSubagentOptions Default { get; } = new(
        Revision: 1,
        Enabled: false,
        FollowMainAgent: true,
        TargetExposedModelId: null,
        TargetPublicModelId: null,
        ReasoningEffort: null,
        LastAppliedAt: null,
        LastVerifiedAt: null);
}
