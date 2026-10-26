using System.Text.Json;
using LLMGateway.App.Controls;
using LLMGateway.Core.Diagnostics;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace LLMGateway.DiagnosticsSmoke;

public partial class App : Application
{
    private readonly List<string> _checks = [];
    private readonly List<string> _screenshots = [];
    private Window? _window;
    private string _report = "";
    public App() { InitializeComponent(); UnhandledException += (_, e) => Finish(e.Exception); }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var arguments = Environment.GetCommandLineArgs();
        _report = arguments.SkipWhile(a => a != "--report").Skip(1).FirstOrDefault() ?? Path.Combine(AppContext.BaseDirectory, "last-result.json");
        try
        {
            // Real linked product control + isolated data root; no production database, configuration or clipboard writes.
            var directory = new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(Path.GetDirectoryName(_report)!, "diagnostics-smoke-data-" + Guid.NewGuid().ToString("N")));
            var store = new DelayedStore(new FileDiagnosticStore(directory));
            var record = new DiagnosticRecord("GW-" + Guid.NewGuid().ToString("N"), "test-request", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                "test", "POST", "/v1/responses", 502, "upstream", "test_failure", "No body retained",
                new Dictionary<string, string> { ["effective.model"] = "original-model", ["effective.timeout"] = "17" }, []);
            Check((await store.SaveAsync(record)).Saved, "隔离诊断记录已保存");
            var settings = new DiagnosticsPanel();
            var lookup = new DiagnosticsPanel();
            var content = new StackPanel { Spacing = 16, Padding = new Thickness(16) };
            content.Children.Add(settings); content.Children.Add(lookup);
            var scroll = new ScrollViewer { Content = content };
            var root = new Border { Child = scroll, Style = (Style)Resources["WindowRootStyle"] };
            _window = new Window { Title = "LLM Gateway · Diagnostic UI Smoke", Content = root };
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(920, 900));
            _window.Activate();
            await Task.Delay(250);
            var saved = false;
            await settings.InitializeAsync(store, true, false, value => { saved = value; return Task.CompletedTask; });
            await lookup.InitializeAsync(store, false, false);
            var toggle = (ToggleSwitch)settings.FindName("EnabledSwitch");
            Check(!toggle.IsOn, "默认关闭诊断模式");
            ((IToggleProvider)new ToggleSwitchAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)).Toggle();
            await Until(() => saved && toggle.IsEnabled, "开关通过真实AutomationPeer保存");
            ((IToggleProvider)new ToggleSwitchAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)).Toggle();
            await Until(() => !saved && toggle.IsEnabled, "关闭开关保存");
            Check(await store.FindAsync(record.TraceId) is not null, "关闭后保留已有诊断");
            var input = (TextBox)lookup.FindName("TraceInput");
            var status = (TextBlock)lookup.FindName("LookupStatus");
            var report = (TextBox)lookup.FindName("ReportText");
            var copy = (Button)lookup.FindName("CopyButton");
            input.Text = "invalid";
            Invoke((Button)lookup.FindName("LookupButton"));
            Check(status.Text.Contains("完整追溯码") && !copy.IsEnabled, "无效追溯码可见校验");
            input.Text = record.TraceId;
            Invoke((Button)lookup.FindName("LookupButton"));
            try { await Until(() => copy.IsEnabled, "按码查询真实文件存储"); }
            catch (Exception error) { throw new InvalidOperationException("Query status: " + status.Text + "; input: " + input.Text, error); }
            Check(report.Text.Contains("original-model") && report.Text.Contains("17") && report.Text.Contains(record.TraceId), "查询展示故障配置和同一追溯码");
            Check(DiagnosticsPanel.FormatReport(record).Contains("故障当时"), "可复制报告明确为当时配置");
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                root.RequestedTheme = theme;
                foreach (var width in new[] { 920, 480 })
                {
                    _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(width, 1000));
                    await Task.Delay(150); content.UpdateLayout();
                    Check(settings.ActualTheme == theme && lookup.ActualTheme == theme, $"{theme}/{width}继承真实主题");
                    Check(input.ActualWidth > 100 && lookup.ActualWidth <= content.ActualWidth + 1, $"{theme}/{width}查询控件有界");
                    await Capture(root, $"{theme}-{width}");
                }
            }
            input.Text = record.TraceId;
            store.DelayNext = true;
            Invoke((Button)lookup.FindName("LookupButton"));
            await Until(() => store.Pending is not null, "延迟查询已开始");
            input.Text = "changed";
            store.Pending!.SetResult();
            await Task.Delay(100);
            Check(!copy.IsEnabled && report.Visibility == Visibility.Collapsed, "过期异步查询不会覆盖新输入");
            Check(settings.XamlRoot is not null && toggle.IsTabStop && input.IsTabStop, "真实XamlRoot与键盘焦点入口可用");
            await store.ClearAsync();
            Check(await store.FindAsync(record.TraceId) is null, "清理后无法查询旧码");
            Finish(null);
        }
        catch (Exception error) { Finish(error); }
    }

    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private void Check(bool passed, string label) { if (!passed) throw new InvalidOperationException(label); _checks.Add(label); }
    private async Task Until(Func<bool> condition, string label)
    {
        for (var i = 0; i < 100; i++) { if (condition()) { _checks.Add(label); return; } await Task.Delay(30); }
        throw new TimeoutException(label);
    }
    private async Task Capture(FrameworkElement content, string label)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(content);
        var pixels = await bitmap.GetPixelsAsync();
        var data = new byte[pixels.Length];
        using (var reader = DataReader.FromBuffer(pixels)) reader.ReadBytes(data);
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, data);
        await encoder.FlushAsync(); stream.Seek(0);
        using var output = new DataReader(stream.GetInputStreamAt(0));
        await output.LoadAsync((uint)stream.Size);
        var bytes = new byte[(int)stream.Size]; output.ReadBytes(bytes);
        var path = Path.Combine(Path.GetDirectoryName(_report)!, Path.GetFileNameWithoutExtension(_report) + "-" + label + ".png");
        await File.WriteAllBytesAsync(path, bytes); _screenshots.Add(path);
    }
    private void Finish(Exception? error)
    {
        if (string.IsNullOrEmpty(_report)) return;
        File.WriteAllText(_report, JsonSerializer.Serialize(new { Passed = error is null, Checks = _checks, Screenshots = _screenshots, Error = error?.ToString() }, new JsonSerializerOptions { WriteIndented = true }));
        Environment.Exit(error is null ? 0 : 1);
    }

    private sealed class DelayedStore(IDiagnosticStore inner) : IDiagnosticStore
    {
        public bool DelayNext { get; set; }
        public TaskCompletionSource? Pending { get; private set; }
        public async Task<DiagnosticRecord?> FindAsync(string id, CancellationToken token = default)
        { if (DelayNext) { DelayNext = false; Pending = new(TaskCreationOptions.RunContinuationsAsynchronously); await Pending.Task; } return await inner.FindAsync(id, token); }
        public Task<DiagnosticWriteResult> SaveAsync(DiagnosticRecord record, CancellationToken token = default) => inner.SaveAsync(record, token);
        public Task<DiagnosticStoreStatus> GetStatusAsync(CancellationToken token = default) => inner.GetStatusAsync(token);
        public Task CleanupAsync(CancellationToken token = default) => inner.CleanupAsync(token);
        public Task ClearAsync(CancellationToken token = default) => inner.ClearAsync(token);
    }
}
