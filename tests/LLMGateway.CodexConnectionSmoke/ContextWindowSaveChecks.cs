using LLMGateway.App;
using LLMGateway.App.Controls;
using LLMGateway.Core;
using Microsoft.UI.Xaml;

namespace LLMGateway.CodexConnectionSmoke;

public partial class App
{
    private async Task VerifyProductionContextWindowSaveAsync(CodexConnectionPanel panel)
    {
        var repository = new ContextSettingsFixtureRepository();
        var host = new MainPage(panel, repository);
        Check(!panel.CodexUnifiedContextSwitch.IsEnabled && !panel.CodexUnifiedContextComboBox.IsEnabled,
            "首次Load前依赖宿主禁用统一上下文控件");
        await host.SaveCurrentSelectionForTestAsync();
        Check(repository.WriteAttempts.Count == 0 && host.ReloadCount == 0 && host.CatalogSyncCount == 0,
            "真实Save初次Load未完成时不写入数据库");
        await host.LoadSettingsForTestAsync();
        Check(host.SavedSettings == new CodexContextWindowSettings() && !panel.CodexUnifiedContextSwitch.IsOn &&
            SelectedTokens(panel) == 400_000, "真实Load从空内存库恢复关闭及400k");
        Check(repository.ReadKeys.Single().SequenceEqual(CodexContextWindowSettings.SettingKeys), "真实Load一次读取精确两个设置键");
        Check(panel.CodexUnifiedContextSwitch.IsEnabled && !panel.CodexUnifiedContextComboBox.IsEnabled,
            "首次真实Load完成后恢复开关并保持关闭态选择器禁用");

        await host.SaveSettingsForTestAsync(true, 400_000);
        AssertContextBatch(repository.CommittedWrites.Last(), true, 400_000, "真实Save批量保存开启及400k");
        Check(host.ReloadCount == 1 && host.CatalogSyncRequestCount == 1 && host.CatalogSyncCount == 0,
            "真实Save调用Reload及目录同步端口");
        Check(panel.CodexUnifiedContextStatusText.Text.Contains("连接 Codex 时", StringComparison.Ordinal), "未连接保存提示来自真实实现");
        host.SetIntegrationAppliedForTest(true);
        await host.SaveSettingsForTestAsync(true, 512_000);
        AssertContextBatch(repository.CommittedWrites.Last(), true, 512_000, "真实Save批量保存512k");
        Check(panel.CodexUnifiedContextStatusText.Text.Contains("重启 Codex", StringComparison.Ordinal), "已连接保存提示来自真实实现");
        await host.SaveSettingsForTestAsync(false, 512_000);
        AssertContextBatch(repository.CommittedWrites.Last(), false, 512_000, "真实Save关闭后仍保存512k");
        Check(!panel.CodexUnifiedContextComboBox.IsEnabled && SelectedTokens(panel) == 512_000,
            "真实Save关闭后禁用并保留512k");
        await host.SaveSettingsForTestAsync(true, 512_000);
        Check(repository.PersistedSettings == new CodexContextWindowSettings(true, 512_000) &&
            panel.CodexUnifiedContextComboBox.IsEnabled, "真实Save重新开启保持512k");

        var committedBeforeFailure = repository.CommittedWrites.Count;
        var reloadsBeforeFailure = host.ReloadCount;
        repository.NextWriteError = new IOException("fixture write rejected");
        await host.SaveSettingsForTestAsync(false, 400_000);
        Check(repository.CommittedWrites.Count == committedBeforeFailure &&
            repository.PersistedSettings == new CodexContextWindowSettings(true, 512_000), "真实Save写入失败不改变持久化值");
        Check(host.SavedSettings == new CodexContextWindowSettings(true, 512_000) &&
            panel.CodexUnifiedContextSwitch.IsOn && SelectedTokens(panel) == 512_000 && panel.CodexUnifiedContextComboBox.IsEnabled,
            "真实Save写入失败回滚已保存值并恢复交互");
        Check(host.ReloadCount == reloadsBeforeFailure && host.Messages.Last().Title == "未能保存设置" &&
            panel.CodexUnifiedContextStatusText.Text == "设置未保存，已恢复原值。", "真实Save写入失败区分提示且不请求同步");

        host.NextCatalogSyncError = new IOException("fixture catalog sync failed");
        await host.SaveSettingsForTestAsync(true, 400_000);
        Check(repository.PersistedSettings == new CodexContextWindowSettings(true, 400_000) &&
            host.SavedSettings == new CodexContextWindowSettings(true, 400_000) && SelectedTokens(panel) == 400_000,
            "真实Save成功后目录同步失败仍保留新值");
        Check(host.Messages.Last().Title == "目录同步未完成" && panel.CodexUnifiedContextStatusText.Visibility == Visibility.Visible &&
            panel.CodexUnifiedContextStatusText.Text == "设置已保存，目录同步未完成；请稍后手动同步模型目录。",
            "真实Save同步失败提示明确保存已完成");

        host.NextCatalogSyncOutcome = CodexCatalogSyncOutcome.ReloadPending;
        await host.SaveSettingsForTestAsync(false, 400_000);
        Check(repository.PersistedSettings == new CodexContextWindowSettings(false, 400_000) &&
            !panel.CodexUnifiedContextStatusText.Text.Contains("重启", StringComparison.Ordinal),
            "网关未确认应用时保留已保存设置，不误报同步完成");

        host.NextCatalogSyncOutcome = CodexCatalogSyncOutcome.Failed;
        await host.SaveSettingsForTestAsync(true, 512_000);
        Check(panel.CodexUnifiedContextStatusText.Text == "已保存，但模型目录未同步，请点击「同步模型目录」重试。" &&
            !panel.CodexUnifiedContextStatusText.Text.Contains("请重启"), "同步返回失败不误报待重启");
        await host.SaveSettingsForTestAsync(true, 400_000);
        Check(panel.CodexUnifiedContextStatusText.Text.Contains("重启 Codex") &&
            panel.CodexUnifiedContextStatusText.Text.Contains("已打开的旧会话仍沿用旧上限"),
            "同步成功说明重启与旧会话保留原上限");

        host.NextCatalogSyncOutcome = CodexCatalogSyncOutcome.AppliedWithWarning;
        await host.SaveSettingsForTestAsync(false, 400_000);
        Check(panel.CodexUnifiedContextStatusText.Text.Contains("已同步") &&
            panel.CodexUnifiedContextStatusText.Text.Contains("连接页提示"),
            "目录提交之后的偏好或显示故障不误报同步未完成");

        var writeGate = new ContextSettingsFixtureGate();
        repository.NextWriteGate = writeGate;
        var pendingSave = host.SaveSettingsForTestAsync(true, 512_000);
        await writeGate.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!pendingSave.IsCompleted && host.IsSaving && !panel.CodexUnifiedContextSwitch.IsEnabled &&
            !panel.CodexUnifiedContextComboBox.IsEnabled, "真实Save等待持久化期间禁止交互");
        var readsDuringSave = repository.ReadKeys.Count;
        var attemptsDuringSave = repository.WriteAttempts.Count;
        await host.LoadSettingsForTestAsync();
        await host.SaveCurrentSelectionForTestAsync();
        Check(repository.ReadKeys.Count == readsDuringSave && repository.WriteAttempts.Count == attemptsDuringSave,
            "真实Save期间Load与重复Save均被guard拦截");
        writeGate.Release();
        await pendingSave;
        Check(!host.IsSaving && panel.CodexUnifiedContextSwitch.IsEnabled && panel.CodexUnifiedContextComboBox.IsEnabled,
            "真实Save完成恢复交互");

