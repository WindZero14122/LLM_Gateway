using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Windowing;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Windows.Storage.Pickers;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace FluentSetup;

public partial class App : Application
{
    private Window? window;
    public App() => InitializeComponent();
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        window = new MainWindow();
        window.Activate();
    }
}

public sealed partial class MainWindow : Window
{
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(nint h);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeWaitHandle OpenEventW(uint desiredAccess, int inheritHandle, string name);

    private static bool CanRequestGatewayExit()
    {
        // Match the engine's exit event and EVENT_MODIFY_STATE access, without signaling it.
        using var handle = OpenEventW(0x0002, 0, @"Local\LLMGateway.SingleInstance.InstallerExit");
        return !handle.IsInvalid;
    }
    private readonly string arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "ARM64" : "x64";
    private readonly Version product = typeof(App).Assembly.GetName().Version ?? throw new InvalidOperationException();
    private readonly nint hwnd;
    private bool busy;
    private string? installedDirectory;
    private readonly string engine;
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{A4DD2E28-7463-4C51-9C6B-2B4171495BC2}_is1";

    public MainWindow()
    {
        InitializeComponent();
        hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragRegion);
        var scale = GetDpiForWindow(hwnd) / 96d;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int width = Math.Min((int)(536 * scale), area.Width), height = Math.Min((int)(460 * scale), area.Height);
        AppWindow.MoveAndResize(new(area.X+(area.Width-width)/2,area.Y+(area.Height-height)/2,width,height));
        AppWindow.Closing += (_,e) => e.Cancel = busy;
        Logo.Source = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory,"Logo.png")));
        engine = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Engine", "Setup.exe"));
        VersionLabel.Text = $"版本 {product.ToString(3)}   ·   Windows {arch}";
        using var key = Registry.CurrentUser.OpenSubKey(Key);
        string? previous = key?.GetValue("Inno Setup: App Path") as string;
        Location.TextChanged += (_,_) => RefreshSpace();
        Location.Text = string.IsNullOrWhiteSpace(previous) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","LLMGateway") : previous;
        Desktop.IsOn = (key?.GetValue("Inno Setup: Selected Tasks") as string)?.Split(',').Contains("desktopicon") == true;
        if (!string.IsNullOrWhiteSpace(previous)) Install.Content = "重新安装";
        if (Version.TryParse(key?.GetValue("DisplayVersion") as string,out var current))
        {
            var installed = new Version(current.Major, current.Minor, Math.Max(0, current.Build));
            var incoming = new Version(product.Major, product.Minor, product.Build);
            if (installed < incoming) Install.Content = "更新";
            if (installed > incoming) { Install.IsEnabled = false; Error("已安装更高版本，请使用最新安装包。"); }
        }
    }

    private void RefreshSpace()
    {
        Space.Text = "请选择本地磁盘中的安装文件夹";
        try
        {
            var path = Location.Text.Trim();
            if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || !path.StartsWith(path[0]+@":\",StringComparison.Ordinal)) return;
            var drive = new DriveInfo(path[..3]);
            if (drive.DriveType != DriveType.Fixed) return;
            Space.Text = $"{drive.Name[..2]} 可用空间  {drive.AvailableFreeSpace / 1073741824d:N1} GB";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
    }

    private void Error(string message)
    {
        Notice.Severity = InfoBarSeverity.Error;
        Notice.Message = message;
        Notice.IsOpen = true;
    }
    private void Dismiss(object sender,RoutedEventArgs e) => Close();

    private void Finish(object sender, RoutedEventArgs e)
    {
        if (installedDirectory is not { } directory) return;
        if (LaunchGateway.IsChecked == true)
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo(Path.Combine(directory, "LLMGateway.exe"))
                {
                    UseShellExecute = false,
                    WorkingDirectory = directory
                }) ?? throw new InvalidOperationException();
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Error("安装已完成，但无法启动 LLM Gateway。请重试，或取消勾选后关闭安装程序。");
                return;
            }
        }
        Close();
    }
    private async void Pick(object sender,RoutedEventArgs e)
    {
        Browse.IsEnabled = false;
        try
        {
            var picker = new FolderPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker,hwnd);
            picker.FileTypeFilter.Add("*");
            var folder = await picker.PickSingleFolderAsync();
            if (folder != null) Location.Text = folder.Name.Equals("LLMGateway",StringComparison.OrdinalIgnoreCase) ? folder.Path : Path.Combine(folder.Path,"LLMGateway");
        }
        catch { Error("无法打开文件夹选择器，请手动输入路径。"); }
        finally { Browse.IsEnabled = true; }
    }

    private async void Confirm(object sender,RoutedEventArgs e)
    {
        if (busy) return;
        busy = true;
        Install.IsEnabled = false;
        Notice.IsOpen = false;
        try
        {
            var path = Location.Text.Trim();
            if (path.Length < 4 || path.Length > 220 || !char.IsAsciiLetter(path[0]) || path[1..3] != @":\" ||
                path[3..].Split('\\').Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
                new DriveInfo(path[..3]).DriveType != DriveType.Fixed || File.Exists(path))
            { Error("请输入有效的本地安装目录，例如 D:\\LLMGateway。"); return; }
            if (Directory.Exists(path) && !File.Exists(Path.Combine(path,"LLMGateway.exe")) && Directory.EnumerateFileSystemEntries(path).Any())
            { Error("该文件夹已有其他文件，请选择空文件夹或原安装目录。"); return; }
            var confirmedGatewayExit = CanRequestGatewayExit();
            if (confirmedGatewayExit)
            {
                var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = "确认安装 LLM Gateway？",
                    Content = $"安装位置：{path}\n\n安装程序将请求退出正在运行的网关，当前连接可能中断。",
                    PrimaryButtonText = "继续安装", CloseButtonText = "返回", DefaultButton = ContentDialogButton.Close };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            }
            Cancel.IsEnabled = Location.IsEnabled = Browse.IsEnabled = Desktop.IsEnabled = false;
            Progress.Visibility = ProgressText.Visibility = Visibility.Visible;
            Progress.IsIndeterminate = true;
            Progress.Value = 0;
            Install.Content = "正在安装…";
            ProgressText.Text = "正在验证安装包…";
            using var stream = File.OpenRead(engine);
            string expected = File.ReadAllText(Path.ChangeExtension(engine, ".sha256")).Trim();
            if (Convert.ToHexString(await SHA256.HashDataAsync(stream)) != expected) { Error("安装包校验失败，请重新解压完整试用包。"); return; }
            ProgressText.Text = "正在准备安装…";
            var progressDirectory = Directory.CreateTempSubdirectory("Gateway-progress-");
            var progressFile = Path.Combine(progressDirectory.FullName, "state");
            try
            {
            var start = new ProcessStartInfo(engine) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(engine)!,
                ArgumentList = { "/VERYSILENT", "/SP-", "/NORESTART", "/SUPPRESSMSGBOXES", "/DIR="+path, Desktop.IsOn ? "/TASKS=desktopicon" : "/TASKS=!desktopicon" } };
            if (!confirmedGatewayExit)
            {
                start.ArgumentList.Add("/NOEXITGATEWAY=1");
                start.ArgumentList.Add("/NOCLOSEAPPLICATIONS");
            }
            start.Environment["LLMGATEWAY_SETUP_PROGRESS"] = progressFile;
            using var process = Process.Start(start) ?? throw new IOException();
            var exit = process.WaitForExitAsync();
            var data = new byte[4];
            while (await Task.WhenAny(exit, Task.Delay(100)) != exit)
            {
                try
                {
                    using var state = new FileStream(progressFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (state.Length != 4 || state.Read(data) != 4 || data[3] != '\n') continue;
                    if (data[0] is < 48 or > 57 || data[1] is < 48 or > 57 || data[2] is < 48 or > 57) continue;
                    int percent = (data[0]-48)*100 + (data[1]-48)*10 + data[2]-48;
                    if (percent <= Progress.Value || percent > 100) continue;
                    Progress.IsIndeterminate = false;
                    Progress.Value = percent;
                    ProgressText.Text = percent == 100 ? "文件部署完成，正在等待安装结果…" : $"正在部署应用文件 · {percent}%";
                }
                catch (IOException) { }
            }
            await exit;
            if (process.ExitCode != 0)
            {
                Error(!confirmedGatewayExit && process.ExitCode == 7
                    ? "安装未继续。请退出正在运行的 LLM Gateway，或再次点击安装并确认退出。"
                    : $"安装未完成（代码 {process.ExitCode}）。请检查目录权限、空间或文件占用。");
                return;
            }
            installedDirectory = path;
            Options.Visibility = Install.Visibility = Cancel.Visibility = Visibility.Collapsed;
            LaunchGateway.Visibility = Done.Visibility = Visibility.Visible;
            Notice.Severity = InfoBarSeverity.Success;
            Notice.Message = "安装已完成。";
            Notice.IsOpen = true;
            Done.Focus(FocusState.Programmatic);
            }
            finally
            {
                try { File.Delete(progressFile); progressDirectory.Delete(); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch { Error("无法访问安装目录或安装包，请检查路径并确认已完整解压。"); }
        finally
        {
            busy = false;
            Progress.Visibility = ProgressText.Visibility = Visibility.Collapsed;
            Cancel.IsEnabled = Install.IsEnabled = Location.IsEnabled = Browse.IsEnabled = Desktop.IsEnabled = true;
            if (installedDirectory is null && Notice.IsOpen) Install.Content = "重试";
        }
    }
}
