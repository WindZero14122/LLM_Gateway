using System.Collections.ObjectModel;
using LLMGateway.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private readonly ObservableCollection<CodexModelOrderItem> _codexModelOrderItems = new();

    private async Task LoadCodexModelOrderAsync()
    {
        _updatingCodexModelOrder = true;
        try
        {
            _savedCodexModelOrder = await _repository
                .GetAppSettingAsync(CodexModelSelectorOrder.SettingKey)
                .ConfigureAwait(true);
            await RefreshCodexModelOrderListAsync().ConfigureAwait(true);
        }
        finally
        {
            _updatingCodexModelOrder = false;
        }
    }

    private async Task RefreshCodexModelOrderListAsync()
    {
        var status = _codexIntegrationManager.GetStatus();
        if (!status.IsApplied)
        {
            _codexModelOrderItems.Clear();
            CodexModelOrderList.ItemsSource = _codexModelOrderItems;
            CodexModelOrderStatusText.Text = "连接 Codex 后可在此调整模型选择器顺序。";
            UpdateCodexModelOrderButtons();
            return;
        }
        if (!status.SupportFilesPresent)
        {
            _codexModelOrderItems.Clear();
            CodexModelOrderList.ItemsSource = _codexModelOrderItems;
            CodexModelOrderStatusText.Text = status.IsApplied
                ? "连接文件不完整，暂时无法读取 Codex 模型列表。"
                : "连接 Codex 后可在此调整模型选择器顺序。";
            UpdateCodexModelOrderButtons();
            return;
        }

        var catalog = await File.ReadAllTextAsync(status.CatalogPath).ConfigureAwait(true);
        LoadCodexModelOrderItems(catalog, _savedCodexModelOrder);
    }

    private void LoadCodexModelOrderItems(string catalog, string? serializedOrder)
    {
        var items = ParseCodexModelOrderCatalog(catalog, serializedOrder);
        _codexModelOrderItems.Clear();
        foreach (var item in items)
        {
            _codexModelOrderItems.Add(item);
        }
        if (!ReferenceEquals(CodexModelOrderList.ItemsSource, _codexModelOrderItems))
        {
            CodexModelOrderList.ItemsSource = _codexModelOrderItems;
        }
        CodexModelOrderStatusText.Text = items.Count == 0
            ? "当前没有可排序的 Codex 模型。"
            : $"共 {items.Count} 个模型。拖动或使用“上移/下移”调整，保存后需重启 Codex。";
        if (items.Count > 0)
        {
            CodexModelOrderList.SelectedIndex = 0;
        }
        UpdateCodexModelOrderButtons();
    }

    private void CodexModelOrderRefreshButton_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (CodexSyncState.IsBlocked()) return;
        await LoadCodexModelOrderAsync();
    }, nameof(CodexModelOrderRefreshButton_Click), ShowAsyncEventFailure);

    private void CodexConnectionView_ModelOrderChanged(object? sender, Controls.CodexModelOrderChangedEventArgs args)
        => UpdateCodexModelOrderButtons();

    private void CodexModelOrderList_SelectionChanged(object sender, SelectionChangedEventArgs args)
        => UpdateCodexModelOrderButtons();

    private void CodexModelOrderMoveUpButton_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
        => MoveSelectedCodexModel(-1);

    private void CodexModelOrderMoveDownButton_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
        => MoveSelectedCodexModel(1);

    private void CodexModelOrderResetButton_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_savingCodexModelOrder) return;
        await SaveCodexModelOrderAsync(null).ConfigureAwait(true);
    }, nameof(CodexModelOrderResetButton_Click), ShowAsyncEventFailure);

    private void CodexModelOrderSaveButton_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_savingCodexModelOrder) return;
        var serialized = CodexModelSelectorOrder.Serialize(
            _codexModelOrderItems.Select(static item => item.Slug));
        await SaveCodexModelOrderAsync(serialized).ConfigureAwait(true);
    }, nameof(CodexModelOrderSaveButton_Click), ShowAsyncEventFailure);

    private void MoveSelectedCodexModel(int delta)
    {
        var index = CodexModelOrderList.SelectedIndex;
        var target = index + delta;
        if (CodexSyncState.IsBlocked() || index < 0 || target < 0 || target >= _codexModelOrderItems.Count) return;
        _codexModelOrderItems.Move(index, target);
        CodexModelOrderList.SelectedIndex = target;
        UpdateCodexModelOrderButtons();
    }

    private void UpdateCodexModelOrderButtons()
    {
        var index = CodexModelOrderList.SelectedIndex;
        var enabled = !CodexSyncState.IsBlocked() && !_updatingCodexModelOrder;
        CodexModelOrderList.IsEnabled = enabled;
        CodexModelOrderRefreshButton.IsEnabled = enabled;
        CodexModelOrderMoveUpButton.IsEnabled = enabled && index > 0;
        CodexModelOrderMoveDownButton.IsEnabled = enabled && index >= 0 && index < _codexModelOrderItems.Count - 1;
        CodexModelOrderSaveButton.IsEnabled = enabled && _codexModelOrderItems.Count > 0;
        CodexModelOrderResetButton.IsEnabled = enabled && !string.IsNullOrWhiteSpace(_savedCodexModelOrder);
    }

    private async Task SaveCodexModelOrderAsync(string? serialized)
    {
        if (CodexSyncState.IsBlocked()) return;
        var requested = serialized ?? string.Empty;
        if (string.Equals(requested, _savedCodexModelOrder, StringComparison.Ordinal))
        {
            CodexModelOrderStatusText.Text = "顺序没有变化。";
            return;
        }

        _savingCodexModelOrder = true;
        SetCodexIntegrationBusy(_codexIntegrationBusy);
        var saved = false;
        try
        {
            var catalogBeforeSync = await TryReadCodexModelOrderCatalogAsync().ConfigureAwait(true);
            var statusMessage = "正在保存顺序并同步模型目录…";
            CodexModelOrderStatusText.Text = statusMessage;
            await _repository.SetAppSettingAsync(CodexModelSelectorOrder.SettingKey, requested).ConfigureAwait(true);
            saved = true;
            _savedCodexModelOrder = requested;
            var outcome = await RefreshCodexCatalogAfterModelSaveAsync(CodexCatalogSyncOrigin.ModelOrder).ConfigureAwait(true);
            statusMessage = outcome switch
            {
                CodexCatalogSyncOutcome.NotConnected => "顺序已保存，将在下次连接 Codex 时生效。",
                CodexCatalogSyncOutcome.SynchronizedAwaitingRestart => "顺序已保存并同步，请重启 Codex 后生效。",
                CodexCatalogSyncOutcome.AppliedWithWarning => "顺序已同步，请重启 Codex 生效。请查看连接页提示。",
                _ => "顺序已保存，但模型目录未同步。请稍后点击“同步模型目录”。"
            };
            if (outcome.WasCatalogApplied() || catalogBeforeSync is null)
            {
                await RefreshCodexModelOrderListAsync().ConfigureAwait(true);
            }
            else
            {
                LoadCodexModelOrderItems(catalogBeforeSync, _savedCodexModelOrder);
            }
            CodexModelOrderStatusText.Text = statusMessage;
        }
        catch (Exception exception)
        {
            if (!saved)
            {
                _savedCodexModelOrder = await _repository
                    .GetAppSettingAsync(CodexModelSelectorOrder.SettingKey)
                    .ConfigureAwait(true);
                await RefreshCodexModelOrderListAsync().ConfigureAwait(true);
            }
            CodexModelOrderStatusText.Text = saved
                ? "顺序已保存，但模型目录同步失败，请稍后重试。"
                : "顺序未保存，已保留原顺序。";
            await ShowMessageAsync(saved ? "目录同步未完成" : "未能保存模型顺序",
                CodexModelOrderStatusText.Text, exception).ConfigureAwait(true);
        }
        finally
        {
            _savingCodexModelOrder = false;
            SetCodexIntegrationBusy(_codexIntegrationBusy);
        }
    }

    private async Task<string?> TryReadCodexModelOrderCatalogAsync()
    {
        var status = _codexIntegrationManager.GetStatus();
        if (!status.IsApplied || !status.SupportFilesPresent)
        {
            return null;
        }

        try
        {
            return await File.ReadAllTextAsync(status.CatalogPath).ConfigureAwait(true);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static IReadOnlyList<CodexModelOrderItem> ParseCodexModelOrderCatalog(
        string catalogJson,
        string? serializedOrder)
    {
        using var document = System.Text.Json.JsonDocument.Parse(catalogJson);
        var models = document.RootElement.GetProperty("models").EnumerateArray()
            .Where(static model => model.TryGetProperty("slug", out var slug) &&
                slug.ValueKind == System.Text.Json.JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(slug.GetString()) &&
                (!model.TryGetProperty("visibility", out var visibility) ||
                 visibility.ValueKind != System.Text.Json.JsonValueKind.String ||
                 !string.Equals(visibility.GetString(), "hide", StringComparison.OrdinalIgnoreCase)))
            .Select(static model =>
            {
                var slug = model.GetProperty("slug").GetString()!;
                var displayName = model.TryGetProperty("display_name", out var name) &&
                    name.ValueKind == System.Text.Json.JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(name.GetString())
                        ? name.GetString()!
                        : slug;
                return new CodexModelOrderItem(slug, displayName);
            })
            .ToArray();
        var bySlug = models.ToDictionary(static item => item.Slug, StringComparer.Ordinal);
        return CodexModelSelectorOrder.ResolveOrder(models.Select(static item => item.Slug), serializedOrder)
            .Select(slug => bySlug[slug])
            .ToArray();
    }
}

public sealed record CodexModelOrderItem(string Slug, string DisplayName)
{
    public string DetailText => Slug;
}
