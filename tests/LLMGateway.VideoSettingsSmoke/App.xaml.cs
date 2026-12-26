using System.Text.Json;
using LLMGateway.App;
using LLMGateway.App.Controls;
using LLMGateway.Core;
using LLMGateway.Core.Video;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.VideoSettingsSmoke;

public partial class App : Application
{
    private readonly List<string> _checks = [];
    private readonly List<string> _screenshots = [];
    private readonly List<string> _captureNotes = [];
    private readonly Dictionary<string, object?> _diagnostics = new(StringComparer.Ordinal);
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "fixtures", Guid.NewGuid().ToString("N"));
    private Window? _window;
    private string _report = string.Empty;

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
            ? Path.GetFullPath(arguments[reportIndex + 1]) : Path.Combine(AppContext.BaseDirectory, "last-result.json");
        try
        {
            if (arguments.Contains("--key-card-glass", StringComparer.Ordinal))
            {
                var keyRoot = new Grid();
                _window = new Window { Title = "LLM Gateway Key cards acceptance (isolated)", Content = keyRoot };
                _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1440, 760));
                _window.Activate();
                await UntilAsync(() => keyRoot.XamlRoot is not null, "Key card fixture window loaded");
                var surface = new MainWindowBackgroundSurface
                {
                    AnimationsEnabledOverride = () => false,
                    HighContrastOverride = () => false
                };
                var imageStore = new MainWindowBackgroundImageStore(Path.Combine(_root, "key-appearance"));
                var settings = new MainWindowBackgroundSettings(
                    _ => Task.FromResult<IReadOnlyDictionary<string, string?>>(new Dictionary<string, string?>()),
                    _ => Task.CompletedTask, imageStore);
                await settings.LoadAsync();
                await settings.SetModeAsync(MainWindowBackgroundMode.LiquidRainbow);
                await settings.SetMaterialStyleAsync(WindowMaterialStyle.LiquidGlass);
                keyRoot.Children.Add(surface);
                surface.Attach(settings, imageStore, isPreviewMode: false);
                await UntilAsync(() => surface.CurrentRenderState is
                    { ShowLiquidRainbow: true, EffectiveMaterialStyle: WindowMaterialStyle.LiquidGlass },
                    "Isolated Liquid Rainbow backdrop loaded");
                await CheckKeyCardMaterialAsync(keyRoot);
                await CheckSidebarTaskCardMaterialAsync(keyRoot);
                await CheckGlassRimPixelsAsync(keyRoot);
                Finish(null);
                return;
            }
            if (arguments.Contains("--frosted-backdrop", StringComparer.Ordinal))
            {
                var commitIndex = Array.IndexOf(arguments, "--tested-commit");
                _diagnostics["TestedCommit"] = commitIndex >= 0 && commitIndex + 1 < arguments.Length
                    ? arguments[commitIndex + 1]
                    : null;
                var frostedRoot = new Grid();
                _window = new Window { Title = "LLM Gateway frosted backdrop acceptance (isolated)", Content = frostedRoot };
                _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(820, 650));
                _window.Activate();
                await UntilAsync(() => frostedRoot.XamlRoot is not null, "窗口载入");
                await CheckFrostedBackdropAsync(frostedRoot,
                    requireRealBlur: arguments.Contains("--require-real-blur", StringComparer.Ordinal));
                Finish(null);
                return;
            }
            var directories = new LocalAppDataDirectoryProvider("data", _root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            var initial = new VideoAnalysisSettings();
            await repository.SetAppSettingsAsync(initial.ToAppSettings());
            var root = new Grid();
            _window = new Window { Title = "LLM Gateway video settings acceptance (isolated)", Content = root };
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(820, 650));
            _window.Activate();
            await UntilAsync(() => root.XamlRoot is not null, "窗口载入");
            if (arguments.Contains("--result-card-glass", StringComparer.Ordinal))
            {
                await CheckBatchResultGlassAsync(root);
                Finish(null);
                return;
            }
            if (arguments.Contains("--dropdown-glass", StringComparer.Ordinal))
            {
                await CheckDropdownGlassAsync(root);
                Finish(null);
                return;
            }
            if (arguments.Contains("--element-marker", StringComparer.Ordinal))
            {
                await CheckElementMarkerSettingsAsync(root, repository);
                Finish(null);
                return;
            }
            var catalog = CreateCatalog();
            if (reportIndex < 0 || arguments.Contains("--interactive", StringComparer.Ordinal))
            {
                var preview = new VideoAnalysisSettingsDialog(initial, catalog, root.XamlRoot);
                _ = await preview.ShowAsync();
                return;
            }

            var editor = new VideoAnalysisSettingsDialog(initial, catalog, root.XamlRoot);
            var showing = editor.ShowAsync();
            await ReadyAsync(editor);
            Check(editor.AudioVerified.IsChecked != true, "音轨默认关闭");
            var listed = editor.ModelCombo.Items.Cast<ComboBoxItem>().Select(item => (string)item.Tag).ToArray();
            Check(listed.Contains("qwen") && listed.Contains("gemini"), "列出可执行直连模型");
            Check(!listed.Contains("codex") && !listed.Contains("responses") && !listed.Contains("claude") && !listed.Contains("unsupported") && !listed.Contains("pool"), "过滤非支持模型和竞争池");
            SelectModel(editor, "qwen");
            Check(Profiles(editor).Contains(VideoTransportProfile.QwenOmni) && !Profiles(editor).Contains(VideoTransportProfile.GeminiInline), "Qwen传输选项");
            SelectProfile(editor, VideoTransportProfile.QwenOmni);
            editor.AudioVerified.IsChecked = true;
            SelectModel(editor, "gemini");
            Check(Profiles(editor).SequenceEqual(new[] { VideoTransportProfile.Automatic, VideoTransportProfile.GeminiInline }), "Gemini传输选项");
            Check(editor.AudioVerified.IsChecked != true, "切换模型不继承音轨声明");
            SelectProfile(editor, VideoTransportProfile.GeminiInline);
            SelectModel(editor, "qwen");
            Check((VideoTransportProfile)((ComboBoxItem)editor.ProfileCombo.SelectedItem).Tag == VideoTransportProfile.QwenOmni && editor.AudioVerified.IsChecked == true, "模型设置切换保持");
            editor.InlineBox.Value = 3; editor.ConcurrencyBox.Value = 2; editor.TimeoutBox.Value = 180;
            var scroll = (ScrollViewer)editor.Dialog.Content;
            var background = Find<Border>(editor.Dialog, "BackgroundElement") ?? throw new InvalidOperationException("Missing ContentDialog BackgroundElement");
            Check(GatewayDialog.MeasureWorkDialog(1200, 900).Width == 660 &&
                  GatewayDialog.MeasureWorkDialog(560, 480).Width == 512,
                "Work dialogs use the narrower default and retain compact window margins");
            var bounds = GatewayDialog.MeasureWorkDialog(root.XamlRoot.Size.Width, root.XamlRoot.Size.Height);
            await CheckWorkDialogBoundsAsync(background, scroll, bounds, "初始");
            await CheckWorkDialogCenteredAsync(background, root, "初始");
            var primary = Find<Button>(editor.Dialog, "PrimaryButton") ?? throw new InvalidOperationException("Missing dialog button");
            var center = primary.TransformToVisual(null).TransformPoint(
                new Windows.Foundation.Point(primary.ActualWidth / 2, primary.ActualHeight / 2));
            Check(ElementMarker.TryHit(center, editor.Dialog, out var target) &&
                  ReferenceEquals(primary, target.Element) && target.Bounds.Width > 0,
                "标记模式在实际模态窗口命中原生按钮");
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(560, 480));
            await UntilAsync(() => root.XamlRoot.Size.Width <= 560 && root.XamlRoot.Size.Height <= 480, "宿主缩放");
            var resizedBounds = GatewayDialog.MeasureWorkDialog(root.XamlRoot.Size.Width, root.XamlRoot.Size.Height);
            Check(resizedBounds.Width < bounds.Width && resizedBounds.Height < bounds.Height, "宿主缩放后工作对话框收缩");
            await CheckWorkDialogBoundsAsync(background, scroll, resizedBounds, "缩放后");
            await CheckWorkDialogCenteredAsync(background, root, "缩放后");
            InvokeButton(editor, "PrimaryButton");
            var draft = await showing ?? throw new InvalidOperationException("保存没有返回draft");
            Check(draft.ModelPublicId == "qwen" && draft.MaxInlineBytes == 3 * 1024 * 1024 && draft.MaxConcurrentRequests == 2 && draft.TimeoutSeconds == 180, "保存返回真实编辑值");
            Check(draft.AudioVerifiedModelIds.SequenceEqual(new[] { "qwen-model" }) && draft.ModelProfiles["gemini-model"] == VideoTransportProfile.GeminiInline, "音轨及profile按providerModelId返回");
            Check(await repository.GetAppSettingAsync("Video.AnalysisModel") == string.Empty, "对话框只编辑draft不写库");
            await repository.SetAppSettingsAsync(draft.ToAppSettings());
            await using (var host = GatewayHost.CreateHost("http://127.0.0.1:0", directories))
            {
                var runtime = host.Services.GetRequiredService<GatewayRuntimeConfiguration>();
                await runtime.ReloadAsync();
                Check(runtime.VideoAnalysisSettingsError is null && runtime.VideoAnalysisSettings.ModelPublicId == "qwen" && runtime.VideoAnalysisSettings.TimeoutSeconds == 180, "临时库持久化及runtime重载");
            }
            var canceled = new VideoAnalysisSettingsDialog(draft, catalog, root.XamlRoot);
            var cancelShowing = canceled.ShowAsync();
            await ReadyAsync(canceled);
            canceled.TimeoutBox.Value = 300;
            InvokeButton(canceled, "CloseButton");
            Check(await cancelShowing is null && await repository.GetAppSettingAsync("Video.TimeoutSeconds") == "180", "取消不返回draft且不写库");
            await CheckModelTestCredentialPickerAsync(root.XamlRoot);
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(820, 650));
            await UntilAsync(() => root.XamlRoot.Size.Width > 680, "紧凑弹窗宿主复位");
            var compactScroll = new ScrollViewer { Content = new Border { Height = 800 } };
            var compact = new ContentDialog { XamlRoot = root.XamlRoot, Title = "紧凑弹窗测试", CloseButtonText = "关闭", Content = compactScroll };
            var compactShowing = GatewayDialog.ShowWorkAsync(compact, root.XamlRoot, maximumWidth: 580);
            await UntilAsync(() => Find<Border>(compact, "BackgroundElement") is { ActualWidth: > 0 }, "紧凑弹窗加载");
            var compactBackground = Find<Border>(compact, "BackgroundElement")!;
            var compactBounds = GatewayDialog.MeasureWorkDialog(root.XamlRoot.Size.Width, root.XamlRoot.Size.Height, 580);
            Check(compactBounds.Width == 580, "紧凑宽度上限仅用于指定弹窗");
            await CheckWorkDialogBoundsAsync(compactBackground, compactScroll, compactBounds, "紧凑弹窗初始");
            await CheckWorkDialogCenteredAsync(compactBackground, root, "紧凑弹窗初始");
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(560, 480));
            await UntilAsync(() => root.XamlRoot.Size.Width <= 560 && root.XamlRoot.Size.Height <= 480, "紧凑弹窗宿主缩放");
            var narrowCompact = GatewayDialog.MeasureWorkDialog(root.XamlRoot.Size.Width, root.XamlRoot.Size.Height, 580);
            Check(narrowCompact.Width < compactBounds.Width, "紧凑弹窗在窄窗继续收缩");
            await CheckWorkDialogBoundsAsync(compactBackground, compactScroll, narrowCompact, "紧凑弹窗缩放后");
            await CheckWorkDialogCenteredAsync(compactBackground, root, "紧凑弹窗缩放后");
            compact.Hide();
            _ = await compactShowing;


            var invalidSettings = draft with { ModelPublicId = "gemini", ModelProfiles = new Dictionary<string, VideoTransportProfile> { ["gemini-model"] = VideoTransportProfile.QwenOmni } };
            var invalid = new VideoAnalysisSettingsDialog(invalidSettings, catalog, root.XamlRoot);
            var invalidShowing = invalid.ShowAsync();
            await ReadyAsync(invalid);
            Check(((ComboBoxItem)invalid.ProfileCombo.SelectedItem).Content.ToString()!.Contains("不兼容", StringComparison.Ordinal), "非法profile保留并标明");
            InvokeButton(invalid, "PrimaryButton");
            await UntilAsync(() => invalid.ErrorText.Text.Length > 0, "非法profile保存被拒绝");
            Check(!invalidShowing.IsCompleted && invalid.Draft is null, "拒绝后对话框仍可修复");
            SelectProfile(invalid, VideoTransportProfile.GeminiInline);
            InvokeButton(invalid, "PrimaryButton");
            Check((await invalidShowing)!.ModelProfiles["gemini-model"] == VideoTransportProfile.GeminiInline, "修复profile后可保存");

            var invalidNumber = new VideoAnalysisSettingsDialog(initial, catalog, root.XamlRoot);
            var invalidNumberShowing = invalidNumber.ShowAsync();
            await ReadyAsync(invalidNumber);
            invalidNumber.ConcurrencyBox.Value = 1.5;
            InvokeButton(invalidNumber, "PrimaryButton");
            await UntilAsync(() => invalidNumber.ErrorText.Text.Length > 0, "非整数并发拒绝");
            InvokeButton(invalidNumber, "CloseButton");
            Check(await invalidNumberShowing is null, "校验失败后可取消");
            await CheckMaterialSurfaceAsync(root);
            await CheckElementMarkerSettingsAsync(root, repository);
            Finish(null);
        }
        catch (Exception exception) { Finish(exception); }
    }

    private async Task CheckModelTestCredentialPickerAsync(XamlRoot root)
    {
        ModelTestPresentation.CredentialOption[] options =
        [
            new("backup", "备用", "sk-••••1111", true),
            new("primary", "主密钥", "sk-••••2222", true),
            new("disabled", "停用", "sk-••••3333", false)
        ];
        var picker = ModelTestPresentation.CreateCredentialCombo(options, "PRIMARY");
        var suite = ModelTestPresentation.CreateSuiteOptions();
        var panel = new StackPanel { Children = { suite.Row, picker } };
        var dialog = new ContentDialog { XamlRoot = root, Content = panel, CloseButtonText = "关闭" };
        var showing = GatewayDialog.ShowWorkAsync(dialog, root);
        await UntilAsync(() => picker.IsLoaded && suite.Detailed.IsLoaded, "测试范围与密钥下拉在同一工作对话框");
        Check(suite.Basic.IsChecked == true && ModelTestPresentation.GetSelectedCredential(picker)?.Id == "primary", "默认基础测试和主密钥");
        Check(((ComboBoxItem)picker.Items[2]).Content is string label && label == "停用 · sk-••••3333 · 已停用，仅测试使用", "密钥只显示别名、掩码和停用提示");
        picker.SelectedIndex = 2;
        suite.Detailed.IsChecked = true;
        Check(ModelTestPresentation.GetSelectedCredential(picker)?.Id == "disabled" && suite.Detailed.IsChecked == true, "可同时改选测试范围和本次密钥");
        Check(ModelTestPresentation.GetSelectedCredential(ModelTestPresentation.CreateCredentialCombo(options, "missing"))?.Id == "backup", "主密钥不可用时默认首个条目");
        Check(ModelTestPresentation.GetSelectedCredential(ModelTestPresentation.CreateCredentialCombo([], null)) is null, "没有条目时不产生密钥选择");
        var close = Find<Button>(dialog, "CloseButton") ?? throw new InvalidOperationException("Missing model test CloseButton");
        ((IInvokeProvider)new ButtonAutomationPeer(close).GetPattern(PatternInterface.Invoke)).Invoke();
        Check(await showing == ContentDialogResult.None, "关闭不确认所选密钥");
    }

    private static GatewayCatalog CreateCatalog()
    {
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll(
            [new Provider("api", "API", "https://example.invalid/v1"), new Provider("gemini", "Gemini", "", ProviderKind.AntigravityOAuth), new Provider("codex", "Codex", "", ProviderKind.CodexOAuth)],
            [new ProviderModel("qwen-model", "api", "qwen3.8-omni-flash"), new ProviderModel("gemini-model", "gemini", "gemini-3.8-flash"),
             new ProviderModel("claude-model", "gemini", "claude-sonnet-4-6"), new ProviderModel("codex-model", "codex", "gpt-model"),
             new ProviderModel("responses-model", "api", "video-responses", protocolOverride: UpstreamProtocol.Responses),
             new ProviderModel("unsupported-model", "api", "video-unsupported", new CapabilityProfile(new Dictionary<Capability, CapabilityState> { [Capability.Video] = CapabilityState.Unsupported }))],
            [ExposedModel.Direct("qwen", "Qwen", new DirectModelMapping("qwen-model")), ExposedModel.Direct("gemini", "Gemini", new DirectModelMapping("gemini-model")),
             ExposedModel.Direct("claude", "Claude", new DirectModelMapping("claude-model")), ExposedModel.Direct("codex", "Codex", new DirectModelMapping("codex-model")),
             ExposedModel.Direct("responses", "Responses", new DirectModelMapping("responses-model")), ExposedModel.Direct("unsupported", "Unsupported", new DirectModelMapping("unsupported-model")),
             ExposedModel.Race("pool", "Pool", new RaceModelConfig([new RaceModelMember("qwen-model")], enableInternalReuse: true))]);
        return catalog;
    }

    private static void SelectModel(VideoAnalysisSettingsDialog editor, string id)
        => editor.ModelCombo.SelectedItem = editor.ModelCombo.Items.Cast<ComboBoxItem>().Single(item => Equals(item.Tag, id));
    private static void SelectProfile(VideoAnalysisSettingsDialog editor, VideoTransportProfile profile)
        => editor.ProfileCombo.SelectedItem = editor.ProfileCombo.Items.Cast<ComboBoxItem>().Single(item => Equals(item.Tag, profile));
    private static VideoTransportProfile[] Profiles(VideoAnalysisSettingsDialog editor)
        => editor.ProfileCombo.Items.Cast<ComboBoxItem>().Select(item => (VideoTransportProfile)item.Tag).ToArray();
    private static T? Find<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is T element && element.Name == name) return element;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (Find<T>(VisualTreeHelper.GetChild(root, index), name) is { } child) return child;
        return null;
    }
    private static void InvokeButton(VideoAnalysisSettingsDialog editor, string name)
    {
        var button = Find<Button>(editor.Dialog, name) ?? throw new InvalidOperationException("Missing real dialog button: " + name);
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }
    private async Task ReadyAsync(VideoAnalysisSettingsDialog editor)
        => await UntilAsync(() => editor.Dialog.IsLoaded && Find<Button>(editor.Dialog, "PrimaryButton") is not null, "真实ContentDialog载入");
    private async Task CheckWorkDialogBoundsAsync(Border background, ScrollViewer scroll, GatewayDialog.WorkDialogBounds bounds, string phase)
    {
        try
        {
            await UntilAsync(() =>
                Math.Abs(background.ActualWidth - bounds.Width) < 1 &&
                Math.Abs(background.ActualHeight - bounds.Height) < 1 &&
                scroll.ActualHeight > 0 && scroll.ActualHeight <= bounds.ContentHeight + 1 && scroll.ViewportHeight > 0,
                $"{phase}工作对话框统一尺寸与滚动布局");
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException(
                $"{phase}尺寸实际={background.ActualWidth:F1}x{background.ActualHeight:F1}, 期望={bounds.Width:F1}x{bounds.Height:F1}; " +
                $"Content={scroll.ActualWidth:F1}x{scroll.ActualHeight:F1}, Viewport={scroll.ViewportWidth:F1}x{scroll.ViewportHeight:F1}, " +
                $"MaxHeight={scroll.MaxHeight:F1}; Dialog={((FrameworkElement)scroll.XamlRoot.Content).ActualWidth:F1}x{((FrameworkElement)scroll.XamlRoot.Content).ActualHeight:F1}");
        }
        Check(Math.Abs(background.ActualWidth - bounds.Width) < 1, $"{phase}工作对话框统一宽度（实际 {background.ActualWidth:F1}，期望 {bounds.Width:F1}）");
        Check(Math.Abs(background.ActualHeight - bounds.Height) < 1, $"{phase}工作对话框统一高度（实际 {background.ActualHeight:F1}，期望 {bounds.Height:F1}）");
        Check(scroll.ActualHeight <= bounds.ContentHeight + 1, $"{phase}滚动容器布局有界");
    }
    private async Task CheckWorkDialogCenteredAsync(Border background, FrameworkElement host, string phase)
    {
        double deltaX = double.NaN, deltaY = double.NaN;
        try
        {
            await UntilAsync(() =>
            {
                // Transform both visuals to their shared XAML-root coordinates,
                // rather than comparing the dialog with its own popup origin.
                var panelCenter = background.TransformToVisual(null).TransformPoint(
                    new Windows.Foundation.Point(background.ActualWidth / 2, background.ActualHeight / 2));
                var hostCenter = host.TransformToVisual(null).TransformPoint(
                    new Windows.Foundation.Point(host.ActualWidth / 2, host.ActualHeight / 2));
                deltaX = panelCenter.X - hostCenter.X;
                deltaY = panelCenter.Y - hostCenter.Y;
                return Math.Abs(deltaX) < 2 && Math.Abs(deltaY) < 2;
            }, $"{phase}工作对话框相对窗口水平和垂直居中");
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException($"{phase}对话框中心偏移：X={deltaX:F1} DIP，Y={deltaY:F1} DIP");
        }
    }

    private async Task CheckBatchResultGlassAsync(Grid root)
    {
        foreach (var light in new[] { false, true })
        {
            root.RequestedTheme = light ? ElementTheme.Light : ElementTheme.Dark;
            _window!.AppWindow.Resize(new Windows.Graphics.SizeInt32(light ? 650 : 1420, 840));
            var rows = new StackPanel();
            var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = "Batch tests (fixture)",
                CloseButtonText = "Close", Content = ModelTestPresentation.CreateBatchResultsViewer(new(), rows) };
            var state = new DialogAppearanceInput(WindowMaterialStyle.LiquidGlass, MainWindowBackgroundMode.LiquidRainbow, light, false, true);
            void Apply(DialogAppearanceInput input) => WindowBackdropCoordinator.ApplySharedDialogAppearance(dialog, null, input);
            Apply(state);
            var show = GatewayDialog.ShowWorkAsync(dialog, root.XamlRoot);
            try
            {
                await UntilAsync(() => rows.IsLoaded, "Real batch result dialog opened before results");
                var normal = new Expander { Header = "Unrelated expander" };
                rows.Children.Add(normal);
                var colors = new List<Windows.UI.Color>();
                foreach (bool pass in new[] { true, false })
                {
                    var result = pass ? ModelTestResult.Passed("text", "ok", TestSource.AutoTest)
                                      : ModelTestResult.Failed("text", "failed", TestSource.AutoTest);
                    var card = ModelTestPresentation.CreateResultCard(dialog, "synthetic", "text", result, result.Status.ToString());
                    rows.Children.Add(card);
                    var exp = (Expander)card.Children[0];
                    var edge = (Border)card.Children[1];
                    Microsoft.UI.Xaml.Controls.Primitives.ToggleButton? Header() =>
                        Find<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(exp, "ExpanderHeader");
                    await UntilAsync(() => Header()?.Background is AcrylicBrush && edge.BorderBrush is RadialGradientBrush &&
                        edge.Visibility == Visibility.Visible && !edge.IsHitTestVisible, "Live appended result displays glass without blocking input");
                    var nativeHeader = Header()!;
                    var fill = (AcrylicBrush)nativeHeader.Background;
                    colors.Add(fill.TintColor);
                    Check(fill.FallbackColor.A < 255 && nativeHeader.Focus(FocusState.Keyboard), "Translucent fallback and keyboard focus");
                    foreach (var visualState in new[] { "PointerOver", "Pressed", "Normal" })
                        Check(VisualStateManager.GoToState(nativeHeader, visualState, false) &&
                            Find<Grid>(nativeHeader, "ToggleButtonGrid")?.Background is AcrylicBrush,
                            $"Native {visualState} state preserves glass");
                    var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                    await bitmap.RenderAsync(edge, 320, 48);
                    var buffer = await bitmap.GetPixelsAsync();
                    var pixels = new byte[buffer.Length];
                    using (var reader = Windows.Storage.Streams.DataReader.FromBuffer(buffer)) reader.ReadBytes(pixels);
                    int Alpha(int x, int y) => pixels[(y * bitmap.PixelWidth + x) * 4 + 3];
                    Check(Alpha(bitmap.PixelWidth / 6, 0) > Alpha(bitmap.PixelWidth / 6, bitmap.PixelHeight - 1),
                        "Rendered result card rim is lit from upper left");
                    var peer = FrameworkElementAutomationPeer.CreatePeerForElement(exp);
                    var provider = (IExpandCollapseProvider)peer.GetPattern(PatternInterface.ExpandCollapse);
                    provider.Expand();
                    await UntilAsync(() => exp.IsExpanded && Find<Border>(exp, "ExpanderContent")?.Background is AcrylicBrush,
                        "Native accessible expander reveals glass details");
                    provider.Collapse();
                    await UntilAsync(() => !exp.IsExpanded, "Native accessible collapse");
                    foreach (var fallback in new[] { state with { MaterialStyle = WindowMaterialStyle.Mica },
                        state with { MaterialStyle = WindowMaterialStyle.FrostedGlass }, state with { IsHighContrast = true },
                        state with { SystemTransparencyEnabled = false } })
                    {
                        Apply(fallback);
                        await UntilAsync(() => Header()?.Background is SolidColorBrush && exp.Background is not AcrylicBrush &&
                            edge.Visibility == Visibility.Collapsed, "Native result resources restored");
                        Apply(state);
                        await UntilAsync(() => Header()?.Background is AcrylicBrush, "Live result returns to glass");
                    }
                }
                Check(!colors[0].Equals(colors[1]), "Pass/failure tints stay distinct");
                Check(Find<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(normal, "ExpanderHeader")?.Background is not AcrylicBrush,
                    "Unrelated template untouched");
            }
            finally { dialog.Hide(); await show; }
        }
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
        Directory.CreateDirectory(Path.GetDirectoryName(_report)!);
        File.WriteAllText(_report, JsonSerializer.Serialize(new
        {
            Passed = error is null,
            Checks = _checks,
            Screenshots = _screenshots,
            CaptureNotes = _captureNotes,
            Diagnostics = _diagnostics,
            Error = error?.ToString(),
            FixtureRoot = _root
        }, new JsonSerializerOptions { WriteIndented = true }));
        Environment.Exit(error is null ? 0 : 1);
    }
}
