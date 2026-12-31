using System.IO;
using LLMGateway.Server;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private bool _geminiDeveloperToolsEnabled;
    private bool _geminiDeveloperToolsBusy;
    private static string GeminiDeveloperToolsDirectory => Path.Combine(AppContext.BaseDirectory, "tools", "gemini-dev");

    private async void GeminiDeveloperToolsSwitch_Loaded(object sender, RoutedEventArgs e) =>
        await LoadGeminiDeveloperToolsSettingAsync();

    private async void GeminiDeveloperToolsRetryButton_Click(object sender, RoutedEventArgs e) =>
        await LoadGeminiDeveloperToolsSettingAsync();

    private async Task LoadGeminiDeveloperToolsSettingAsync()
    {
        if (_geminiDeveloperToolsBusy)
            return;

        _geminiDeveloperToolsBusy = true;
        GeminiDeveloperToolsSwitch.IsEnabled = false;
        GeminiDeveloperToolsRetryButton.IsEnabled = false;
        try
        {
            _geminiDeveloperToolsEnabled = GeminiDeveloperToolsEndpoints.IsEnabled(
                await _repository.GetAppSettingAsync(GeminiDeveloperToolsEndpoints.SettingKey));
            GeminiDeveloperToolsSwitch.IsOn = _geminiDeveloperToolsEnabled;
            GeminiDeveloperToolsSwitch.IsEnabled = true;
            GeminiDeveloperToolsRetryButton.Visibility = Visibility.Collapsed;
            SetGeminiDeveloperToolsStatus("");
        }
        catch (Exception)
        {
            SetGeminiDeveloperToolsStatus("无法读取开关状态，请重试读取。");
            GeminiDeveloperToolsRetryButton.Visibility = Visibility.Visible;
        }
        finally
        {
            _geminiDeveloperToolsBusy = false;
            GeminiDeveloperToolsRetryButton.IsEnabled = GeminiDeveloperToolsRetryButton.Visibility == Visibility.Visible;
        }
    }

    private async void GeminiDeveloperToolsSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch { IsEnabled: true } toggle || _geminiDeveloperToolsBusy ||
            toggle.IsOn == _geminiDeveloperToolsEnabled)
            return;

        var requested = toggle.IsOn;
        _geminiDeveloperToolsBusy = true;
        toggle.IsEnabled = false;
        try
        {
            await _repository.SetAppSettingAsync(GeminiDeveloperToolsEndpoints.SettingKey, requested ? "true" : "false");
            _geminiDeveloperToolsEnabled = requested;
            SetGeminiDeveloperToolsStatus("");
        }
        catch (Exception)
        {
            toggle.IsOn = _geminiDeveloperToolsEnabled;
            SetGeminiDeveloperToolsStatus("保存失败，开关已恢复到上次保存的状态。");
        }
        finally
        {
            _geminiDeveloperToolsBusy = false;
            toggle.IsEnabled = true;
        }
    }

    private void GeminiDeveloperToolsPath_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBlock path)
            path.Text = GeminiDeveloperToolsDirectory;
    }

    private void GeminiDeveloperToolsCopyPrompt_Click(object sender, RoutedEventArgs e)
    {
        var port = (Application.Current as App)?.GatewayPort ?? GatewayHost.DefaultPort;
        var script = Path.Combine(GeminiDeveloperToolsDirectory, "gateway_dev.py").Replace("'", "''");
        CopyGeminiDeveloperToolsText($"请用 Gemini Agent 自带的命令工具实际运行网关探针并返回 JSON 和 Python 的退出码。使用已授权的 Python 解释器；如果不可访问，请报告阻塞，不安装软件或修改权限。\n\npython -B '{script}' --gateway-port {port} probe --challenge gemini-setup\nWrite-Output \"PYTHON_EXIT=$LASTEXITCODE\"", "接入指令");
    }

    private void GeminiDeveloperToolsCopyPath_Click(object sender, RoutedEventArgs e) =>
        CopyGeminiDeveloperToolsText(GeminiDeveloperToolsDirectory, "工具目录路径");

    private void CopyGeminiDeveloperToolsText(string text, string label)
    {
        try
        {
            var content = new DataPackage();
            content.SetText(text);
            Clipboard.SetContent(content);
            SetGeminiDeveloperToolsStatus($"已复制{label}。");
        }
        catch (Exception)
        {
            SetGeminiDeveloperToolsStatus($"无法复制{label}，请重试。");
        }
    }

    private void SetGeminiDeveloperToolsStatus(string message)
    {
        if (GeminiDeveloperToolsStatus is not { } status)
            return;

        status.Text = message;
        status.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
