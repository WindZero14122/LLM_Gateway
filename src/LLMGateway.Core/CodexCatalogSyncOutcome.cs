namespace LLMGateway.Core;

public enum CodexCatalogSyncOutcome
{
    NotConnected,
    SynchronizedAwaitingRestart,
    GatewayUnavailable,
    ReloadPending,
    CredentialsUnavailable,
    ConfigurationInvalid,
    Failed,
    Busy,
    AppliedWithWarning
}

public static class CodexCatalogSyncOutcomes
{
    // Once the managed files have been written, a preference/UI failure must
    // never switch the gateway back to a different mode or restore stale rows.
    public static bool WasCatalogApplied(this CodexCatalogSyncOutcome outcome) =>
        outcome is CodexCatalogSyncOutcome.SynchronizedAwaitingRestart or CodexCatalogSyncOutcome.AppliedWithWarning;
}

public enum CodexCatalogSyncOrigin
{
    Normal,
    ModeChange,
    UnifiedContext,
    ModelOrder
}

/// <summary>Only a save's own catalog refresh may run before that save releases its controls.</summary>
public readonly record struct CodexCatalogSyncState(
    bool Busy, bool SavingMode, bool SavingUnifiedContext, bool SavingNativeContext, bool SavingModelOrder)
{
    public bool IsBlocked(CodexCatalogSyncOrigin origin = CodexCatalogSyncOrigin.Normal) =>
        Busy || SavingNativeContext ||
        (SavingMode && origin != CodexCatalogSyncOrigin.ModeChange) ||
        (SavingUnifiedContext && origin != CodexCatalogSyncOrigin.UnifiedContext) ||
        (SavingModelOrder && origin != CodexCatalogSyncOrigin.ModelOrder);
}
