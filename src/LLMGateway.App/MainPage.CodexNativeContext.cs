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
            var values = _codexIntegrationManager.NormalizeLegacyNativeContext();
            CodexNativeContextWindowBox.Value = values.ModelContextWindow ?? double.NaN;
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
            CodexNativeContextWindowBox.Value = double.NaN;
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
        if (!remove)
        {
            if (!double.IsFinite(CodexNativeContextWindowBox.Value) || CodexNativeContextWindowBox.Value < 1 ||
                CodexNativeContextWindowBox.Value > int.MaxValue || Math.Truncate(CodexNativeContextWindowBox.Value) != CodexNativeContextWindowBox.Value)
            {
                await ShowMessageAsync("上下文容量无效", "请输入正整数 tokens。", null);
                return;
            }
            contextWindow = (int)CodexNativeContextWindowBox.Value;
        }

        _savingCodexNativeContext = true;
        SetCodexIntegrationBusy(_codexIntegrationBusy);
        try
        {
            var result = _codexIntegrationManager.ApplyNativeContext(contextWindow);
            CodexNativeContextWindowBox.Value = result.ModelContextWindow ?? double.NaN;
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
