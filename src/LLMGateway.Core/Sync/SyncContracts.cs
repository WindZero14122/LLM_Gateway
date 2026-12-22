namespace LLMGateway.Core.Sync;

public enum SyncUnitKind
{
    ConfigurationGraph = 0,
    Setting = 1,
    Project = 2,
    Inspiration = 3,
    Secret = 4,
    PortablePreference = 5
}

public enum SyncSecretDisposition
{
    Omitted = 0,
    Set = 1,
    Clear = 2
}

public enum SyncStatus
{
    Disabled = 0,
    Locked = 1,
    Idle = 2,
    Reading = 3,
    Merging = 4,
    Uploading = 5,
    Publishing = 6,
    Applying = 7,
    NeedsAttention = 8,
    RetryWaiting = 9,
    UpgradeRequired = 10
}

public enum SyncConflictResolution
{
    KeepLocal = 0,
    UseRemote = 1,
    KeepBoth = 2
}

public sealed record SyncScopeOptions(
    bool SyncConfiguration = true,
    bool SyncSettings = true,
    bool SyncProjects = true,
    bool SyncInspirations = true,
    bool SyncApiKeys = false);

public sealed record SyncSpaceMetadata(
    string SpaceId,
    string DeviceId,
    string DeviceName,
    DateTime CreatedAtUtc,
    int SchemaVersion = 1);

public sealed record SyncConflictRecord(
    string ConflictId,
    SyncUnitKind UnitKind,
    string UnitKey,
    string Reason,
    string? LocalSummary,
    string? RemoteSummary,
    string? BaseRevision,
    string? LocalRevision,
    string? RemoteRevision,
    DateTime CreatedAtUtc,
    SyncConflictResolution? Resolution = null);
