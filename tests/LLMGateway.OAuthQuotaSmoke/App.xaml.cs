using System.Text.Json;
using LLMGateway.App;
using LLMGateway.Core.OAuth;
using LLMGateway.Core.Quota;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace LLMGateway.OAuthQuotaSmoke;

public partial class App : Application
{
    private readonly List<string> _checks = [];
    private readonly List<string> _screenshots = [];
    private string _report = Path.Combine(AppContext.BaseDirectory, "last-result.json");
    private Window? _window;
    private bool _finished;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) => Finish(args.Exception);
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var arguments = Environment.GetCommandLineArgs();
        var reportIndex = Array.IndexOf(arguments, "--report");
        _report = reportIndex >= 0 && reportIndex + 1 < arguments.Length
            ? Path.GetFullPath(arguments[reportIndex + 1])
            : _report;
        try
        {
            var view = new OAuthQuotaReferenceView();
            var root = new ScrollViewer
            {
                Content = view,
                Padding = new Thickness(24),
                Background = (Brush)Resources["ApplicationPageBackgroundThemeBrush"]
            };
            _window = new Window
            {
                Title = "OAuth quota reference UI acceptance (isolated)",
                Content = root
            };
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(760, 980));
            _window.Activate();
            await UntilAsync(() => view.IsLoaded && view.XamlRoot is not null, "真实额度组件载入");

            var fetchedAt = new DateTimeOffset(2026, 11, 24, 8, 0, 0, TimeSpan.FromHours(8));
            var now = fetchedAt.AddMinutes(2);
            var metadata = new OAuthQuotaEstimateMetadata(
                QuotaEstimateQuality.Conservative,
                IsHistorical: true,
                ObservedPercentDelta: 5.25m,
                KnownCostCny: 12.3456m,
                FullyPricedAttemptCount: 3,
                PartiallyPricedAttemptCount: 1,
                UnpricedAttemptCount: 2,
                UnattributedAttemptCount: 1,
                ObservedFromUtc: fetchedAt.AddHours(-2),
                ObservedToUtc: fetchedAt,
                Warnings: ["quota_observation_older_than_5_minutes"])
            { Confidence = "低" };
            var presentation = new OAuthQuotaReferencePresentation(
                "Antigravity",
                fetchedAt,
                "账号 verified@example.test",
                [
                    new OAuthQuotaReferenceGroup(
                        "Gemini 模型",
                        "组内模型：gemini-2.5-pro",
                        [
                            new OAuthQuotaReferenceWindow(
                                "5 小时限额",
                                25m,
                                75m,
                                fetchedAt.AddHours(1),
                                null,
                                0.75d,
                                QuotaRingState.Green,
                                23.46m,
                                null,
                                "低置信度参考",
                                metadata),
                            new OAuthQuotaReferenceWindow(
                                "周限额",
                                null,
                                null,
                                null,
                                "等待上游刷新",
                                null,
                                QuotaRingState.Unknown,
                                null,
                                "存在无法归类到额度分组的网关调用",
                                null,
                                null)
                        ])
                ]);
            view.Apply(presentation, now, showHeader: true, showGroupDescription: false);
            await UntilAsync(() => view.ActualHeight > 100 && view.ActualWidth > 300, "额度卡片完成布局");
            root.UpdateLayout();

            var textBlocks = Descendants<TextBlock>(view).ToArray();
            var texts = textBlocks.Select(text => text.Text).Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();
            Check(texts.Any(text => text.Contains("≈¥23.46", StringComparison.Ordinal)), "金额实际渲染");
            Check(texts.Any(text => text.Contains("保守·历史", StringComparison.Ordinal)), "保守与历史标签实际渲染");
            Check(texts.Any(text => text.Contains("已用 25.0%", StringComparison.Ordinal)), "已用百分比实际渲染");
            Check(texts.Any(text => text.Contains("剩余 75.0%", StringComparison.Ordinal)), "剩余百分比实际渲染");
            Check(texts.Any(text => text.Contains("存在无法归类到额度分组的网关调用", StringComparison.Ordinal)), "不可估算原因实际渲染");
            Check(!texts.Any(text => text.Contains("组内模型", StringComparison.Ordinal)), "侧栏模式隐藏组描述");

            var estimateText = textBlocks.Single(text => text.Text.Contains("≈¥23.46", StringComparison.Ordinal));
            var tooltip = ToolTipService.GetToolTip(estimateText) as string;
            Check(tooltip?.Contains("置信度: 低", StringComparison.Ordinal) == true, "置信度显示在提示中");
            Check(tooltip?.Contains("完整计价调用: 3", StringComparison.Ordinal) == true, "完整计价计数显示");
            Check(tooltip?.Contains("部分计价: 1", StringComparison.Ordinal) == true, "部分计价计数显示");
            Check(tooltip?.Contains("未计价: 2", StringComparison.Ordinal) == true, "未计价计数显示");
            Check(tooltip?.Contains("未归属: 1", StringComparison.Ordinal) == true, "未归属计数显示");

            await CaptureAsync(root, "oauth-quota-reference");
            Finish(null);
        }
        catch (Exception exception)
        {
            Finish(exception);
        }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private async Task CaptureAsync(FrameworkElement root, string label)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(root);
        if (bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0)
            throw new InvalidOperationException("RenderTargetBitmap returned no pixels.");
        var pixels = await bitmap.GetPixelsAsync();
        var data = new byte[pixels.Length];
        using (var reader = DataReader.FromBuffer(pixels)) reader.ReadBytes(data);
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, data);
        await encoder.FlushAsync();
        stream.Seek(0);
        using var outputReader = new DataReader(stream.GetInputStreamAt(0));
        await outputReader.LoadAsync((uint)stream.Size);
        var png = new byte[(int)stream.Size];
        outputReader.ReadBytes(png);
        var path = Path.Combine(Path.GetDirectoryName(_report)!, Path.GetFileNameWithoutExtension(_report) + "-" + label + ".png");
        await File.WriteAllBytesAsync(path, png);
        _screenshots.Add(path);
    }

    private void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name + "失败");
        _checks.Add(name);
    }

    private static async Task UntilAsync(Func<bool> condition, string name)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException(name + "超时");
    }

    private void Finish(Exception? error)
    {
        if (_finished) return;
        _finished = true;
        Directory.CreateDirectory(Path.GetDirectoryName(_report)!);
        File.WriteAllText(_report, JsonSerializer.Serialize(new
        {
            Passed = error is null,
            Checks = _checks,
            Error = error?.ToString(),
            Screenshots = _screenshots,
            Scope = "Real OAuthQuotaReferenceView and presentation contract; no gateway, database, account, or upstream request."
        }, new JsonSerializerOptions { WriteIndented = true }));
        Environment.Exit(error is null ? 0 : 1);
    }
}
