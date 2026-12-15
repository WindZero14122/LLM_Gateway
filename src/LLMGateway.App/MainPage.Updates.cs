using System.Net.Http;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private const string CheckUpdatesSetting = "Updates.CheckWhenOpened";
    private bool? _checkOnStartup;
    private bool _installingUpdate;
    private string _updateStatus = "从 GitHub 检查最新正式版。";
    private GatewayUpdateClient.Release? _availableUpdate;
    private GatewayUpdateClient.VerifiedInstaller? _downloadedUpdate;
    private CancellationTokenSource? _updateRequest;

    private async Task InitializeUpdateCheckAsync()
    {
        if (_checkOnStartup.HasValue) return;
        _checkOnStartup = await _repository.GetAppSettingAsync(CheckUpdatesSetting) == "true";
        RenderUpdateState();
        if (_checkOnStartup == true && _isLoaded && _availableUpdate is null && _updateRequest is null)
            await RunUpdateActionAsync();
    }

    private void CheckOnStartup_Click(object sender, RoutedEventArgs args) =>
        _ = UiAsyncEventGuard.RunSafeAsync(async () =>
        {
            var enabled = CheckOnStartupBox.IsChecked == true;
            CheckOnStartupBox.IsEnabled = false;
            try
            {
                await _repository.SetAppSettingAsync(CheckUpdatesSetting, enabled ? "true" : "false");
                _checkOnStartup = enabled;
            }
            finally
            {
                CheckOnStartupBox.IsChecked = _checkOnStartup;
                CheckOnStartupBox.IsEnabled = true;
            }
        }, nameof(CheckOnStartup_Click), ShowAsyncEventFailure);

    private void UpdateAction_Click(object sender, RoutedEventArgs args) =>
        _ = UiAsyncEventGuard.RunSafeAsync(RunUpdateActionAsync, nameof(UpdateAction_Click), ShowAsyncEventFailure);

    private void UpdateCancel_Click(object sender, RoutedEventArgs args) => CancelUpdate();

    private void CancelUpdate()
    {
        if (_installingUpdate) return;
        if (_updateRequest is { } request)
        {
            request.Cancel();
            return;
        }
        if (_downloadedUpdate is not null)
        {
            _downloadedUpdate.Dispose();
            _downloadedUpdate = null;
            _updateStatus = "已取消安装。";
        }
        if (_updateRequest is null)
        {
            _availableUpdate = null;
            RenderUpdateState();
        }
    }

    private void RenderUpdateState()
    {
        NavItemAbout.InfoBadge = _availableUpdate is null ? null : NavItemAbout.InfoBadge ?? new InfoBadge();
        if (!_aboutSectionInitialized) return;
        var busy = _updateRequest is not null;
        var ready = _downloadedUpdate is not null;
        UpdateStatusText.Text = _updateStatus;
        UpdateProgress.IsIndeterminate = busy && (_availableUpdate is null || ready);
        UpdateProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        UpdateActionButton.Content = ready ? "退出并安装" : _availableUpdate is not null ? "下载更新" : "检查更新";
        UpdateActionButton.IsEnabled = !busy && !_installingUpdate;
        UpdateCancelButton.Visibility = (busy || ready) && !_installingUpdate ? Visibility.Visible : Visibility.Collapsed;
        CheckOnStartupBox.IsChecked = _checkOnStartup == true;
        CheckOnStartupBox.IsEnabled = _checkOnStartup.HasValue && !_installingUpdate;
    }

    private async Task<bool> RecheckBeforeInstallingAsync(GatewayUpdateClient.VerifiedInstaller package)
    {
        using var request = new CancellationTokenSource();
        _updateRequest = request;
        _updateStatus = "正在确认安装包仍是最新正式版…";
        RenderUpdateState();
        try
        {
            if (await package.IsStillCurrentAsync(new GatewayUpdateClient(), request.Token))
                return true;

            package.Dispose();
            _downloadedUpdate = null;
            _availableUpdate = null;
            _updateStatus = "此版本已撤回或替换。请重新检查更新。";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            package.Dispose();
            _downloadedUpdate = null;
            _availableUpdate = null;
            _updateStatus = "已取消安装。";
        }
        catch (HttpRequestException error) when ((int?)error.StatusCode is 403 or 429)
        {
            _updateStatus = "暂时无法查询 GitHub（请求被限制），没有安装。请稍后重试。";
        }
        catch (Exception)
        {
            _updateStatus = "无法重新确认官方安装包，没有安装。请检查网络后重试，或取消后重新检查更新。";
        }
        finally
        {
            _updateRequest = null;
            RenderUpdateState();
        }
        return false;
    }

    private async Task RunUpdateActionAsync()
    {
        if (_updateRequest is not null || _installingUpdate) return;
        if (_downloadedUpdate is { } verified)
        {
            if (App.GetInstalledDirectory() is null)
            {
                CancelUpdate();
                _updateStatus = "未能确认原安装目录，请从上方「版本记录」手动更新。";
                RenderUpdateState();
                return;
            }
            if (!await RecheckBeforeInstallingAsync(verified)) return;
            _installingUpdate = true;
            RenderUpdateState();
            if (!await ((App)Application.Current).ExitForUpdateAsync(verified))
            {
                _installingUpdate = false;
                _updateStatus = "未退出。请处理未保存的更改后重试。";
                RenderUpdateState();
            }
            return;
        }

        using var request = new CancellationTokenSource();
        _updateRequest = request;
        var release = _availableUpdate;
        _updateStatus = release is null ? "正在检查更新…" : $"正在下载 v{release.Version}…";
        if (_aboutSectionInitialized) UpdateProgress.Value = 0;
        RenderUpdateState();
        try
        {
            var client = new GatewayUpdateClient();
            if (release is null)
            {
                var latest = await client.CheckAsync(request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (latest is null)
                {
                    _updateStatus = "已是最新正式版。";
                }
                else if (App.GetInstalledDirectory() is null)
                {
                    _updateStatus = $"发现 v{latest.Version}。未能确认原安装目录，请从上方「版本记录」手动更新。";
                }
                else
                {
                    _availableUpdate = latest;
                    _updateStatus = $"发现新版本 v{latest.Version}（{latest.Size / 1048576d:0.#} MB）。下载后由你决定何时安装。";
                }
                return;
            }

            var progress = new Progress<int>(percent =>
            {
                if (ReferenceEquals(request, _updateRequest) && _aboutSectionInitialized)
                {
                    UpdateProgress.Value = percent;
                    UpdateStatusText.Text = percent == 100 ? "正在校验安装包…" : $"正在下载 v{release.Version} · {percent}%";
                }
            });
            var package = await client.DownloadAsync(release, progress, request.Token);
            if (request.IsCancellationRequested)
            {
                package.Dispose();
                request.Token.ThrowIfCancellationRequested();
            }
            _downloadedUpdate = package;
            _updateStatus = $"v{release.Version} 校验通过。安装会停止网关，保留原目录、设置和数据。完成后请手动打开。";
        }
        catch (Exception error)
        {
            _availableUpdate = null;
            _updateStatus = error switch
            {
                OperationCanceledException when request.IsCancellationRequested => "已取消。",
                OperationCanceledException => "连接超时，请稍后重试。",
                HttpRequestException => "无法从 GitHub 获取更新，请检查网络后重试。",
                InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException
                    => "无法验证发布信息或安装包，已停止更新。请稍后重试。",
                IOException or UnauthorizedAccessException => "无法保存安装包，请检查可用空间和目录权限后重试。",
                _ => "更新失败，请稍后重试或从上方「版本记录」手动更新。"
            };
        }
        finally
        {
            _updateRequest = null;
            RenderUpdateState();
        }
    }
}
