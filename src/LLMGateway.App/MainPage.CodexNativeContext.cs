using LLMGateway.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private bool _loadingCodexNativeContext;
    private bool _savingCodexNativeContext;
    private CodexUserConfigNativeContext? _codexNativeContext;

    private Task LoadCodexNativeContextAsync()
    {
        if (_loadingCodexNativeContext) return Task.CompletedTask;
        _loadingCodexNativeContext = true;
        try
        {
            var values = _codexIntegrationManager.GetNativeContext();
            _codexNativeContext = values;
            ApplyCodexNativeContextSelection(values.ModelContextWindow);
            CodexNativeContextStatusText.Text = values.IsManaged
                ? "Codex 配置仍由网关接管。停止网关不会解除接管；点击本页顶部的「恢复」后即可编辑。"
                : values.ModelContextWindow is null
                    ? "未单独设置，使用 Codex 模型默认上下文。"
                    : "已写入自定义上下文长度（受模型自身上限约束），重启 Codex 生效。";
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _codexNativeContext = null;
            CodexNativeContextStatusText.Text = "无法读取 config.toml 中的上下文设置，请检查文件是否正常。";
            CodexNativeContextComboBox.SelectedIndex = 0;
        }
        finally
        {
            _loadingCodexNativeContext = false;
            UpdateCodexNativeContextControls();
        }
        return Task.CompletedTask;
    }

    private void UpdateCodexNativeContextControls()
    {
        var editable = !CodexSyncState.IsBlocked() && _codexNativeContext is { IsManaged: false };
        CodexNativeContextComboBox.IsEnabled = editable;
        CodexNativeContextApplyButton.IsEnabled = editable;
        CodexNativeContextRemoveButton.IsEnabled = editable && _codexNativeContext?.ModelContextWindow is not null;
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
        if (CodexSyncState.IsBlocked() || _codexNativeContext is not { IsManaged: false }) return;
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
            _codexNativeContext = result;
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
