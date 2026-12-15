using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private MediaMcpDependencies _mediaTools = new(null, null, null);
    private string? _mediaProjectFolder;
    private string? _mediaFfmpegFolder;

    private void MediaMcpCard_Loaded(object sender, RoutedEventArgs e)
    {
        MaterialCard_Loaded(sender, e);
        RefreshMediaMcp();
    }
    private void MediaMcpPrimaryActions_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Grid grid && MediaMcpCopyCodex is { } codex && MediaMcpCopyJson is { } json)
            ArrangeMediaMcpActions(grid, e.NewSize.Width, codex, json);
    }

    private void MediaMcpToolActions_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Grid grid && MediaMcpPickToolsButton is { } pick && MediaMcpToolFolderReset is { } reset)
            ArrangeMediaMcpActions(grid, e.NewSize.Width, pick, reset);
    }

    private static void ArrangeMediaMcpActions(Grid grid, double width, Button second, Button third)
    {
        // Use the measured card content, not the outer window (which may have an open navigation pane).
        var inline = width >= 420;
        grid.ColumnSpacing = inline ? 8 : 0;
        grid.RowSpacing = inline ? 0 : 8;
        Grid.SetRow(second, inline ? 0 : 1);
        Grid.SetRow(third, inline ? 0 : 2);
        Grid.SetColumn(second, inline ? 1 : 0);
        Grid.SetColumn(third, inline ? 2 : 0);
    }

    private void MediaMcpRefresh_Click(object sender, RoutedEventArgs e) => RefreshMediaMcp();

    private void RefreshMediaMcp()
    {
        _mediaTools = MediaMcpDependencies.Discover(
            [Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
             Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine)],
            _mediaFfmpegFolder);
        MediaMcpFFmpegStatus.Text = $"FFmpeg：{_mediaTools.FFmpeg ?? "未找到"}";
        MediaMcpFFprobeStatus.Text = $"ffprobe：{_mediaTools.FFprobe ?? "未找到"}";
        MediaMcpPythonStatus.Text = $"Python（需 3.10+）：{_mediaTools.Python ?? "未找到"}";
        MediaMcpFFmpegDownload.Visibility = _mediaTools.FFmpeg is null || _mediaTools.FFprobe is null
            ? Visibility.Visible : Visibility.Collapsed;
        MediaMcpPythonDownload.Visibility = _mediaTools.Python is null ? Visibility.Visible : Visibility.Collapsed;
        MediaMcpToolFolderReset.Visibility = _mediaFfmpegFolder is not null ? Visibility.Visible : Visibility.Collapsed;
        var available = File.Exists(MediaMcpDesktopConfig.ScriptPath(AppContext.BaseDirectory));
        var hasProject = MediaMcpDesktopConfig.CanUseProject(_mediaProjectFolder);
        MediaMcpProjectPath.Text = hasProject ? _mediaProjectFolder! : "尚未选择素材目录";
        MediaMcpCopyJson.IsEnabled = MediaMcpCopyCodex.IsEnabled = available && hasProject && _mediaTools.Ready;
        MediaMcpStatus.Text = !available ? "剪辑组件缺失，请修复安装。" :
            !_mediaTools.Ready ? "剪辑工具未就绪。展开下方设置补齐工具后，即可复制配置。" :
            !hasProject ? "选一个专门存放这次剪辑素材的目录。" : "复制配置并添加到客户端后，把原片放进项目的 inbox。";
    }

    private async Task<string?> PickMediaMcpFolderAsync()
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, ((App)Application.Current).MainWindowHandle);
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    private void MediaMcpPickProject_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(
        async () =>
        {
            var path = await PickMediaMcpFolderAsync();
            if (path is null) return;
            if (!MediaMcpDesktopConfig.CanUseProject(path))
            {
                MediaMcpStatus.Text = "请选择本机上的专用文件夹，不要选择磁盘根目录。";
                return;
            }
            _mediaProjectFolder = path;
            RefreshMediaMcp();
        }, nameof(MediaMcpPickProject_Click), ShowAsyncEventFailure);

    private void MediaMcpPickTools_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(
        async () =>
        {
            var path = await PickMediaMcpFolderAsync();
            if (path is null) return;
            _mediaFfmpegFolder = path;
            RefreshMediaMcp();
        }, nameof(MediaMcpPickTools_Click), ShowAsyncEventFailure);

    private void MediaMcpToolFolderReset_Click(object sender, RoutedEventArgs e)
    {
        _mediaFfmpegFolder = null;
        RefreshMediaMcp();
    }

    private void MediaMcpCopy_Click(object sender, RoutedEventArgs e)
    {
        RefreshMediaMcp();
        if (!MediaMcpCopyJson.IsEnabled || _mediaProjectFolder is null) return;
        var codex = ReferenceEquals(sender, MediaMcpCopyCodex);
        try
        {
            CopyTextToClipboard(MediaMcpDesktopConfig.Serialize(AppContext.BaseDirectory, _mediaProjectFolder, _mediaTools, codex));
            MediaMcpStatus.Text = codex ? "已复制 Codex TOML。添加到 Codex 配置后重启客户端。" :
                "已复制 MCP JSON。添加到支持本地 stdio 的客户端即可。";
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            MediaMcpStatus.Text = "未能复制配置，请重新检测工具并再试一次。";
        }
    }
}
