using LLMGateway.Core.Integrations;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private const string DshProfilePathSettingKey = "Dsh.ProfilePath";
    private const string DshProviderIdSettingKey = "Dsh.ProviderId";
    private const string DefaultDshProviderId = "llm-gateway";
    private bool _dshIntegrationBusy;

    private async Task InitializeDshIntegrationAsync()
    {
        var configuredPath = await _repository.GetAppSettingAsync(DshProfilePathSettingKey).ConfigureAwait(true);
        var configuredProvider = await _repository.GetAppSettingAsync(DshProviderIdSettingKey).ConfigureAwait(true);
        DshProfilePathBox.Text = string.IsNullOrWhiteSpace(configuredPath)
            ? ResolveDefaultDshProfilePath()
            : configuredPath;
        DshProviderIdBox.Text = string.IsNullOrWhiteSpace(configuredProvider)
            ? DefaultDshProviderId
            : configuredProvider;
        RefreshDshIntegrationStatus();
    }

    private void RefreshDshIntegrationStatus()
    {
        var path = DshProfilePathBox.Text.Trim();
        DshIntegrationSyncButton.IsEnabled = !_dshIntegrationBusy;
        DshIntegrationPickButton.IsEnabled = !_dshIntegrationBusy;
        DshProfilePathBox.IsEnabled = !_dshIntegrationBusy;
        DshProviderIdBox.IsEnabled = !_dshIntegrationBusy;
        if (string.IsNullOrWhiteSpace(path))
        {
            DshIntegrationStatusText.Text = "未找到 DSH profile 配置；请选择 cordis.patch.yml。";
        }
        else if (!File.Exists(path))
        {
            DshIntegrationStatusText.Text = "目标 DSH profile 配置不存在；请选择实际使用的 desktop 或 web profile。";
        }
        else
        {
            DshIntegrationStatusText.Text = "将读取该 profile，只更新匹配模型的 reasoningEfforts；写入前显示差异并保留一份固定备份。";
        }
    }

    private async void DshIntegrationPickButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add(".yml");
            picker.FileTypeFilter.Add(".yaml");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, ((App)Application.Current).MainWindowHandle);
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            DshProfilePathBox.Text = file.Path;
            RefreshDshIntegrationStatus();
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能选择 DSH 配置", "没有修改任何 DSH 文件。", exception);
        }
    }

    private async void DshIntegrationSyncButton_Click(object sender, RoutedEventArgs e)
    {
        if (_dshIntegrationBusy) return;

        var path = DshProfilePathBox.Text.Trim();
        var providerId = DshProviderIdBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            await ShowMessageAsync("请选择 DSH 配置", "请先选择实际使用的 cordis.patch.yml。", null);
            return;
        }

        if (string.IsNullOrWhiteSpace(providerId))
        {
            await ShowMessageAsync("provider 路由 ID 不能为空", "默认路由 ID 是 llm-gateway。", null);
            return;
        }

        if (_snapshot is null)
        {
            await ReloadAsync();
        }

        if (_snapshot is null)
        {
            await ShowMessageAsync("无法读取网关配置", "网关模型配置尚未加载；没有修改任何 DSH 文件。", null);
            return;
        }

        var gatewayModels = StoredGatewayReasoningCatalog.Build(_snapshot);
        if (gatewayModels.Count == 0)
        {
            await ShowMessageAsync("没有可同步的模型", "当前没有已启用且可映射到下游 ID 的网关模型。", null);
            return;
        }

        SetDshIntegrationBusy(true);
        try
        {
            var snapshot = DshProfileConfigurationFile.Read(path);
            var update = DshReasoningEffortSynchronizer.Update(snapshot.Text, providerId, gatewayModels);
            if (update.Changes.Count == 0)
            {
                DshIntegrationStatusText.Text = "DSH 思考强度声明已是最新；没有写入文件。";
                return;
            }

            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "同步 DSH 思考强度？",
                PrimaryButtonText = "写入配置",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                Content = new ScrollViewer
                {
                    MaxHeight = 420,
                    Content = new TextBlock
                    {
                        Text = BuildDshPreview(providerId, snapshot.Path, update.Changes),
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

            var write = DshProfileConfigurationFile.Write(snapshot, update.Text);
            await _repository.SetAppSettingAsync(DshProfilePathSettingKey, snapshot.Path);
            await _repository.SetAppSettingAsync(DshProviderIdSettingKey, providerId);
            DshIntegrationStatusText.Text = $"已同步 {update.Changes.Count} 个模型的思考强度。回退备份：{write.BackupPath}";
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            DshIntegrationStatusText.Text = "本次同步未完成；DSH 配置和原备份保持不变。";
            await ShowMessageAsync(
                "未能同步 DSH 思考强度",
                "为保护手工配置，遇到格式歧义、目标路由缺失或并发编辑时会停止。请检查所选 profile 和 provider 路由 ID。",
                exception);
        }
        finally
        {
            SetDshIntegrationBusy(false);
        }
    }

    private void SetDshIntegrationBusy(bool busy)
    {
        _dshIntegrationBusy = busy;
        DshIntegrationSyncButton.IsEnabled = !busy;
        DshIntegrationPickButton.IsEnabled = !busy;
        DshProfilePathBox.IsEnabled = !busy;
        DshProviderIdBox.IsEnabled = !busy;
        if (busy) DshIntegrationStatusText.Text = "正在读取 DSH 配置并生成差异预览……";
    }

    private static string BuildDshPreview(
        string providerId,
        string path,
        IReadOnlyList<DshReasoningEffortChange> changes)
    {
        var lines = new List<string>
        {
            "目标配置：" + path,
            "provider 路由：" + providerId,
            string.Empty,
            $"将更新 {changes.Count} 个模型："
        };
        lines.AddRange(changes.Take(30).Select(static change =>
            $"{change.PublicModelId}：{change.Previous} -> {change.Updated}"));
        if (changes.Count > 30)
        {
            lines.Add($"另有 {changes.Count - 30} 个模型未在此处展开。");
        }

        lines.Add(string.Empty);
        lines.Add("只会替换匹配模型的 reasoningEfforts；不会新增、删除或停用模型。");
        lines.Add("写入前会再次校验文件哈希，并保留 cordis.patch.yml.bak-llm-gateway。");
        return string.Join(Environment.NewLine, lines);
    }

    private static string ResolveDefaultDshProfilePath()
    {
        var configuredHome = Environment.GetEnvironmentVariable("DSH_HOME");
        var dshHome = string.IsNullOrWhiteSpace(configuredHome)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh")
            : Environment.ExpandEnvironmentVariables(configuredHome.Trim());
        var candidates = new[]
        {
            Path.Combine(dshHome, "profiles", "desktop", "cordis.patch.yml"),
            Path.Combine(dshHome, "profiles", "web", "cordis.patch.yml")
        };
        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }
}