        var syncGate = new ContextSettingsFixtureGate();
        host.NextCatalogSyncGate = syncGate;
        var pendingSync = host.SaveSettingsForTestAsync(true, 400_000);
        await syncGate.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        Check(repository.PersistedSettings.TokenCount == 400_000 && host.IsSaving &&
            !panel.CodexUnifiedContextSwitch.IsEnabled && !panel.CodexUnifiedContextComboBox.IsEnabled,
            "真实Save持久化成功后等待同步仍禁止交互");
        syncGate.Release();
        await pendingSync;

        // The read captures 400k, but it may return only after the newer 512k save finishes.
        // Without the production revision check this overwrites both UI and saved baseline.
        var oldReadGate = new ContextSettingsFixtureGate();
        repository.NextReadGate = oldReadGate;
        var staleLoad = host.LoadSettingsForTestAsync();
        await oldReadGate.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        await host.SaveSettingsForTestAsync(true, 512_000);
        Check(!staleLoad.IsCompleted && !host.IsSaving, "旧Load门控晚于新Save完成返回");
        oldReadGate.Release();
        await staleLoad;
        Check(host.SavedSettings == new CodexContextWindowSettings(true, 512_000) &&
            repository.PersistedSettings == new CodexContextWindowSettings(true, 512_000) &&
            panel.CodexUnifiedContextSwitch.IsOn && SelectedTokens(panel) == 512_000,
            "真实Load revision guard拒绝过期快照覆盖新保存值");
        var writesBeforeUnchangedSave = repository.WriteAttempts.Count;
        await host.SaveCurrentSelectionForTestAsync();
        Check(repository.WriteAttempts.Count == writesBeforeUnchangedSave,
            "旧Load未污染saved基线且不触发重复写入");
        await host.LoadSettingsForTestAsync();
        Check(host.SavedSettings == repository.PersistedSettings && SelectedTokens(panel) == 512_000,
            "后续真实Load能读取最新已保存设置");
    }

    private void AssertContextBatch(IReadOnlyDictionary<string, string> batch, bool enabled, int tokens, string name)
        => Check(batch.Count == 2 && batch.Keys.Order(StringComparer.Ordinal).SequenceEqual(CodexContextWindowSettings.SettingKeys.Order(StringComparer.Ordinal)) &&
            batch[CodexContextWindowSettings.EnabledSettingKey] == (enabled ? "true" : "false") &&
            batch[CodexContextWindowSettings.TokenCountSettingKey] == tokens.ToString(System.Globalization.CultureInfo.InvariantCulture), name);
}
