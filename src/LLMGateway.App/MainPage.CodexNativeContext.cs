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
            var values = _codexIntegrationManager.NormalizeLegacyNativeContext();
            ApplyCodexNativeContextSelection(values.ModelContextWindow);
            CodexNativeContextStatusText.Text = values.IsManaged
                ? "上下文容量当前由网关管理区持有；自动压缩由 Codex 按模型上下文的管理规则触发。恢复原配置时会还原接管前的值。"
                : values.ModelContextWindow is null
                    ? "当前使用 Codex 模型默认容量与自动压缩规则；未设置原生覆盖。"
                    : "当前直接使用 config.toml 中的上下文容量；自动压缩由 Codex 按模型上下文的管理规则触发。";
            CodexNativeContextRemoveButton.IsEnabled = values.ModelContextWindow is not null;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            CodexNativeContextStatusText.Text = "无法读取 Codex 原生上下文设置；未修改 config.toml。";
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
        var custom = new ComboBoxItem
        {
            Content = $"自定义 ({modelContextWindow.Value:N0} tokens)",
            Tag = modelContextWindow.Value
        };
        CodexNativeContextComboBox.Items.Add(custom);
        CodexNativeContextComboBox.SelectedItem = custom;
    }

    private async void CodexNativeContextComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingCodexNativeContext) return;
        var selectedItem = CodexNativeContextComboBox.SelectedItem as ComboBoxItem;
        var tokens = selectedItem?.Tag is int t && t > 0 ? (int?)t : null;
        await SaveCodexNativeContextAsync(remove: tokens is null, contextWindow: tokens);
    }

    private async void CodexNativeContextApplyButton_Click(object sender, RoutedEventArgs e)
    {
        var selectedItem = CodexNativeContextComboBox.SelectedItem as ComboBoxItem;
        var tokens = selectedItem?.Tag is int t && t > 0 ? (int?)t : null;
        await SaveCodexNativeContextAsync(remove: tokens is null, contextWindow: tokens);
    }

    private async void CodexNativeContextRemoveButton_Click(object sender, RoutedEventArgs e)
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
    }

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
                ? "原生上下文覆盖已移除；Codex 重启后使用模型默认容量与自动压缩规则。"
                : "原生上下文覆盖已写入 config.toml；自动压缩由 Codex 按模型上下文的管理规则触发，重启 Codex 生效。";
            CodexNativeContextRemoveButton.IsEnabled = result.ModelContextWindow is not null;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            await LoadCodexNativeContextAsync();
            CodexNativeContextStatusText.Text = "原生上下文设置未保存；config.toml 保持原值。";
            await ShowMessageAsync("未能保存原生上下文", CodexNativeContextStatusText.Text, exception);
        }
        finally
        {
            _savingCodexNativeContext = false;
            SetCodexIntegrationBusy(_codexIntegrationBusy);
        }
    }
}
