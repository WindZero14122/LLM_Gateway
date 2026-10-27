using LLMGateway.Core;
using Microsoft.UI.Xaml;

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
            var values = _codexIntegrationManager.GetNativeContextStatus();
            CodexNativeContextWindowBox.Value = values.ModelContextWindow ?? double.NaN;
            CodexNativeCompactLimitBox.Value = values.AutoCompactTokenLimit ?? double.NaN;
            CodexNativeContextStatusText.Text = values.IsManaged
                ? "这两个值当前由网关管理区持有；恢复原配置时会还原接管前的值。"
                : values.ModelContextWindow is null && values.AutoCompactTokenLimit is null
                    ? "当前使用 Codex 模型默认容量；未设置原生覆盖。"
                    : "当前直接使用 config.toml 中的原生覆盖。";
            CodexNativeContextRemoveButton.IsEnabled = values.ModelContextWindow is not null || values.AutoCompactTokenLimit is not null;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            CodexNativeContextStatusText.Text = "无法读取 Codex 原生上下文设置；未修改 config.toml。";
            CodexNativeContextWindowBox.Value = double.NaN;
            CodexNativeCompactLimitBox.Value = double.NaN;
            CodexNativeContextApplyButton.IsEnabled = false;
            CodexNativeContextRemoveButton.IsEnabled = false;
        }
        finally { _loadingCodexNativeContext = false; }
    }

    private async void CodexNativeContextApplyButton_Click(object sender, RoutedEventArgs e)
        => await SaveCodexNativeContextAsync(remove: false);

    private async void CodexNativeContextRemoveButton_Click(object sender, RoutedEventArgs e)
        => await SaveCodexNativeContextAsync(remove: true);

    private async Task SaveCodexNativeContextAsync(bool remove)
    {
        if (_savingCodexNativeContext || _codexIntegrationBusy || _savingCodexUnifiedContext) return;
        int? contextWindow = null;
        int? compactLimit = null;
        if (!remove)
        {
            if (!double.IsFinite(CodexNativeContextWindowBox.Value) || CodexNativeContextWindowBox.Value < 1 ||
                CodexNativeContextWindowBox.Value > int.MaxValue || Math.Truncate(CodexNativeContextWindowBox.Value) != CodexNativeContextWindowBox.Value)
            {
                await ShowMessageAsync("上下文容量无效", "请输入正整数 tokens。", null);
                return;
            }
            contextWindow = (int)CodexNativeContextWindowBox.Value;
            if (double.IsFinite(CodexNativeCompactLimitBox.Value))
            {
                if (CodexNativeCompactLimitBox.Value < 1 || CodexNativeCompactLimitBox.Value > int.MaxValue ||
                    Math.Truncate(CodexNativeCompactLimitBox.Value) != CodexNativeCompactLimitBox.Value)
                {
                    await ShowMessageAsync("自动压缩阈值无效", "请输入正整数 tokens，或留空以使用模型默认值。", null);
                    return;
                }
                compactLimit = (int)CodexNativeCompactLimitBox.Value;
            }
        }

        _savingCodexNativeContext = true;
        SetCodexIntegrationBusy(_codexIntegrationBusy);
        try
        {
            var result = _codexIntegrationManager.ApplyNativeContext(contextWindow, compactLimit);
            CodexNativeContextWindowBox.Value = result.ModelContextWindow ?? double.NaN;
            CodexNativeCompactLimitBox.Value = result.AutoCompactTokenLimit ?? double.NaN;
            CodexNativeContextStatusText.Text = remove
                ? "原生上下文覆盖已移除；Codex 重启后使用模型默认值。"
                : "原生上下文覆盖已写入 config.toml；重启 Codex 生效。";
            CodexNativeContextRemoveButton.IsEnabled = result.ModelContextWindow is not null || result.AutoCompactTokenLimit is not null;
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
