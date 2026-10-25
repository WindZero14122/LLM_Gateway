using System.Text.Json;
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
    private Window? _window;
    private string _report = Path.Combine(AppContext.BaseDirectory, "last-result.json");
    private bool _finished;
    private bool _interactive;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) => Finish(args.Exception);
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var arguments = Environment.GetCommandLineArgs();
        _report = Path.GetFullPath(Argument(arguments, "--report") ?? _report);
        _interactive = arguments.Contains("--interactive", StringComparer.Ordinal);
        try
        {
            var panel = new CodexConnectionPanel();
            panel.CodexApprovalStatusText.Text = CodexApprovalDiagnostics.Describe(
                CodexApprovalConfigurationInspector.Inspect("approvals_reviewer = 'auto_review'\n"), true, "Available", true);
            Check(panel.CodexApprovalStatusText.Text.Contains("实际审批尚未验证"), "审批诊断不冒充运行时验收");
            Check(AutomationProperties.GetAutomationId(panel.CodexApprovalStatusText) == "CodexApprovalStatusText", "审批诊断可由辅助功能定位");
            // MainPage owns persistence and the visibility event. This fixture only supplies
            // local sample choices and the matching visibility, never integration handlers.
            panel.CodexSubagentModelComboBox.Items.Add("跟随主代理");
            panel.CodexSubagentModelComboBox.Items.Add("隔离测试模型");
            panel.CodexSubagentModelComboBox.SelectedIndex = 0;
            foreach (var effort in new[] { "默认", "low", "medium", "high" })
                panel.CodexSubagentReasoningEffortComboBox.Items.Add(effort);
            panel.CodexSubagentReasoningEffortComboBox.SelectedIndex = 0;
            panel.CodexSubagentManagementSwitch.Toggled += (_, _) =>
                panel.CodexSubagentControlsPanel.Visibility = panel.CodexSubagentManagementSwitch.IsOn
                    ? Visibility.Visible : Visibility.Collapsed;

            var scroll = new ScrollViewer
            {
                Content = panel,
                HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            var root = new Border { Padding = new Thickness(24), Child = scroll, Style = (Style)Resources["WindowRootStyle"] };
            _window = new Window { Title = "Codex connection UI acceptance (isolated)", Content = root };
            _window.Activate();
            await UntilAsync(() => panel.IsLoaded && panel.XamlRoot is not null, "真实共享组件载入");

            Check(!panel.CodexUnifiedContextSwitch.IsOn, "统一上下文默认关闭");
            Check(!panel.CodexUnifiedContextComboBox.IsEnabled, "默认声明上限选择器禁用");
            Check(SelectedTokens(panel) == 400_000, "默认声明上限400k");
            var expected = ModelContextWindowTiers.Options.Where(tier => tier.TokenCount is >= 128_000 and <= 1_024_000).ToArray();
            var actual = panel.CodexUnifiedContextComboBox.Items.Cast<ComboBoxItem>().ToArray();
            Check(actual.Select(item => (int)item.Tag).SequenceEqual(expected.Select(tier => tier.TokenCount)), "选项严格复用128k至1024k档位及顺序");
            Check(actual.Select(item => item.Content.ToString()).SequenceEqual(expected.Select(tier => tier.Label)), "选项标签复用ModelContextWindowTiers");

            Toggle(panel.CodexUnifiedContextSwitch);
            Check(panel.CodexUnifiedContextSwitch.IsOn && panel.CodexUnifiedContextComboBox.IsEnabled, "AutomationToggle开启后启用下拉");
            panel.CodexUnifiedContextComboBox.SelectedItem = actual.Single(item => Equals(item.Tag, 512_000));
            Toggle(panel.CodexUnifiedContextSwitch);
            Check(!panel.CodexUnifiedContextComboBox.IsEnabled && SelectedTokens(panel) == 512_000, "关闭保留512k且禁用选择器");
            Toggle(panel.CodexUnifiedContextSwitch);
            Check(panel.CodexUnifiedContextComboBox.IsEnabled && SelectedTokens(panel) == 512_000, "重新开启保留512k");
            Toggle(panel.CodexSubagentManagementSwitch);
            Check(panel.CodexSubagentControlsPanel.Visibility == Visibility.Visible, "隔离fixture显示真实子代理选择器");

            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                root.RequestedTheme = theme;
                foreach (var width in new[] { 920, 480 })
                {
                    await ResizeAsync(root, panel, width);
                    var narrow = width < 560;
                    Check(panel.CodexApprovalStatusText.ActualWidth <= panel.ActualWidth &&
                        panel.CodexApprovalStatusText.ActualHeight > 24, $"{theme}/{width}审批诊断有界且换行");
                    var model = panel.CodexSubagentModelComboBox;
                    var effort = panel.CodexSubagentReasoningEffortComboBox;
                    var modelPoint = model.TransformToVisual(panel).TransformPoint(new Windows.Foundation.Point());
                    var effortPoint = effort.TransformToVisual(panel).TransformPoint(new Windows.Foundation.Point());
                    Check(Grid.GetColumn(effort) == (narrow ? 0 : 1) && Grid.GetRow(effort) == (narrow ? 1 : 0), $"{theme}/{width}子代理网格行列正确");
                    Check(narrow ? effortPoint.Y >= modelPoint.Y + model.ActualHeight : Math.Abs(effortPoint.Y - modelPoint.Y) < 1,
                        $"{theme}/{width}真实布局{(narrow ? "纵向" : "双栏")}");
                    Check(model.ActualWidth > 100 && effort.ActualWidth > 100 &&
                        effortPoint.X + effort.ActualWidth <= panel.ActualWidth + 1, $"{theme}/{width}选择器有界且未越出组件");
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

            var interactiveControls = new FrameworkElement[]
            {
                panel.CodexIntegrationApplyButton, panel.CodexIntegrationRestoreButton,
                panel.CodexPortableContextSwitch, panel.CodexSessionTitlePrefixSwitch,
                panel.CodexUnifiedContextSwitch, panel.CodexUnifiedContextComboBox,
                panel.CodexSubagentManagementSwitch, panel.CodexSubagentModelComboBox,
                panel.CodexSubagentReasoningEffortComboBox, panel.CodexSubagentApplyButton,
                panel.CodexSubagentRestoreButton, panel.CodexQuotaProtectionSwitch,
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

            var settingsFixture = await VerifyProductionContextWindowSaveAsync(panel);
            await VerifyProductionSessionTitleSettingAsync(panel, settingsFixture.Host, settingsFixture.Repository);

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

    private void Finish(Exception? error)
    {
        if (_finished) return;
        _finished = true;
        Directory.CreateDirectory(Path.GetDirectoryName(_report)!);
        File.WriteAllText(_report, JsonSerializer.Serialize(new
        {
            Passed = error is null, Checks = _checks, Error = error?.ToString(), Screenshots = _screenshots,
            CaptureWarnings = _captureWarnings, Layouts = _layouts, Interactive = _interactive,
            VisualReviewRequired = true,
            Scope = "Linked product UserControl and actual MainPage.CodexContextWindow and MainPage.CodexSessionTitles Load/Save/availability implementations + Core. Test-only MainPage dependency shell with memory repository and integration/reload/sync/message ports; no production MainPage, user database, Codex configuration, gateway or upstream. Keyboard checks cover focusability; no synthetic keyboard input."
        }, new JsonSerializerOptions { WriteIndented = true }));
        if (error is not null || !_interactive) Environment.Exit(error is null ? 0 : 1);
    }
}
