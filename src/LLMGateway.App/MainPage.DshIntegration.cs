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
            DshIntegrationStatusText.Text = "未找到 DSH 配置文件，请选择 cordis.patch.yml。";
        }
        else if (!File.Exists(path))
        {
            DshIntegrationStatusText.Text = "找不到所选的 DSH 配置文件，请选择实际使用的 desktop 或 web 配置。";
        }
        else
        {
            DshIntegrationStatusText.Text = "将只更新已有模型的思考强度，写入前会预览变更并自动备份原文件。";
        }
    }

    private void DshIntegrationPickButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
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
            await ShowMessageAsync("无法选择 DSH 配置", "未修改任何文件，请重试。", exception);
        }
    }, nameof(DshIntegrationPickButton_Click), ShowAsyncEventFailure);

    private void DshIntegrationSyncButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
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
            await ShowMessageAsync("provider 路由 ID 不能为空", "请填写路由 ID（默认为 llm-gateway）。", null);
            return;
        }

        if (_snapshot is null)
        {
            await ReloadAsync();
        }

        if (_snapshot is null)
        {
            await ShowMessageAsync("无法读取网关配置", "网关模型配置尚未加载，请稍后重试。", null);
            return;
        }

        var gatewayModels = StoredGatewayReasoningCatalog.Build(_snapshot);
        if (gatewayModels.Count == 0)
        {
            await ShowMessageAsync("没有可同步的模型", "当前没有可用于客户端的已启用模型。", null);
            return;
        }

        SetDshIntegrationBusy(true);
        try
        {
            var snapshot = DshProfileConfigurationFile.Read(path);
            var update = DshReasoningEffortSynchronizer.Update(snapshot.Text, providerId, gatewayModels);
            if (update.Changes.Count == 0)
            {
                DshIntegrationStatusText.Text = "DSH 思考强度已是最新，无需更新。";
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
            if (await GatewayDialog.ShowAsync(confirm) != ContentDialogResult.Primary) return;

            var write = DshProfileConfigurationFile.Write(snapshot, update.Text);
            await _repository.SetAppSettingAsync(DshProfilePathSettingKey, snapshot.Path);
            await _repository.SetAppSettingAsync(DshProviderIdSettingKey, providerId);
            DshIntegrationStatusText.Text = $"已同步 {update.Changes.Count} 个模型的思考强度（备份：{write.BackupPath}）。";
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            DshIntegrationStatusText.Text = "同步未完成，原文件和备份未修改。";
            await ShowMessageAsync(
                "未能同步 DSH 思考强度",
                "无法同步 DSH 思考强度。请检查配置文件格式、provider 路由 ID，以及是否有其他程序同时修改该文件。",
                exception);
        }
        finally
        {
            SetDshIntegrationBusy(false);
        }
    }, nameof(DshIntegrationSyncButton_Click), ShowAsyncEventFailure);

    private void SetDshIntegrationBusy(bool busy)
    {
        _dshIntegrationBusy = busy;
        DshIntegrationSyncButton.IsEnabled = !busy;
        DshIntegrationPickButton.IsEnabled = !busy;
        DshProfilePathBox.IsEnabled = !busy;
        DshProviderIdBox.IsEnabled = !busy;
        if (busy) DshIntegrationStatusText.Text = "正在生成变更预览…";
    }

    private static string BuildDshPreview(
        string providerId,
        string path,
        IReadOnlyList<DshReasoningEffortChange> changes)
    {
        var lines = new List<string>
        {
            "目标文件：" + path,
            "provider 路由：" + providerId,
            string.Empty,
            $"将更新 {changes.Count} 个模型："
        };
        lines.AddRange(changes.Take(30).Select(static change =>
            $"{change.PublicModelId}：{change.Previous} -> {change.Updated}"));
        if (changes.Count > 30)
        {
            lines.Add($"其余 {changes.Count - 30} 个模型未展开。");
        }

        lines.Add(string.Empty);
        lines.Add("只更新匹配模型的思考强度（reasoningEfforts），不增删或停用模型。");
        lines.Add("写入前会自动备份为 cordis.patch.yml.bak-llm-gateway。");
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
