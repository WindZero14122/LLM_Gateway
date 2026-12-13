using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class CodexCatalogSyncStateTests
{
    [Theory]
    [InlineData(CodexCatalogSyncOrigin.ModeChange)]
    [InlineData(CodexCatalogSyncOrigin.UnifiedContext)]
    [InlineData(CodexCatalogSyncOrigin.ModelOrder)]
    public void Only_the_save_owner_can_refresh_its_own_catalog(CodexCatalogSyncOrigin owner)
    {
        var state = new CodexCatalogSyncState(
            Busy: false,
            SavingMode: owner == CodexCatalogSyncOrigin.ModeChange,
            SavingUnifiedContext: owner == CodexCatalogSyncOrigin.UnifiedContext,
            SavingNativeContext: false,
            SavingModelOrder: owner == CodexCatalogSyncOrigin.ModelOrder);
        Assert.True(state.IsBlocked());
        foreach (var origin in Enum.GetValues<CodexCatalogSyncOrigin>())
        {
            Assert.Equal(owner != origin, state.IsBlocked(origin));
            Assert.True((state with { Busy = true }).IsBlocked(origin));
            Assert.True((state with { SavingNativeContext = true }).IsBlocked(origin));
            Assert.True((state with { SavingMode = true, SavingUnifiedContext = true }).IsBlocked(origin));
        }
        Assert.False(default(CodexCatalogSyncState).IsBlocked());
    }
}
