using LLMGateway.App;
using LLMGateway.App.Controls;
using LLMGateway.Core;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.CodexConnectionSmoke;

public partial class App
{
    private async Task VerifyProductionSessionTitleSettingAsync(
        CodexConnectionPanel panel,
        MainPage host,
        ContextSettingsFixtureRepository repository)
    {
        var writesBeforeTitleSettings = repository.WriteAttempts.Count;
        var commitsBeforeTitleSettings = repository.CommittedWrites.Count;
        host.SetIntegrationForTest(CodexUserConfigStatus.NotApplied, supportFilesPresent: false);
        repository.Seed("Codex.SessionTitlePrefixEnabled", "true");
        host.SetPortableContextForTest(true);
        Check(!panel.CodexSessionTitlePrefixSwitch.IsEnabled, "标题开关初始禁用，等待已连接状态");

        // The fixture subscribes the same production handler before the real Load method.
        // Setting IsOn from saved state must be guarded and must not write it back.
        await host.LoadTitleSettingForTestAsync();
        Check(panel.CodexSessionTitlePrefixSwitch.IsOn && repository.SingleKeyReads == 1 &&
              repository.WriteAttempts.Count == writesBeforeTitleSettings && host.TitleReloadCount == 0,
            "真实Load恢复已保存开关且初始化事件不写回");
        Check(!panel.CodexSessionTitlePrefixSwitch.IsEnabled, "未连接时已保存偏好保留但不可编辑");
        Check(panel.CodexSessionTitlePrefixDescriptionText.Text.Contains("连接 Codex", StringComparison.Ordinal),
            "未连接时展示真实状态说明");

        host.SetIntegrationForTest(CodexUserConfigStatus.Applied, supportFilesPresent: true);
        host.RefreshTitleAvailabilityForTest();
        Check(panel.CodexSessionTitlePrefixSwitch.IsEnabled,
            "已连接且支持文件有效、兼容开启时标题开关可编辑");
        Check(AutomationProperties.GetName(panel.CodexSessionTitlePrefixSwitch) == "会话标题标记" &&
              !string.IsNullOrWhiteSpace(AutomationProperties.GetAutomationId(panel.CodexSessionTitlePrefixSwitch)),
            "真实标题开关具有可访问名称和AutomationId");

        host.SetPortableContextForTest(false);
        host.RefreshTitleAvailabilityForTest();
        Check(!panel.CodexSessionTitlePrefixSwitch.IsEnabled && panel.CodexSessionTitlePrefixSwitch.IsOn,
            "关闭兼容时禁用开关但保留已保存偏好");
        Check(panel.CodexSessionTitlePrefixDescriptionText.Text.Contains("开启“跨模型上下文兼容”", StringComparison.Ordinal),
            "兼容关闭时展示真实状态说明");

        host.SetPortableContextForTest(true);
        host.SetIntegrationForTest(CodexUserConfigStatus.Applied, supportFilesPresent: false);
        host.RefreshTitleAvailabilityForTest();
        Check(!panel.CodexSessionTitlePrefixSwitch.IsEnabled && panel.CodexSessionTitlePrefixSwitch.IsOn,
            "集成支持文件无效时禁用开关但保留已保存偏好");
        Check(panel.CodexSessionTitlePrefixDescriptionText.Text.Contains("集成文件不完整", StringComparison.Ordinal),
            "支持文件缺失时展示真实状态说明");

        host.SetIntegrationForTest(CodexUserConfigStatus.Invalid, supportFilesPresent: true);
        host.RefreshTitleAvailabilityForTest();
        Check(!panel.CodexSessionTitlePrefixSwitch.IsEnabled && panel.CodexSessionTitlePrefixSwitch.IsOn &&
              panel.CodexSessionTitlePrefixDescriptionText.Text.Contains("配置存在冲突", StringComparison.Ordinal),
            "配置冲突时禁用开关并保留偏好");

        host.SetIntegrationForTest(CodexUserConfigStatus.Applied, supportFilesPresent: true);
        host.RefreshTitleAvailabilityForTest();
        Toggle(panel.CodexSessionTitlePrefixSwitch);
        await UntilAsync(() => !host.IsSavingSessionTitle, "标题开关保存完成");
        Check(repository.WriteAttempts.Count == writesBeforeTitleSettings + 1 &&
              repository.CommittedWrites.Count == commitsBeforeTitleSettings + 1 &&
              repository.CommittedWrites.Last().Count == 1 &&
              repository.CommittedWrites.Last()["Codex.SessionTitlePrefixEnabled"] == "false" &&
              repository.PersistedValue("Codex.SessionTitlePrefixEnabled") == "false",
            "真实Toggle事件只保存标题键并关闭前缀");
        Check(host.TitleReloadCount == 1 && host.TitleGatewayReloadCount == 1 &&
              panel.CodexSessionTitlePrefixSwitch.IsEnabled && !panel.CodexSessionTitlePrefixSwitch.IsOn,
            "标题保存成功后热重载并恢复交互");

        repository.NextWriteError = new IOException("fixture title setting write rejected");
        Toggle(panel.CodexSessionTitlePrefixSwitch);
        await UntilAsync(() => !host.IsSavingSessionTitle, "标题开关失败回滚完成");
        Check(!panel.CodexSessionTitlePrefixSwitch.IsOn &&
              repository.CommittedWrites.Count == commitsBeforeTitleSettings + 1 &&
              repository.PersistedValue("Codex.SessionTitlePrefixEnabled") == "false",
            "标题写入失败恢复已保存值且不提交内存库");
        Check(host.TitleReloadCount == 1 && host.Messages.Last().Title == "未能保存设置" &&
              panel.CodexSessionTitlePrefixSwitch.IsEnabled,
            "标题写入失败显示错误且不触发热重载");
    }
}
