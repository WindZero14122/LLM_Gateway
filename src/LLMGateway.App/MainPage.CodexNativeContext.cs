using LLMGateway.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private bool _loadingCodexNativeContext;
    private bool _savingCodexNativeContext;

    private async Task LoadCodexNativeContextAsync()
    {
        if (_savingCodexNativeContext || _loadingCodexNativeContext) return;
        _loadingCodexNativeContext = true;
        try
        {
            var values = _codexIntegrationManager.GetNativeContext();
            ApplyCodexNativeContextSelection(values.ModelContextWindow);
            CodexNativeContextStatusText.Text = values.IsManaged
                ? values.ModelContextWindow is not null || values.AutoCompactTokenLimit is not null
                    ? "检测到旧版上下文设置；请同步模型目录并重启 Codex，恢复原配置后会自动还原。"
                    : "已由网关统一管理上下文；点击「恢复原配置」后可单独修改此项。"
                : values.ModelContextWindow is null
                    ? "未单独设置，使用 Codex 模型默认上下文。"
                    : "已写入自定义上下文长度（受模型自身上限约束），重启 Codex 生效。";
            CodexNativeContextRemoveButton.IsEnabled = !values.IsManaged && values.ModelContextWindow is not null;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            CodexNativeContextStatusText.Text = "无法读取 config.toml 中的上下文设置，请检查文件是否正常。";
            CodexNativeContextComboBox.SelectedIndex = 0;
            CodexNativeContextApplyButton.IsEnabled = false;
            CodexNativeContextRemoveButton.IsEnabled = false;
        }
        finally { _loadingCodexNativeContext = false; }
    }

    private void ApplyCodexNativeContextSelection(int? modelContextWindow)
    {
        if (modelContextWindow is null or <= 0)
        {
            CodexNativeContextComboBox.SelectedIndex = 0;
            return;
        }

        var matching = CodexNativeContextComboBox.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(item => item.Tag is int tokens && tokens == modelContextWindow.Value);
        if (matching is not null)
        {
            CodexNativeContextComboBox.SelectedItem = matching;
            return;
        }

        // Add custom option if the file had an unlisted token value
        var contextText = modelContextWindow.Value >= DisplayFormatters.HundredMillionTokens
            ? DisplayFormatters.FormatTokens(modelContextWindow.Value, decimals: 1, unit: " tokens")
            : $"{modelContextWindow.Value:N0} tokens";
        var custom = new ComboBoxItem
        {
            Content = $"自定义 {contextText}",
            Tag = modelContextWindow.Value
        };
        CodexNativeContextComboBox.Items.Add(custom);
        CodexNativeContextComboBox.SelectedItem = custom;
    }

    private void CodexNativeContextComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_loadingCodexNativeContext) return;
        var selectedItem = CodexNativeContextComboBox.SelectedItem as ComboBoxItem;
        var tokens = selectedItem?.Tag is int t && t > 0 ? (int?)t : null;
        await SaveCodexNativeContextAsync(remove: tokens is null, contextWindow: tokens);
    }, nameof(CodexNativeContextComboBox_SelectionChanged), ShowAsyncEventFailure);

    private void CodexNativeContextApplyButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var selectedItem = CodexNativeContextComboBox.SelectedItem as ComboBoxItem;
        var tokens = selectedItem?.Tag is int t && t > 0 ? (int?)t : null;
        await SaveCodexNativeContextAsync(remove: tokens is null, contextWindow: tokens);
    }, nameof(CodexNativeContextApplyButton_Click), ShowAsyncEventFailure);

    private void CodexNativeContextRemoveButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        _loadingCodexNativeContext = true;
        try
        {
            CodexNativeContextComboBox.SelectedIndex = 0;
        }
        finally
        {
            _loadingCodexNativeContext = false;
        }
        await SaveCodexNativeContextAsync(remove: true, contextWindow: null);
    }, nameof(CodexNativeContextRemoveButton_Click), ShowAsyncEventFailure);

    private async Task SaveCodexNativeContextAsync(bool remove, int? contextWindow = null)
    {
        if (_savingCodexNativeContext || _codexIntegrationBusy || _savingCodexUnifiedContext) return;
        if (!remove && contextWindow is null)
        {
            var selectedItem = CodexNativeContextComboBox.SelectedItem as ComboBoxItem;
            contextWindow = selectedItem?.Tag is int t && t > 0 ? (int?)t : null;
            if (contextWindow is null) remove = true;
        }

        _savingCodexNativeContext = true;
        SetCodexIntegrationBusy(_codexIntegrationBusy);
        try
        {
            var result = _codexIntegrationManager.ApplyNativeContext(contextWindow);
            _loadingCodexNativeContext = true;
            try
            {
                ApplyCodexNativeContextSelection(result.ModelContextWindow);
            }
            finally
            {
                _loadingCodexNativeContext = false;
            }
            CodexNativeContextStatusText.Text = remove
                ? "已移除自定义上下文长度，重启 Codex 后生效。"
                : "已写入自定义上下文长度（不超过模型上限），重启 Codex 后生效。";
            CodexNativeContextRemoveButton.IsEnabled = result.ModelContextWindow is not null;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            await LoadCodexNativeContextAsync();
            CodexNativeContextStatusText.Text = "保存失败，config.toml 未改动，请重试。";
            await ShowMessageAsync("未能保存上下文设置", CodexNativeContextStatusText.Text, exception);
        }
        finally
        {
            _savingCodexNativeContext = false;
            SetCodexIntegrationBusy(_codexIntegrationBusy);
        }
    }
}
