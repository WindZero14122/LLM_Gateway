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
    Busy
}
