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
                    ? "检测到旧版上下文设置。请同步模型目录并重启 Codex，断开连接后会自动还原。"
                    : "连接期间由网关管理上下文长度；恢复原配置后可在此修改。"
                : values.ModelContextWindow is null
                    ? "当前使用 Codex 默认上下文长度，未单独设置。"
                    : "已启用自定义上下文长度，实际不超过模型自身上限。";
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
                ? "已移除自定义上下文长度，重启 Codex 后恢复模型默认设置。"
                : "已保存上下文长度，重启 Codex 后生效（实际不超过模型上限）。";
            CodexNativeContextRemoveButton.IsEnabled = result.ModelContextWindow is not null;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            await LoadCodexNativeContextAsync();
            CodexNativeContextStatusText.Text = "未能保存上下文设置，config.toml 未修改。请重试。";
            await ShowMessageAsync("未能保存上下文设置", CodexNativeContextStatusText.Text, exception);
        }
        finally
        {
            _savingCodexNativeContext = false;
            SetCodexIntegrationBusy(_codexIntegrationBusy);
        }
    }
}
