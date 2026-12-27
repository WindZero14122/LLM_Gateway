using LLMGateway.Core;

namespace LLMGateway.App;

internal sealed record SidebarCodexConnectionQuickState(
    bool IsConnected,
    bool IsBusy,
    bool IsReady,
    string? StatusMessage = null);

internal sealed record CodexConnectionOperationResult(
    bool Succeeded,
    bool IsConnected,
    string? StatusMessage);

internal sealed record CodexQuotaProtectionOperationResult(
    bool Succeeded,
    bool Enabled,
    string? StatusMessage,
    bool SmartEnabled = false);

internal static class SidebarCodexQuickControlRules
{
    internal static bool IsVisible(SidebarQuotaProviderKind? providerKind)
        => providerKind == SidebarQuotaProviderKind.Codex;

    internal static SidebarCodexConnectionQuickState CreateConnectionState(
        CodexUserConfigStatus configStatus,
        bool isReady,
        bool isBusy)
    {
        var isConnected = configStatus == CodexUserConfigStatus.Applied;
        var message = configStatus switch
        {
            CodexUserConfigStatus.Invalid => "config_conflict",
            _ when !isReady => "main_not_ready",
            _ => null
        };
        return new(isConnected, isBusy, isReady && configStatus != CodexUserConfigStatus.Invalid, message);
    }

    internal static bool CanToggleConnection(SidebarCodexConnectionQuickState state)
        => state.IsReady && !state.IsBusy;

    internal static bool CanToggleQuotaProtection(bool isCodexProvider, bool isBusy)
        => isCodexProvider && !isBusy;

    internal static bool ResolveToggleValue(bool succeeded, bool previousValue, bool resultingValue)
        => succeeded ? resultingValue : previousValue;

    internal static string? ResolveActionStatus(bool succeeded, string? statusMessage)
    {
        if (succeeded) return statusMessage;
        return string.IsNullOrWhiteSpace(statusMessage)
            ? "operation_failed"
            : statusMessage.Trim();
    }

    internal static string? ResolveSmartQuotaHint(bool smartEnabled, bool bypassActive)
        => smartEnabled
            ? bypassActive
                ? "智能保护 · 重置不足 10 分钟，已临时关闭"
                : "智能保护 · 重置前 10 分钟自动关闭"
            : null;
}
