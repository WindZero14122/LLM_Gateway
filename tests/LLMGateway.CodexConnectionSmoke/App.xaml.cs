using System.Text.Json;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using LLMGateway.App.Controls;
using LLMGateway.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace LLMGateway.CodexConnectionSmoke;

public partial class App : Application
{
    private readonly List<string> _checks = [];
    private readonly List<string> _screenshots = [];
    private readonly List<string> _captureWarnings = [];
    private readonly List<object> _layouts = [];
    private readonly List<string> _modelOrder = [];
    private readonly List<string> _dragTrace = [];
    private IReadOnlyList<string> _panelDragTrace = [];
    private Window? _window;
    private string _report = Path.Combine(AppContext.BaseDirectory, "last-result.json");
    private bool _finished;
    private bool _windowClosed;
    private bool _interactive;
    private bool _internalModelDrag;
    private bool _externalDragVerified;
    private bool _modelCardVisible;
    private double _modelCardDipDistance;
    private double _modelCardPixelDistance;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) =>
        {
            TryWriteProgressReport("unhandled");
            Finish(args.Exception);
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var arguments = Environment.GetCommandLineArgs();
        _report = Path.GetFullPath(Argument(arguments, "--report") ?? _report);
        _interactive = arguments.Contains("--interactive", StringComparer.Ordinal);
        _internalModelDrag = arguments.Contains("--internal-model-drag", StringComparer.Ordinal);
        try
        {
            var panel = new CodexConnectionPanel();
            // MainPage owns persistence. This fixture only supplies local sample choices,
            // never integration handlers.
            panel.CodexSubagentModelComboBox.Items.Add("跟随主代理");
            panel.CodexSubagentModelComboBox.Items.Add("隔离测试模型");
            panel.CodexSubagentModelComboBox.SelectedIndex = 0;
            foreach (var effort in new[] { "默认", "low", "medium", "high" })
                panel.CodexSubagentReasoningEffortComboBox.Items.Add(effort);
            panel.CodexSubagentReasoningEffortComboBox.SelectedIndex = 0;
            var modelOrder = new ObservableCollection<ModelOrderFixture>
            {
                new("alpha", "同名模型", "供应商 Alpha"),
                new("beta", "同名模型", "供应商 Beta"),
                new("gamma", "Gamma 模型", "供应商 Gamma")
            };
            panel.CodexModelOrderList.ItemsSource = modelOrder;
            _panelDragTrace = panel.ModelOrderDragTraceForTest;
            panel.ModelOrderChanged += (_, eventArgs) =>
                _dragTrace.Add($"changed:{eventArgs.SourceIndex}->{eventArgs.TargetIndex}:{string.Join(",", modelOrder.Select(item => item.Slug))}");

            var scroll = new ScrollViewer
            {
                Content = panel,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalAlignment = VerticalAlignment.Stretch,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            var root = new Border
            {
                Padding = new Thickness(24),
                Child = scroll,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Style = (Style)Resources["WindowRootStyle"]
            };
            _window = new Window { Title = "Codex connection UI acceptance (isolated)", Content = root };
            _window.Closed += (_, _) =>
            {
                _windowClosed = true;
                TryWriteProgressReport("window-closed");
            };
            _window.Activate();
            await UntilAsync(() => panel.IsLoaded && panel.XamlRoot is not null, "真实共享组件载入");

            Check(!panel.CodexStatisticsModeButton.IsEnabled && !panel.CodexExternalModeButton.IsEnabled,
                "连接模式读取前不接受输入");
            var changes = 0;
            panel.ModeChanged += (_, _) => changes++;
            panel.SelectedMode = CodexConnectionMode.External;
            panel.SetModeEnabled(true);
            panel.CodexIntegrationApplyButton.IsEnabled = true;
            Check(panel.CodexExternalModeButton.IsChecked == true && changes == 0, "读取连接模式不回写");
            Check(panel.CodexStatisticsModeButton.Focus(FocusState.Keyboard), "连接模式可以键盘聚焦");
            var selection = (ISelectionItemProvider)new RadioButtonAutomationPeer(panel.CodexStatisticsModeButton)
                .GetPattern(PatternInterface.SelectionItem);
            selection.Select();
            selection.Select();
            Check(panel.SelectedMode == CodexConnectionMode.Statistics && panel.CodexStatisticsModeButton.IsChecked == true &&
                panel.CodexExternalModeButton.IsChecked == false && changes == 1, "模式互斥，重复选择不触发多次保存");
            panel.SelectedMode = CodexConnectionMode.External;
            Check(changes == 1 && panel.CodexExternalModeButton.IsChecked == true && panel.CodexStatisticsModeButton.IsChecked == false,
                "保存失败回滚不再触发保存");

            Check(!panel.CodexUnifiedContextSwitch.IsOn, "统一上下文默认关闭");
            Check(!panel.CodexUnifiedContextComboBox.IsEnabled, "默认声明上限选择器禁用");
            Check(SelectedTokens(panel) == 400_000, "默认声明上限400k");
            var expected = CodexContextWindowSettings.Options.ToArray();
            var actual = panel.CodexUnifiedContextComboBox.Items.Cast<ComboBoxItem>().ToArray();
            Check(actual.Select(item => (int)item.Tag).SequenceEqual(expected.Select(tier => tier.TokenCount)), "选项严格复用256k至1024k标准档位及顺序");
            Check(actual.Select(item => item.Content.ToString()).SequenceEqual(expected.Select(tier => tier.Label)), "选项标签复用CodexContextWindowSettings");

            Toggle(panel.CodexUnifiedContextSwitch);
            Check(panel.CodexUnifiedContextSwitch.IsOn && panel.CodexUnifiedContextComboBox.IsEnabled, "AutomationToggle开启后启用下拉");
            panel.CodexUnifiedContextComboBox.SelectedItem = actual.Single(item => Equals(item.Tag, 512_000));
            Toggle(panel.CodexUnifiedContextSwitch);
            Check(!panel.CodexUnifiedContextComboBox.IsEnabled && SelectedTokens(panel) == 512_000, "关闭保留512k且禁用选择器");
            Toggle(panel.CodexUnifiedContextSwitch);
            Check(panel.CodexUnifiedContextComboBox.IsEnabled && SelectedTokens(panel) == 512_000, "重新开启保留512k");
            Check(panel.CodexSubagentControlsPanel.Visibility == Visibility.Visible, "子代理配置区域常显");
            Check(AutomationProperties.GetLiveSetting(panel.CodexSubagentStatusText) == AutomationLiveSetting.Polite,
                "子代理状态使用Polite实时播报");
            await UntilAsync(() => panel.CodexModelOrderList.Items.Count == 3 &&
                panel.CodexModelOrderList.ContainerFromIndex(0) is not null, "模型卡片视图生成");
            Check(!panel.CodexModelOrderList.CanDragItems && !panel.CodexModelOrderList.CanReorderItems &&
                !panel.CodexModelOrderList.AllowDrop, "模型列表使用显式指针拖拽而非平台整项拖拽");
            Check(panel.ModelOrderScrollerForTest is not null, "模型卡片自动滚动复用列表内部 ScrollViewer");
            Check(modelOrder.Select(item => item.Slug).SequenceEqual(["alpha", "beta", "gamma"]), "模型卡片初始顺序");
            var firstContainer = (ListViewItem)panel.CodexModelOrderList.ContainerFromIndex(0);
            var secondContainer = (ListViewItem)panel.CodexModelOrderList.ContainerFromIndex(1);
            var firstTexts = GetTextBlockTexts(firstContainer);
            var secondTexts = GetTextBlockTexts(secondContainer);
            Check(firstTexts.Contains("同名模型") && firstTexts.Contains("供应商 Alpha · alpha") &&
                secondTexts.Contains("同名模型") && secondTexts.Contains("供应商 Beta · beta"),
                "同名模型卡片显示不同供应商和路由 ID");
            var firstPoint = firstContainer.TransformToVisual(panel).TransformPoint(new Windows.Foundation.Point());
            var listPoint = panel.CodexModelOrderList.TransformToVisual(panel).TransformPoint(new Windows.Foundation.Point());
            Check(firstContainer.ActualHeight >= 36 && panel.CodexModelOrderList.ActualHeight >= 120,
                $"模型卡片具有可拖动高度：card={firstContainer.ActualHeight:F1}, list={panel.CodexModelOrderList.ActualHeight:F1}");
            _layouts.Add(new { ModelCardHeight = firstContainer.ActualHeight, ModelListHeight = panel.CodexModelOrderList.ActualHeight,
                ModelCardX = firstPoint.X, ModelCardY = firstPoint.Y, ModelListX = listPoint.X, ModelListY = listPoint.Y,
                RasterizationScale = root.XamlRoot.RasterizationScale });
            panel.CodexModelOrderList.StartBringIntoView(new BringIntoViewOptions
            {
                AnimationDesired = false,
                VerticalAlignmentRatio = 0.5
            });
            await Task.Delay(250);
            root.UpdateLayout();
            await CaptureAsync(root, "model-order-cards");
            if (_internalModelDrag)
            {
                await VerifyInternalModelDragCommitAsync(panel, modelOrder);
            }
            else
            {
                TryWriteProgressReport("before-external-drag");
                await WaitForExternalModelDragAsync(modelOrder, panel);
                _checks.Add("外部指针拖拽已验证生产卡片事件");
                _externalDragVerified = true;
            }
            Check(modelOrder.Select(item => item.Slug).SequenceEqual(["beta", "alpha", "gamma"]), "拖动模型卡片同步集合顺序");
            _modelOrder.AddRange(modelOrder.Select(item => item.Slug));

            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                root.RequestedTheme = theme;
                foreach (var width in new[] { 920, 480 })
                {
                    await ResizeAsync(root, panel, width);
                    var narrow = width < 560;
                    panel.SelectedMode = narrow ? CodexConnectionMode.Statistics : CodexConnectionMode.External;
                    var action = panel.CodexIntegrationApplyButton;
                    var mode = panel.CodexExternalModeButton;
                    var actionOrigin = action.TransformToVisual(panel).TransformPoint(new Windows.Foundation.Point());
                    var modeOrigin = mode.TransformToVisual(panel).TransformPoint(new Windows.Foundation.Point());
                    Check(Math.Abs(actionOrigin.Y + action.ActualHeight / 2 - modeOrigin.Y - mode.ActualHeight / 2) <= 1 &&
                        modeOrigin.X > actionOrigin.X + action.ActualWidth && modeOrigin.X + mode.ActualWidth <= panel.ActualWidth,
                        $"{theme}/{width} 连接与模式同排且未裁切");
                    var model = panel.CodexSubagentModelComboBox;
                    var effort = panel.CodexSubagentReasoningEffortComboBox;
                    var modelPoint = model.TransformToVisual(panel).TransformPoint(new Windows.Foundation.Point());
                    var effortPoint = effort.TransformToVisual(panel).TransformPoint(new Windows.Foundation.Point());
                    Check(Grid.GetColumn(effort) == (narrow ? 0 : 1) && Grid.GetRow(effort) == (narrow ? 1 : 0), $"{theme}/{width}子代理网格行列正确");
                    Check(narrow ? effortPoint.Y >= modelPoint.Y + model.ActualHeight : Math.Abs(effortPoint.Y - modelPoint.Y) < 1,
                        $"{theme}/{width}真实布局{(narrow ? "纵向" : "双栏")}");
                    Check(model.ActualWidth > 100 && effort.ActualWidth > 100 &&
                        effortPoint.X + effort.ActualWidth <= panel.ActualWidth + 1, $"{theme}/{width}选择器有界且未越出组件");
                    var saveOrder = panel.CodexModelOrderSaveButton;
                    var resetOrder = panel.CodexModelOrderResetButton;
                    var savePoint = saveOrder.TransformToVisual(panel).TransformPoint(new Windows.Foundation.Point());
                    var resetPoint = resetOrder.TransformToVisual(panel).TransformPoint(new Windows.Foundation.Point());
                    Check(resetOrder.ActualWidth > 0 && Math.Abs(resetPoint.Y - savePoint.Y) < 1 &&
                        resetPoint.X >= savePoint.X + saveOrder.ActualWidth && resetPoint.X + resetOrder.ActualWidth <= panel.ActualWidth,
                        $"{theme}/{width}恢复默认顺序位于同行右侧且不越界");
                    _layouts.Add(new { Theme = theme.ToString(), WindowWidth = width, PanelWidth = panel.ActualWidth,
                        ModelX = modelPoint.X, ModelY = modelPoint.Y, ModelWidth = model.ActualWidth,
                        EffortX = effortPoint.X, EffortY = effortPoint.Y, EffortWidth = effort.ActualWidth });
                    scroll.ChangeView(null, 0, null, true);
                    await Task.Delay(150);
                    await CaptureAsync(root, $"{theme.ToString().ToLowerInvariant()}-{width}-top");
                    scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
                    await Task.Delay(150);
                    await CaptureAsync(root, $"{theme.ToString().ToLowerInvariant()}-{width}-subagent");
                }
            }

            panel.Width = 232;
            await UntilAsync(() => panel.ActualWidth <= 232 &&
                panel.CodexStatisticsModeButton.TransformToVisual(panel).TransformPoint(new Windows.Foundation.Point()).Y >
                panel.CodexIntegrationApplyButton.TransformToVisual(panel).TransformPoint(new Windows.Foundation.Point()).Y +
                panel.CodexIntegrationApplyButton.ActualHeight, "超窄空间按钮与药丸分行");
            var rightOption = panel.CodexExternalModeButton;
            Check(rightOption.TransformToVisual(panel).TransformPoint(new Windows.Foundation.Point()).X +
                rightOption.ActualWidth <= panel.ActualWidth, "超窄空间保留完整模式选择");
            panel.Width = double.NaN;
            root.UpdateLayout();

            var interactiveControls = new FrameworkElement[]
            {
                panel.CodexIntegrationApplyButton, panel.CodexCatalogSyncButton,
                panel.CodexStatisticsModeButton, panel.CodexExternalModeButton,
                panel.CodexNativeContextComboBox, panel.CodexNativeSubagentModelComboBox, panel.CodexNativeSubagentReasoningEffortComboBox,
                panel.CodexUnifiedContextSwitch, panel.CodexUnifiedContextComboBox,
                panel.CodexSubagentModeComboBox, panel.CodexSubagentModelComboBox,
                panel.CodexSubagentReasoningEffortComboBox,
                panel.CodexQuotaProtectionSwitch,
                panel.CodexQuotaProtectionFiveHourThresholdBox, panel.CodexQuotaProtectionWeeklyThresholdBox
            };
            Check(interactiveControls.All(control => !string.IsNullOrWhiteSpace(AutomationProperties.GetAutomationId(control))), "所有具名交互控件有AutomationId");
            Check(interactiveControls.Select(AutomationProperties.GetAutomationId).Distinct(StringComparer.Ordinal).Count() == interactiveControls.Length,
                "交互控件AutomationId唯一");
            Check(AutomationProperties.GetName(panel.CodexUnifiedContextSwitch) == "统一上下文长度" &&
                AutomationProperties.GetName(panel.CodexUnifiedContextComboBox) == "统一上下文声明上限", "统一上下文控件有可访问名称");
            Check(panel.CodexUnifiedContextSwitch.IsTabStop && panel.CodexUnifiedContextComboBox.IsTabStop &&
                panel.CodexSubagentModelComboBox.IsTabStop && panel.CodexSubagentReasoningEffortComboBox.IsTabStop,
                "开关与下拉保留键盘Tab入口");
            scroll.ChangeView(null, 0, null, true);
            Check(panel.CodexUnifiedContextSwitch.Focus(FocusState.Keyboard), "统一上下文开关可键盘聚焦");
            Check(panel.CodexUnifiedContextComboBox.Focus(FocusState.Keyboard) &&
                ReferenceEquals(FocusManager.GetFocusedElement(panel.XamlRoot), panel.CodexUnifiedContextComboBox), "启用的声明上限可键盘聚焦");
            Check(panel.CodexSubagentModelComboBox.Focus(FocusState.Keyboard), "子代理模型可键盘聚焦");
            Check(panel.CodexSubagentReasoningEffortComboBox.Focus(FocusState.Keyboard), "子代理思考强度可键盘聚焦");

            await VerifyProductionContextWindowSaveAsync(panel);

            if (_interactive)
            {
                root.RequestedTheme = string.Equals(Argument(arguments, "--theme"), "dark", StringComparison.OrdinalIgnoreCase)
                    ? ElementTheme.Dark : ElementTheme.Light;
                await ResizeAsync(root, panel, int.TryParse(Argument(arguments, "--width"), out var width) ? width : 920);
                scroll.ChangeView(null, 0, null, true);
            }
            Finish(null);
        }
        catch (Exception exception) { Finish(exception); }
    }

    private static string? Argument(string[] arguments, string name)
    {
        var index = Array.IndexOf(arguments, name);
        return index >= 0 && index + 1 < arguments.Length ? arguments[index + 1] : null;
    }

    private static int SelectedTokens(CodexConnectionPanel panel)
        => (int)((ComboBoxItem)panel.CodexUnifiedContextComboBox.SelectedItem).Tag;

    private static void Toggle(ToggleSwitch control)
        => ((IToggleProvider)new ToggleSwitchAutomationPeer(control).GetPattern(PatternInterface.Toggle)).Toggle();

    private async Task ResizeAsync(FrameworkElement root, CodexConnectionPanel panel, int width)
    {
        var scale = root.XamlRoot.RasterizationScale;
        _window!.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)Math.Round(width * scale), (int)Math.Round(1000 * scale)));
        await UntilAsync(() => width < 560 ? panel.ActualWidth is > 250 and < 560 : panel.ActualWidth >= 560, $"{width}DIP窗口完成布局");
        await Task.Delay(200);
        root.UpdateLayout();
    }

    private async Task CaptureAsync(FrameworkElement root, string label)
    {
        try
        {
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(root);
            if (bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0) throw new InvalidOperationException("RenderTargetBitmap returned no pixels.");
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
        catch (Exception exception) { _captureWarnings.Add(label + ": " + exception.Message); }
    }

    private void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name + "失败");
        _checks.Add(name);
    }

    private async Task UntilAsync(Func<bool> condition, string name)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (condition()) { _checks.Add(name); return; }
            await Task.Delay(50);
        }
        throw new TimeoutException(name + "超时");
    }

    private async Task WaitForExternalModelDragAsync(
        ObservableCollection<ModelOrderFixture> modelOrder,
        CodexConnectionPanel panel)
    {
        var firstContainer = (ListViewItem)panel.CodexModelOrderList.ContainerFromIndex(0);
        var secondContainer = (ListViewItem)panel.CodexModelOrderList.ContainerFromIndex(1);
        var firstCard = FindDescendantByName(firstContainer, "CodexModelOrderCard") ?? firstContainer;
        var secondCard = FindDescendantByName(secondContainer, "CodexModelOrderCard") ?? secondContainer;
        var root = (FrameworkElement)_window!.Content;
        root.UpdateLayout();

        var firstListPoint = firstCard.TransformToVisual(panel.CodexModelOrderList).TransformPoint(new Windows.Foundation.Point());
        var secondListPoint = secondCard.TransformToVisual(panel.CodexModelOrderList).TransformPoint(new Windows.Foundation.Point());
        var listHeight = panel.CodexModelOrderList.ActualHeight;
        _modelCardVisible = firstListPoint.Y >= 0 && secondListPoint.Y >= 0 &&
            firstListPoint.Y + firstCard.ActualHeight <= listHeight + 1 &&
            secondListPoint.Y + secondCard.ActualHeight <= listHeight + 1;
        Check(_modelCardVisible,
            $"拖动前Alpha/Beta卡片完整位于模型列表视口：firstY={firstListPoint.Y:F1}, secondY={secondListPoint.Y:F1}, listHeight={listHeight:F1}");

        var firstRootPoint = firstCard.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point());
        var secondRootPoint = secondCard.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point());
        Check(secondRootPoint.Y - firstRootPoint.Y >= 40,
            $"Alpha/Beta卡片具有独立布局位置：firstY={firstRootPoint.Y:F1}, secondY={secondRootPoint.Y:F1}");

        var scale = root.XamlRoot.RasterizationScale;
        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(_window.AppWindow.Id);
        if (!TryGetClientScreenOrigin(hwnd, out var clientOrigin))
            throw new InvalidOperationException("无法读取烟雾窗口客户区屏幕原点。");

        var firstDip = new Windows.Foundation.Point(
            firstRootPoint.X + firstCard.ActualWidth / 2d,
            firstRootPoint.Y + firstCard.ActualHeight / 2d);
        var secondDip = new Windows.Foundation.Point(
            secondRootPoint.X + secondCard.ActualWidth / 2d,
            secondRootPoint.Y + secondCard.ActualHeight * 0.75d);
        var dx = secondDip.X - firstDip.X;
        var dy = secondDip.Y - firstDip.Y;
        _modelCardDipDistance = Math.Sqrt(dx * dx + dy * dy);
        _modelCardPixelDistance = _modelCardDipDistance * scale;
        Check(_modelCardDipDistance >= 8,
            $"外部拖动距离超过生产8 DIP阈值：distance={_modelCardDipDistance:F1} DIP");

        var firstScreen = new Windows.Foundation.Point(clientOrigin.X + firstDip.X * scale, clientOrigin.Y + firstDip.Y * scale);
        var secondScreen = new Windows.Foundation.Point(clientOrigin.X + secondDip.X * scale, clientOrigin.Y + secondDip.Y * scale);
        await File.WriteAllTextAsync(Path.ChangeExtension(_report, ".drag-ready"), JsonSerializer.Serialize(new
        {
            WindowHandle = hwnd.ToInt64(),
            ClientScreenOrigin = new { X = clientOrigin.X, Y = clientOrigin.Y },
            FirstCard = new { X = firstRootPoint.X, Y = firstRootPoint.Y, Width = firstCard.ActualWidth, Height = firstCard.ActualHeight },
            SecondCard = new { X = secondRootPoint.X, Y = secondRootPoint.Y, Width = secondCard.ActualWidth, Height = secondCard.ActualHeight },
            FirstScreenCenter = new { X = firstScreen.X, Y = firstScreen.Y },
            SecondScreenTarget = new { X = secondScreen.X, Y = secondScreen.Y },
            DipDistance = _modelCardDipDistance,
            PixelDistance = _modelCardPixelDistance,
            RasterizationScale = scale,
            CoordinateSpace = "ScreenPhysicalPixels"
        }));
        var markerPath = Path.ChangeExtension(_report, ".drag-result.json");
        if (File.Exists(markerPath)) File.Delete(markerPath);
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!File.Exists(markerPath) && DateTime.UtcNow < deadline)
        {
            if (_windowClosed)
                throw new InvalidOperationException("外部拖动期间测试窗口被关闭；面板状态=" + string.Join(" | ", _panelDragTrace));
            if (modelOrder.Select(item => item.Slug).SequenceEqual(["beta", "alpha", "gamma"])) break;
            await Task.Delay(100);
        }
        if (File.Exists(markerPath)) File.Delete(markerPath);
        var readyPath = Path.ChangeExtension(_report, ".drag-ready");
        if (File.Exists(readyPath)) File.Delete(readyPath);
        if (!modelOrder.Select(item => item.Slug).SequenceEqual(["beta", "alpha", "gamma"]))
        {
            throw new TimeoutException("外部模型卡片拖动未改变集合顺序；事件=" + string.Join(" | ", _dragTrace) +
                "；面板状态=" + string.Join(" | ", _panelDragTrace));
        }
        Check(HasCompleteExternalDragTrace(),
            "外部指针轨迹包含press、drag-start、target、release、commit和moved");
    }

    private bool HasCompleteExternalDragTrace()
        => _panelDragTrace.Any(static entry => entry.StartsWith("press:0", StringComparison.Ordinal)) &&
           _panelDragTrace.Any(static entry => entry.StartsWith("drag-start:0", StringComparison.Ordinal)) &&
           _panelDragTrace.Any(static entry => entry.StartsWith("target:1", StringComparison.Ordinal)) &&
           _panelDragTrace.Any(static entry => entry.StartsWith("release:1", StringComparison.Ordinal)) &&
           _panelDragTrace.Any(static entry => entry.StartsWith("commit:0->1", StringComparison.Ordinal)) &&
           _panelDragTrace.Any(static entry => entry.StartsWith("moved:0->1", StringComparison.Ordinal));

    private static FrameworkElement? FindDescendantByName(DependencyObject root, string name)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is FrameworkElement element && string.Equals(element.Name, name, StringComparison.Ordinal)) return element;
            if (FindDescendantByName(child, name) is { } descendant) return descendant;
        }
        return null;
    }

    private static string[] GetTextBlockTexts(DependencyObject root)
    {
        var texts = new List<string>();
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is TextBlock textBlock && !string.IsNullOrWhiteSpace(textBlock.Text))
                texts.Add(textBlock.Text);
            texts.AddRange(GetTextBlockTexts(child));
        }
        return texts.ToArray();
    }

    private static bool TryGetClientScreenOrigin(IntPtr hwnd, out Windows.Graphics.PointInt32 origin)
    {
        var point = new NativePoint();
        if (!ClientToScreen(hwnd, ref point))
        {
            origin = default;
            return false;
        }
        origin = new Windows.Graphics.PointInt32(point.X, point.Y);
        return true;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hWnd, ref NativePoint point);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    private async Task VerifyInternalModelDragCommitAsync(CodexConnectionPanel panel, ObservableCollection<ModelOrderFixture> modelOrder)
    {
        panel.VerifyModelOrderDragCommitForTest(0, 1);
        await UntilAsync(() => modelOrder.Select(item => item.Slug).SequenceEqual(["beta", "alpha", "gamma"]),
            "内部指针拖拽路径同步集合顺序");
        Check(ReferenceEquals(panel.CodexModelOrderList.SelectedItem, modelOrder[1]), "内部指针拖拽同步选中卡片");
        Check(_dragTrace.Any(entry => entry.StartsWith("changed:0->1:", StringComparison.Ordinal)), "内部指针拖拽触发顺序变更事件");
    }

    private void Finish(Exception? error)
    {
        if (_finished) return;
        _finished = true;
        WriteReport(error, "finished");
        if (error is not null || !_interactive) Environment.Exit(error is null ? 0 : 1);
    }

    private void TryWriteProgressReport(string stage)
    {
        if (_finished) return;
        try { WriteReport(null, stage); }
        catch { }
    }

    private void WriteReport(Exception? error, string stage)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_report)!);
        File.WriteAllText(_report, JsonSerializer.Serialize(new
        {
            Passed = _finished && stage == "finished" && error is null,
            Checks = _checks, Error = error?.ToString(), Screenshots = _screenshots,
            CaptureWarnings = _captureWarnings, Layouts = _layouts, ModelOrder = _modelOrder, DragTrace = _dragTrace,
            Interactive = _interactive, Stage = stage, WindowClosed = _windowClosed, Complete = _finished,
            VisualReviewRequired = true,
            DragDiagnostics = _panelDragTrace,
            ExternalDragVerified = _externalDragVerified,
            ModelCardVisible = _modelCardVisible,
            ModelCardDipDistance = _modelCardDipDistance,
            ModelCardPixelDistance = _modelCardPixelDistance,
            ModelDragVerification = _internalModelDrag
                ? "Internal commit-path fallback only; real pointer input was not exercised."
                : _externalDragVerified
                    ? "External pointer drag against the production card handlers was verified."
                    : "External pointer drag was required but not verified.",
            Scope = "Linked product UserControl and actual MainPage.CodexContextWindow Load/Save implementation + Core. Test-only MainPage dependency shell with memory repository and integration/reload/sync/message ports; no production MainPage, user database, Codex configuration, gateway or upstream. Keyboard checks cover focusability; no synthetic keyboard input."
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}

internal sealed record ModelOrderFixture(string Slug, string DisplayName, string ProviderName)
{
    public string DetailText => $"{ProviderName} · {Slug}";
}
