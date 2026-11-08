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
}
