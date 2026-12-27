using LLMGateway.App;
using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class SidebarCodexQuickControlRulesTests
{
    [Theory]
    [InlineData(CodexUserConfigStatus.Applied, true, true)]
    [InlineData(CodexUserConfigStatus.NotApplied, false, true)]
    [InlineData(CodexUserConfigStatus.Invalid, false, false)]
    public void CreateConnectionState_MapsConfigStatus(
        CodexUserConfigStatus configStatus,
        bool expectedConnected,
        bool expectedReady)
    {
        var state = SidebarCodexQuickControlRules.CreateConnectionState(
            configStatus,
            isReady: true,
            isBusy: false);

        Assert.Equal(expectedConnected, state.IsConnected);
        Assert.Equal(expectedReady, state.IsReady);
        Assert.Equal(expectedReady, SidebarCodexQuickControlRules.CanToggleConnection(state));
        Assert.Equal(configStatus == CodexUserConfigStatus.Invalid, state.StatusMessage is not null);
        if (configStatus == CodexUserConfigStatus.Invalid)
            Assert.Equal("config_conflict", state.StatusMessage);
    }

    [Fact]
    public void CreateConnectionState_DisablesControlWhenMainPageIsNotReadyOrBusy()
    {
        var notReady = SidebarCodexQuickControlRules.CreateConnectionState(
            CodexUserConfigStatus.NotApplied,
            isReady: false,
            isBusy: false);
        var busy = SidebarCodexQuickControlRules.CreateConnectionState(
            CodexUserConfigStatus.Applied,
            isReady: true,
            isBusy: true);

        Assert.False(SidebarCodexQuickControlRules.CanToggleConnection(notReady));
        Assert.False(SidebarCodexQuickControlRules.CanToggleConnection(busy));
        Assert.True(busy.IsBusy);
        Assert.True(busy.IsConnected);
        Assert.Equal("main_not_ready", notReady.StatusMessage);
    }

    [Fact]
    public void CanToggleQuotaProtection_RequiresCodexProviderAndIdleState()
    {
        Assert.True(SidebarCodexQuickControlRules.CanToggleQuotaProtection(isCodexProvider: true, isBusy: false));
        Assert.False(SidebarCodexQuickControlRules.CanToggleQuotaProtection(isCodexProvider: false, isBusy: false));
        Assert.False(SidebarCodexQuickControlRules.CanToggleQuotaProtection(isCodexProvider: true, isBusy: true));
    }

    [Theory]
    [InlineData(true, false, true, true)]
    [InlineData(false, false, true, false)]
    [InlineData(false, true, false, true)]
    public void ResolveToggleValue_RollsBackFailedOperations(
        bool succeeded,
        bool previousValue,
        bool resultingValue,
        bool expected)
        => Assert.Equal(
            expected,
            SidebarCodexQuickControlRules.ResolveToggleValue(succeeded, previousValue, resultingValue));

    [Fact]
    public void ResolveActionStatus_ProvidesInlineFailureText()
    {
        Assert.Equal("operation_failed", SidebarCodexQuickControlRules.ResolveActionStatus(false, null));
        Assert.Equal("Save failed.", SidebarCodexQuickControlRules.ResolveActionStatus(false, " Save failed. "));
        Assert.Equal("Connected; restart Codex.", SidebarCodexQuickControlRules.ResolveActionStatus(true, "Connected; restart Codex."));
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(false, true, null)]
    [InlineData(true, false, "智能保护 · 重置前 10 分钟自动关闭")]
    [InlineData(true, true, "智能保护 · 重置不足 10 分钟，已临时关闭")]
    public void ResolveSmartQuotaHint_ReturnsExpectedText(bool smartEnabled, bool bypassActive, string? expected)
        => Assert.Equal(expected, SidebarCodexQuickControlRules.ResolveSmartQuotaHint(smartEnabled, bypassActive));
}
