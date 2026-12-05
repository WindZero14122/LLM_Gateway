using System.Globalization;
using LLMGateway.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private bool _updatingCodexUnifiedContext;
    private bool _savingCodexUnifiedContext;
    private bool _codexUnifiedContextLoaded;
    private int _codexUnifiedContextRevision;
    private CodexContextWindowSettings _savedCodexUnifiedContext = new();

    private async Task LoadCodexUnifiedContextSettingAsync()
    {
        if (_savingCodexUnifiedContext) return;
        var revision = _codexUnifiedContextRevision;
        var values = await _repository.GetAppSettingsAsync(CodexContextWindowSettings.SettingKeys).ConfigureAwait(true);
        if (_savingCodexUnifiedContext || revision != _codexUnifiedContextRevision) return;
        _savedCodexUnifiedContext = CodexContextWindowSettings.FromSettings(values);
        _codexUnifiedContextLoaded = true;
        ApplyCodexUnifiedContextControls(_savedCodexUnifiedContext);
        SetCodexIntegrationBusy(_codexIntegrationBusy);
    }

    private void ApplyCodexUnifiedContextControls(CodexContextWindowSettings settings)
    {
        _updatingCodexUnifiedContext = true;
        try
        {
            CodexUnifiedContextSwitch.IsOn = settings.Enabled;
            CodexUnifiedContextComboBox.SelectedItem = CodexUnifiedContextComboBox.Items.Cast<ComboBoxItem>()
                .First(item => (int)item.Tag == settings.TokenCount);
            CodexUnifiedContextComboBox.IsEnabled = settings.Enabled && !_savingCodexUnifiedContext && !_codexIntegrationBusy;
        }
        finally { _updatingCodexUnifiedContext = false; }
    }

    private void CodexUnifiedContextSwitch_Toggled(object sender, RoutedEventArgs e)
        => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await SaveCodexUnifiedContextAsync();
    }, nameof(CodexUnifiedContextSwitch_Toggled), ShowAsyncEventFailure);

    private void CodexUnifiedContextComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await SaveCodexUnifiedContextAsync();
    }, nameof(CodexUnifiedContextComboBox_SelectionChanged), ShowAsyncEventFailure);

    private async Task SaveCodexUnifiedContextAsync()
    {
        if (!_codexUnifiedContextLoaded || _updatingCodexUnifiedContext || _savingCodexUnifiedContext || _codexIntegrationBusy ||
            CodexUnifiedContextComboBox.SelectedItem is not ComboBoxItem { Tag: int tokenCount }) return;

        var requested = new CodexContextWindowSettings(CodexUnifiedContextSwitch.IsOn, tokenCount);
        if (requested == _savedCodexUnifiedContext) return;
        _savingCodexUnifiedContext = true;
        _codexUnifiedContextRevision++;
        SetCodexIntegrationBusy(_codexIntegrationBusy);
        CodexUnifiedContextSwitch.IsEnabled = false;
        CodexUnifiedContextComboBox.IsEnabled = false;
        var saved = false;
        try
        {
            await _repository.SetAppSettingsAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [CodexContextWindowSettings.EnabledSettingKey] = requested.Enabled ? "true" : "false",
                [CodexContextWindowSettings.TokenCountSettingKey] = requested.TokenCount.ToString(CultureInfo.InvariantCulture)
            }).ConfigureAwait(true);
            saved = true;
            _savedCodexUnifiedContext = requested;
            CodexUnifiedContextStatusText.Visibility = Visibility.Visible;
            CodexUnifiedContextStatusText.Text = "设置已保存，正在同步模型目录…";
            await ReloadAsync();
            var syncOutcome = await RefreshCodexCatalogAfterModelSaveAsync();
            CodexUnifiedContextStatusText.Text = syncOutcome switch
            {
                CodexCatalogSyncOutcome.NotConnected => "设置已保存；连接 Codex 时会应用到模型目录。",
                CodexCatalogSyncOutcome.SynchronizedAwaitingRestart => "目录已校验并同步；请重启 Codex。运行中会话的上下文预算尚未验证。",
                _ => "设置已保存，目录同步未完成；请稍后手动同步模型目录。"
            };
        }
        catch (Exception exception)
        {
            if (!saved) ApplyCodexUnifiedContextControls(_savedCodexUnifiedContext);
            CodexUnifiedContextStatusText.Visibility = Visibility.Visible;
            CodexUnifiedContextStatusText.Text = saved
                ? "设置已保存，目录同步未完成；请稍后手动同步模型目录。"
                : "设置未保存，已恢复原值。";
            await ShowMessageAsync(saved ? "目录同步未完成" : "未能保存设置",
                CodexUnifiedContextStatusText.Text, exception);
        }
        finally
        {
            _savingCodexUnifiedContext = false;
            SetCodexIntegrationBusy(_codexIntegrationBusy);
        }
    }
}
