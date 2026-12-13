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
            var animationsEnabled = true;
            var view = new OAuthQuotaReferenceView();
            view.SetAnimationsEnabledOverride(() => animationsEnabled);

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

            var cachedFetchedAt = new DateTimeOffset(2026, 11, 24, 7, 45, 0, TimeSpan.FromHours(8));
            var now = cachedFetchedAt.AddMinutes(15);
            var reset1 = now.AddHours(2);
            var reset2 = reset1.AddHours(5);
            var reset3 = reset2.AddHours(5);

            var metadata = new OAuthQuotaEstimateMetadata(
                QuotaEstimateQuality.Conservative,
                IsHistorical: true,
                ObservedPercentDelta: 5.25m,
                KnownCostCny: 12.3456m,
                FullyPricedAttemptCount: 3,
                PartiallyPricedAttemptCount: 1,
                UnpricedAttemptCount: 2,
                UnattributedAttemptCount: 1,
                ObservedFromUtc: cachedFetchedAt.AddHours(-2),
                ObservedToUtc: cachedFetchedAt,
                Warnings: ["quota_observation_older_than_5_minutes"])
            { Confidence = "低" };

            OAuthQuotaReferencePresentation BuildPresentation(
                DateTimeOffset fetchedAt,
                decimal remainingPct,
                DateTimeOffset? resetAt)
            {
                var usedPct = 100m - remainingPct;
                var state = remainingPct > 50m
                    ? QuotaRingState.Green
                    : remainingPct > 20m
                        ? QuotaRingState.Yellow
                        : QuotaRingState.Red;
                return new OAuthQuotaReferencePresentation(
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
                                    usedPct,
                                    remainingPct,
                                    resetAt,
                                    null,
                                    (double)(remainingPct / 100m),
                                    state,
                                    23.46m,
                                    null,
                                    "低置信度参考",
                                    metadata,
                                    Key: "5h"),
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
                                    null,
                                    Key: "weekly")
                            ],
                            Key: "gemini")
                    ]);
            }

            // 1. Initial cached render (15 min old): shows cached timestamp, no charging animation
            view.Apply(BuildPresentation(cachedFetchedAt, 75m, reset1), now, showHeader: true, showGroupDescription: false, isCached: true);
            await UntilAsync(() => view.ActualHeight > 100 && view.ActualWidth > 300, "额度卡片完成布局");
            root.UpdateLayout();

            var textBlocks = Descendants<TextBlock>(view).ToArray();
            var texts = textBlocks.Select(text => text.Text).Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();
            Check(texts.Any(text => text.Contains("（缓存于 ", StringComparison.Ordinal)), "初次进入旧缓存显示缓存时间");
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

            var primaryRing = Descendants<QuotaRing>(view).First();
            Check(primaryRing.ChargingAnimationCount == 0, "初始缓存渲染不触发回充动画");

            // 2. Countdown tick preserves ring instance and does not re-show refresh age
            view.UpdateCountdowns(now.AddSeconds(30));
            var ringAfterCountdown = Descendants<QuotaRing>(view).First();
            Check(ReferenceEquals(primaryRing, ringAfterCountdown), "倒计时刷新不重建圆环实例");

            // 3. First live refresh with normal fluctuation (75% -> 78%, same period): hides cached timestamp, no animation
            var liveAt1 = now.AddSeconds(35);
            view.Apply(BuildPresentation(liveAt1, 78m, reset1), liveAt1, showHeader: true, showGroupDescription: false, isCached: false);
            root.UpdateLayout();
            var headerText = Descendants<TextBlock>(view).First();
            Check(!headerText.Text.Contains("缓存于", StringComparison.Ordinal) &&
                  !headerText.Text.Contains("更新于", StringComparison.Ordinal), "首次实时刷新后隐藏缓存和更新耗时");
            Check(ReferenceEquals(primaryRing, Descendants<QuotaRing>(view).First()), "实时刷新复用同一圆环实例");
            Check(primaryRing.ChargingAnimationCount == 0, "同周期正常波动不触发回充动画");

            view.ShowRefreshWarning(liveAt1.AddSeconds(1));
            view.UpdateCountdowns(liveAt1.AddSeconds(2));
            Check(headerText.Text.EndsWith("（刷新失败，显示上次额度）", StringComparison.Ordinal), "停留页面时刷新失败在标题显示括号提示");
            Check(ReferenceEquals(primaryRing, Descendants<QuotaRing>(view).First()) &&
                  primaryRing.ChargingAnimationCount == 0 && Math.Abs(primaryRing.DisplayedFraction - 0.78d) < 0.001d,
                  "失败提示不重建圆环、不改变额度、不触发回充");
            root.UpdateLayout();
            await CaptureAsync(root, "oauth-quota-warning");
            view.Apply(BuildPresentation(liveAt1, 78m, reset1), liveAt1.AddSeconds(3), isCached: true);
            Check(headerText.Text.EndsWith("（刷新失败，显示上次额度）", StringComparison.Ordinal), "读取缓存保留刷新失败提示");

            // Continuous color check across 90% / 60% / 35% / 10%
            var probeRing = new QuotaRing { Width = 76, Height = 76 };
            probeRing.Update(0.90d, QuotaRingState.Green, "90.0%", continuousColor: true);
            var color90 = probeRing.CurrentProgressColor;
            probeRing.Update(0.60d, QuotaRingState.Green, "60.0%", continuousColor: true);
            var color60 = probeRing.CurrentProgressColor;
            probeRing.Update(0.35d, QuotaRingState.Yellow, "35.0%", continuousColor: true);
            var color35 = probeRing.CurrentProgressColor;
            probeRing.Update(0.10d, QuotaRingState.Red, "10.0%", continuousColor: true);
            var color10 = probeRing.CurrentProgressColor;
            Check(color90 != color60 && color60 != color35 && color35 != color10, "连续色标随剩余额度平滑变化");

            // 4. Confirmed period rollover (+5h, 78% -> 100%): triggers charging animation once
            var liveAt2 = reset1.AddMinutes(1);
            view.Apply(BuildPresentation(liveAt2, 100m, reset2), liveAt2, showHeader: true, showGroupDescription: false, isCached: false);
            Check(!headerText.Text.Contains("刷新失败", StringComparison.Ordinal), "实时刷新成功清除括号提示");
            Check(primaryRing.ChargingAnimationCount == 1, "确认跨周期重置触发一次回充动画");
            await UntilAsync(() => !primaryRing.IsChargingAnimationActive, "回充动画完成");
            Check(Math.Abs(primaryRing.DisplayedFraction - 1.0d) < 0.001d, "回充动画最终停在目标满圈比例");

            // 5. Duplicate poll in the same rolled-over period does not re-trigger
            view.Apply(BuildPresentation(liveAt2.AddMinutes(1), 100m, reset2), liveAt2.AddMinutes(1), showHeader: true, showGroupDescription: false, isCached: false);
            Check(primaryRing.ChargingAnimationCount == 1, "同周期重复刷新不重复触发回充动画");

            // 6. Reduced motion skips animation even on confirmed rollover
            var liveAt3 = liveAt2.AddHours(3);
            view.Apply(BuildPresentation(liveAt3, 30m, reset2), liveAt3, showHeader: true, showGroupDescription: false, isCached: false);
            animationsEnabled = false;
            var liveAt4 = reset2.AddMinutes(1);
            view.Apply(BuildPresentation(liveAt4, 100m, reset3), liveAt4, showHeader: true, showGroupDescription: false, isCached: false);
            Check(primaryRing.ChargingAnimationCount == 1 && !primaryRing.IsChargingAnimationActive, "减弱动态关闭时跳过回充动画");
            Check(Math.Abs(primaryRing.DisplayedFraction - 1.0d) < 0.001d, "减弱动态下直接更新到目标比例");

            // 7. Leave + 5 min absence + re-entry shows old cached timestamp until next live refresh
            view.NotifyPageLeft(liveAt4.AddMinutes(1));
            var reenteredAt = liveAt4.AddMinutes(6);
            view.NotifyPageEntered(reenteredAt);
            Check(Descendants<TextBlock>(view).First().Text.Contains("（缓存于 ", StringComparison.Ordinal), "离开较久重新进入时重新显示旧缓存时间");
            view.Apply(BuildPresentation(reenteredAt.AddSeconds(2), 99m, reset3), reenteredAt.AddSeconds(2), showHeader: true, showGroupDescription: false, isCached: false);
            Check(!Descendants<TextBlock>(view).First().Text.Contains("缓存于", StringComparison.Ordinal), "重新进入后首次刷新立即隐藏缓存时间");

            await CaptureAsync(root, "oauth-quota-reference");
            view.ResetTracking();
            view.Apply(OAuthQuotaReferencePresentation.Empty("新账号", "额度未知"), reenteredAt);
            view.ShowRefreshWarning(reenteredAt);
            Check(headerText.Text.EndsWith("（刷新失败）", StringComparison.Ordinal) &&
                  ToolTipService.GetToolTip(headerText) is null, "新账号首次刷新失败不显示旧账号额度或时间");
            // The standalone fixture injects a recognizable brush without pulling in
            // the window host. Exercise creation after an empty account and live updates.
            var marker = new SolidColorBrush(Microsoft.UI.Colors.Coral);
            var styled = new HashSet<Border>();
            view.ApplyCardAppearance(card =>
            {
                styled.Add(card);
                card.Background = marker;
            });
            view.Apply(BuildPresentation(reenteredAt, 75m, reset3), reenteredAt, isCached: true);
            root.UpdateLayout();
            Check(styled.Count == 2 && styled.All(card => ReferenceEquals(card.Background, marker)),
                "重建后的每个额度窗口继承卡片外观");
            var originalCards = styled.ToArray();
            styled.Clear();
            view.RequestedTheme = view.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
            await UntilAsync(() => styled.Count == 2, "主题切换后重刷额度卡片");
            Check(styled.SetEquals(originalCards) && styled.All(card => ReferenceEquals(card.Background, marker)),
                "切换主题时保留卡片和自定义外观");
            var updated = new SolidColorBrush(Microsoft.UI.Colors.Teal);
            view.ApplyCardAppearance(card => card.Background = updated);
            Check(originalCards.All(card => ReferenceEquals(card.Background, updated)),
                "切换材质立即更新已有额度窗口");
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
            Scope = "Real OAuthQuotaReferenceView, QuotaRing, and presentation policy; no gateway, database, account, or upstream request."
        }, new JsonSerializerOptions { WriteIndented = true }));
        Environment.Exit(error is null ? 0 : 1);
    }
}
