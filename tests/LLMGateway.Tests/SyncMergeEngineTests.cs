using LLMGateway.Core.Sync;
using Xunit;

namespace LLMGateway.Tests;

public class SyncMergeEngineTests
{
    [Fact]
    public void MergeConfiguration_NoChanges_ReturnsLocal()
    {
        var graph = new PortableConfigurationGraph(
            Array.Empty<PortableProvider>(),
            Array.Empty<PortableProviderModel>(),
            Array.Empty<PortableExposedModel>(),
            Array.Empty<PortableRacePool>(),
            Array.Empty<PortableSearchProvider>(),
            null);

        var result = SyncMergeEngine.MergeConfiguration(graph, graph, graph);
        Assert.False(result.HasConflict);
        Assert.NotNull(result.MergedValue);
    }

    [Fact]
    public void MergeInspiration_BothModifiedDifferentContent_CreatesConflict()
    {
        var now = DateTime.UtcNow;
        var baseItem = new PortableInspiration("id1", "local", "Base Title", "Base Body", null, false, "user", now, now, null, false, null, Array.Empty<PortableInspirationAttachment>());
        var localItem = baseItem with { Title = "Local Title", Body = "Local Body" };
        var remoteItem = baseItem with { Title = "Remote Title", Body = "Remote Body" };

        var result = SyncMergeEngine.MergeInspiration(baseItem, localItem, remoteItem);
        Assert.True(result.HasConflict);
        Assert.NotNull(result.Conflict);
        Assert.Equal(SyncUnitKind.Inspiration, result.Conflict.UnitKind);
    }

    [Fact]
    public void MergeSetting_OnlyRemoteChanged_AcceptsRemote()
    {
        var baseSet = new PortableSetting("Nav.ItemOrder", "home|providers");
        var localSet = new PortableSetting("Nav.ItemOrder", "home|providers");
        var remoteSet = new PortableSetting("Nav.ItemOrder", "home|providers|keys");

        var result = SyncMergeEngine.MergeSetting(baseSet, localSet, remoteSet);
        Assert.False(result.HasConflict);
        Assert.Equal("home|providers|keys", result.MergedValue?.Value);
    }

    [Fact]
    public void MergeSetting_TracksDeletionSeparatelyFromAnEmptyValue()
    {
        var baseSet = new PortableSetting("Search.Strategy", string.Empty);
        var localSet = new PortableSetting("Search.Strategy", string.Empty);
        var remoteTombstone = new PortableSetting("Search.Strategy", string.Empty, IsDeleted: true);

        var result = SyncMergeEngine.MergeSetting(baseSet, localSet, remoteTombstone);

        Assert.False(result.HasConflict);
        Assert.True(result.MergedValue?.IsDeleted);
    }

    [Fact]
    public void MergeSetting_FirstDeviceKeepsRemoteDeletionTombstone()
    {
        var tombstone = new PortableSetting("Search.Strategy", string.Empty, IsDeleted: true);

        var result = SyncMergeEngine.MergeSetting(null, null, tombstone);

        Assert.False(result.HasConflict);
        Assert.True(result.MergedValue?.IsDeleted);
    }

    [Fact]
    public void MergeByKey_UsesOnlyMatchingPendingDecision()
    {
        var now = DateTime.UtcNow;
        var baseItem = new PortableInspiration("id1", "local", "Base", "Body", null, false, "user", now, now, null, false, null, []);
        var localItem = baseItem with { Title = "Local" };
        var remoteItem = baseItem with { Title = "Remote" };
        var conflict = SyncMergeEngine.MergeInspiration(baseItem, localItem, remoteItem).Conflict!;
        var decision = conflict with { ConflictId = "pending-1", Resolution = SyncConflictResolution.KeepLocal };
        var applied = new HashSet<string>(StringComparer.Ordinal);

        var merged = SyncMergeEngine.MergeByKey(
            [baseItem], [localItem], [remoteItem], static item => item.Id,
            SyncMergeEngine.MergeInspiration, pendingDecisions: [decision], appliedDecisionIds: applied);

        Assert.Equal("Local", Assert.Single(merged).Title);
        Assert.Contains("pending-1", applied);

        var staleDecision = decision with { RemoteRevision = "different" };
        var conflicts = new List<SyncConflictRecord>();
        _ = SyncMergeEngine.MergeByKey(
            [baseItem], [localItem], [remoteItem], static item => item.Id,
            SyncMergeEngine.MergeInspiration, conflicts.Add, [staleDecision]);
        Assert.Single(conflicts);
    }

    [Fact]
    public void MergeSecret_FirstDeviceAdoptsPresentRemoteKeyWhenLocalKeyWasNotReadable()
    {
        var remote = new PortableSecret("secret/provider/p1/apiKey", SyncSecretDisposition.Set, "remote-key");

        var result = SyncMergeEngine.MergeSecret(null, null, remote);

        Assert.False(result.HasConflict);
        Assert.Equal("remote-key", result.MergedValue?.PlaintextSecret);
    }

    [Fact]
    public void MergeSecret_FirstDeviceConflictsOnExplicitClearVersusConfiguredKey()
    {
        var localClear = new PortableSecret("secret/provider/p1/apiKey", SyncSecretDisposition.Clear, null);
        var remoteSet = new PortableSecret("secret/provider/p1/apiKey", SyncSecretDisposition.Set, "remote-key");

        var result = SyncMergeEngine.MergeSecret(null, localClear, remoteSet);

        Assert.True(result.HasConflict);
        Assert.NotNull(result.Conflict);
    }
}
