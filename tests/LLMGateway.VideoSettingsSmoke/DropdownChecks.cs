using LLMGateway.App;
using LLMGateway.App.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.VideoSettingsSmoke;

public partial class App
{
    private async Task CheckDropdownGlassAsync(Grid root)
    {
        var combo = new ComboBox { ItemsSource = new[] { "alpha", "beta" }, SelectedIndex = 0 };
        var menu = new MenuFlyout { Items = { new MenuFlyoutItem { Text = "gamma" } } };
        var trigger = new DropDownButton { Content = "Menu", Flyout = menu };
        var suggest = new AutoSuggestBox { ItemsSource = new[] { "delta", "zeta" } };
        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(DropdownGlass.EnabledProperty, true));
        var flyout = new Flyout { FlyoutPresenterStyle = style, Content = new Button { Content = "Tabs" } };
        var defaultFlyout = new Flyout { Content = new TextBlock { Text = "Implicit flyout" } };
        var expander = new Expander
        {
            Header = "Basalt 高级参数",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new TextBlock { Text = "Expanded body" }
        };
        var optedOutExpander = new Expander
        {
            Header = "Status card opted out",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new TextBlock { Text = "Custom body" }
        };
        DropdownGlass.SetEnabled(optedOutExpander, false);
        var hostPanel = new StackPanel { Spacing = 8, Children = { combo, trigger, suggest, expander, optedOutExpander } };
        root.Children.Add(hostPanel);
        await UntilAsync(() => combo.IsLoaded && expander.IsLoaded && optedOutExpander.IsLoaded, "Dropdown and expander fixtures loaded");
        WindowBackdropCoordinator.HighContrastOverride = () => false;
        WindowBackdropCoordinator.TransparencyEnabledOverride = () => true;
        DropdownGlass.SetPreferences(WindowMaterialStyle.LiquidGlass, MainWindowBackgroundMode.LiquidRainbow);

        T? Open<T>() where T : FrameworkElement =>
            VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Select(p => p.Child).OfType<T>().FirstOrDefault();
        Microsoft.UI.Xaml.Controls.Primitives.ToggleButton ExpanderHeader(Expander target) =>
            (Microsoft.UI.Xaml.Controls.Primitives.ToggleButton)((FrameworkElement)VisualTreeHelper.GetChild(target, 0)).FindName("ExpanderHeader");
        Border? ExpanderRim(Expander target) =>
            ((Grid)VisualTreeHelper.GetChild(target, 0)).Children.OfType<Border>().FirstOrDefault(b => b.Name == "DropdownGlassEdge");

        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        {
            root.RequestedTheme = theme;
            combo.IsDropDownOpen = true;
            await UntilAsync(() => Open<FrameworkElement>() is not null, $"{theme} Combo popup open");
            var panel = (Border)((FrameworkElement)VisualTreeHelper.GetChild(combo, 0)).FindName("PopupBorder");
            await UntilAsync(() => panel.Background is AcrylicBrush && panel.BorderBrush is RadialGradientBrush,
                $"{theme} ComboBox popup gets glass");
            var fill = (AcrylicBrush)panel.Background;
            Check(fill.FallbackColor.A >= 230 && (fill.TintColor.R > 128) == (theme == ElementTheme.Light) &&
                  combo.SelectedIndex == 0 && combo.IsTabStop, $"{theme} tint matches the popup and selection stays put");
            DropdownGlass.SetPreferences(WindowMaterialStyle.Mica, MainWindowBackgroundMode.LiquidRainbow);
            await UntilAsync(() => panel.Background is AcrylicBrush && panel.BorderBrush is not RadialGradientBrush, $"{theme} ComboBox keeps blur without the Liquid Glass rim");
            DropdownGlass.SetPreferences(WindowMaterialStyle.LiquidGlass, MainWindowBackgroundMode.LiquidRainbow);
            await UntilAsync(() => panel.BorderBrush is RadialGradientBrush, $"{theme} open ComboBox resumes glass");
            combo.IsDropDownOpen = false;
            await UntilAsync(() => !panel.IsLoaded && panel.BorderBrush is not RadialGradientBrush, $"{theme} ComboBox overlay released");
            menu.ShowAt(trigger);
            await UntilAsync(() => Open<MenuFlyoutPresenter>() is { Background: AcrylicBrush, BorderBrush: RadialGradientBrush },
                $"{theme} menu presenter gets glass");
            var presenter = Open<MenuFlyoutPresenter>()!;
            DropdownGlass.SetPreferences(WindowMaterialStyle.FrostedGlass, MainWindowBackgroundMode.Default);
            await UntilAsync(() => presenter.Background is AcrylicBrush && presenter.BorderBrush is not RadialGradientBrush && menu.Items[0].IsEnabled,
                $"{theme} menu retains blur and interaction on frosted glass");
            menu.Hide();
            await UntilAsync(() => Open<MenuFlyoutPresenter>() is null, $"{theme} menu dismissed");
            DropdownGlass.SetPreferences(WindowMaterialStyle.LiquidGlass, MainWindowBackgroundMode.LocalImage);
            suggest.Focus(FocusState.Programmatic);
            suggest.IsSuggestionListOpen = true;
            await UntilAsync(() => Open<Border>() is { Name: "SuggestionsContainer", Background: AcrylicBrush, BorderBrush: RadialGradientBrush },
                $"{theme} address suggestions get glass");
            suggest.IsSuggestionListOpen = false;
            await UntilAsync(() => Open<Border>() is null, $"{theme} suggestions dismissed");
            flyout.ShowAt(trigger);
            await UntilAsync(() => Open<FlyoutPresenter>() is { Background: AcrylicBrush, BorderBrush: RadialGradientBrush },
                $"{theme} tab list gets glass");
            flyout.Hide();
            await UntilAsync(() => Open<FlyoutPresenter>() is null, $"{theme} tab list dismissed");
            defaultFlyout.ShowAt(trigger);
            await UntilAsync(() => Open<FlyoutPresenter>() is { Background: AcrylicBrush, BorderBrush: RadialGradientBrush },
                $"{theme} implicit FlyoutPresenter gets glass");
            defaultFlyout.Hide();
            await UntilAsync(() => Open<FlyoutPresenter>() is null, $"{theme} implicit FlyoutPresenter dismissed");

            DropdownGlass.SetPreferences(WindowMaterialStyle.LiquidGlass, MainWindowBackgroundMode.LiquidRainbow);
            var header = ExpanderHeader(expander);
            await UntilAsync(() => header.Background is SolidColorBrush headerBrush && headerBrush.Color.A == (theme == ElementTheme.Light ? 64 : 60) &&
                                   ExpanderRim(expander) is { Visibility: Visibility.Visible, IsHitTestVisible: false, BorderBrush: RadialGradientBrush } &&
                                   expander.Background is SolidColorBrush contentBrush && contentBrush.Color.A == (theme == ElementTheme.Light ? 64 : 60) &&
                                   expander.BorderBrush is SolidColorBrush { Color.A: 0 },
                $"{theme} Expander gets LiquidGlass header, unified rim, and content surface");
            var rim = ExpanderRim(expander)!;
            Check(rim.BorderThickness == new Thickness(1) &&
                  Microsoft.UI.Xaml.Automation.AutomationProperties.GetAccessibilityView(rim) == Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw &&
                  Math.Abs(rim.ActualHeight - header.ActualHeight) < 1.5,
                $"{theme} collapsed Expander rim wraps header with 1px raw border");
            var headerFill = (SolidColorBrush)header.Background;
            Check((headerFill.Color.R > 128) == (theme == ElementTheme.Light),
                $"{theme} Expander tint matches requested theme");
            Check(ExpanderRim(optedOutExpander) is null && optedOutExpander.Background is not SolidColorBrush { Color.A: 60 or 64 },
                $"{theme} opted-out Expander retains native surface without rim");

            var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.FromElement(expander)
                ?? Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(expander);
            var expandCollapse = (Microsoft.UI.Xaml.Automation.Provider.IExpandCollapseProvider)
                peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.ExpandCollapse);
            Check(expandCollapse.ExpandCollapseState == Microsoft.UI.Xaml.Automation.ExpandCollapseState.Collapsed,
                $"{theme} Expander starts collapsed in UIA");
            expandCollapse.Expand();
            await UntilAsync(() => expander.IsExpanded &&
                expandCollapse.ExpandCollapseState == Microsoft.UI.Xaml.Automation.ExpandCollapseState.Expanded,
                $"{theme} Expander expands cleanly via UIA");
            await UntilAsync(() => Math.Abs(rim.ActualHeight - expander.ActualHeight) < 1.5,
                $"{theme} expanded Expander rim spans header and content");
            expandCollapse.Collapse();
            await UntilAsync(() => !expander.IsExpanded &&
                expandCollapse.ExpandCollapseState == Microsoft.UI.Xaml.Automation.ExpandCollapseState.Collapsed,
                $"{theme} Expander collapses cleanly via UIA");
            Check(header.IsTabStop && header.Focus(FocusState.Keyboard), $"{theme} ExpanderHeader keeps keyboard focusability");

            DropdownGlass.SetPreferences(WindowMaterialStyle.Mica, MainWindowBackgroundMode.LiquidRainbow);
            await UntilAsync(() => ExpanderRim(expander) is { Visibility: Visibility.Collapsed, BorderBrush: null } &&
                                   expander.BorderBrush is not SolidColorBrush { Color.A: 0 },
                $"{theme} Expander falls back cleanly on Mica");
            DropdownGlass.SetPreferences(WindowMaterialStyle.FrostedGlass, MainWindowBackgroundMode.Default);
            await UntilAsync(() => ExpanderRim(expander) is { Visibility: Visibility.Collapsed, BorderBrush: null } &&
                                   expander.BorderBrush is not SolidColorBrush { Color.A: 0 },
                $"{theme} Expander falls back cleanly on FrostedGlass");
            DropdownGlass.SetPreferences(WindowMaterialStyle.LiquidGlass, MainWindowBackgroundMode.LiquidRainbow);
            await UntilAsync(() => header.Background is SolidColorBrush headerResume && headerResume.Color.A is 60 or 64 &&
                                   ExpanderRim(expander) is { Visibility: Visibility.Visible, BorderBrush: RadialGradientBrush },
                $"{theme} Expander resumes LiquidGlass");
        }

        foreach (var (contrast, transparency) in new[] { (true, true), (false, false), (false, true) })
        {
            WindowBackdropCoordinator.HighContrastOverride = () => contrast;
            WindowBackdropCoordinator.TransparencyEnabledOverride = () => transparency;
            var probed = new Expander { Header = "Probe", Content = new TextBlock { Text = "Body" } };
            hostPanel.Children.Add(probed);
            await UntilAsync(() => probed.IsLoaded, "Probed Expander loaded");
            var probedHeader = ExpanderHeader(probed);
            var expectGlass = !contrast && transparency;
            await UntilAsync(() => (ExpanderRim(probed) is { Visibility: Visibility.Visible, BorderBrush: RadialGradientBrush }) == expectGlass &&
                                   (probedHeader.Background is SolidColorBrush { Color.A: 60 or 64 }) == expectGlass &&
                                   (probed.BorderBrush is SolidColorBrush { Color.A: 0 }) == expectGlass &&
                                   (probed.Background is SolidColorBrush { Color.A: 60 or 64 }) == expectGlass,
                $"Probed Expander: high contrast {contrast}, transparency {transparency}, glass {expectGlass}");
            hostPanel.Children.Remove(probed);
            await UntilAsync(() => !probed.IsLoaded && ExpanderRim(probed) is null,
                "Probed Expander cleaned up on unload");
        }

        hostPanel.Children.Remove(expander);
        await UntilAsync(() => !expander.IsLoaded && ExpanderRim(expander) is null &&
                               expander.BorderBrush is not SolidColorBrush { Color.A: 0 },
            "Unloaded Expander stops Storyboard and removes glass rim");
        hostPanel.Children.Add(expander);
        await UntilAsync(() => expander.IsLoaded &&
                               ExpanderRim(expander) is { Visibility: Visibility.Visible, BorderBrush: RadialGradientBrush },
            "Re-loaded Expander re-attaches LiquidGlass rim cleanly");

        var target = new Button { Content = "Context" };
        var context = new MenuFlyout { Items = { new MenuFlyoutItem { Text = "Copy" } } };
        target.ContextFlyout = context;
        var secondary = new Window { Content = target };
        secondary.Activate();
        await UntilAsync(() => target.IsLoaded, "Secondary window loaded");
        bool closed = false;
        context.Closed += (_, _) => closed = true;
        foreach (var (contrast, transparency) in new[] { (true, true), (false, false), (false, true) })
        {
            WindowBackdropCoordinator.HighContrastOverride = () => contrast;
            WindowBackdropCoordinator.TransparencyEnabledOverride = () => transparency;
            closed = false;
            context.ShowAt(target);
            MenuFlyoutPresenter? Current() => VisualTreeHelper.GetOpenPopupsForXamlRoot(target.XamlRoot)
                .Select(p => p.Child).OfType<MenuFlyoutPresenter>().FirstOrDefault();
            await UntilAsync(() => Current()?.IsLoaded == true, "Secondary context menu opened");
            bool glass = !contrast && transparency;
            await UntilAsync(() => Current() is { } panel && (panel.BorderBrush is RadialGradientBrush) == glass,
                $"Secondary context menu: high contrast {contrast}, transparency {transparency}, glass {glass}");
            var old = Current()!;
            context.Hide();
            await UntilAsync(() => closed && !old.IsLoaded && old.BorderBrush is not RadialGradientBrush,
                "Secondary context menu fully dismissed and restored");
        }
        secondary.Close();
        await CaptureExpanderVisualsAsync(root);
    }

    private async Task CaptureExpanderVisualsAsync(Grid root)
    {
        var visualRoot = new Grid { Width = 760, Height = 560 };
        var surface = new MainWindowBackgroundSurface
        {
            AnimationsEnabledOverride = () => false,
            HighContrastOverride = () => false
        };
        var imageStore = new MainWindowBackgroundImageStore(Path.Combine(_root, "expander-visual"));
        var settings = new MainWindowBackgroundSettings(
            _ => Task.FromResult<IReadOnlyDictionary<string, string?>>(new Dictionary<string, string?>()),
            _ => Task.CompletedTask, imageStore);
        await settings.LoadAsync();
        await settings.SetModeAsync(MainWindowBackgroundMode.LiquidRainbow);
        await settings.SetMaterialStyleAsync(WindowMaterialStyle.LiquidGlass);
        visualRoot.Children.Add(surface);
        surface.Attach(settings, imageStore, isPreviewMode: false);

        var card = new Border
        {
            Padding = new Thickness(16),
            Margin = new Thickness(24),
            CornerRadius = new CornerRadius(10),
            VerticalAlignment = VerticalAlignment.Top
        };
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(new TextBlock { Text = "Basalt 托管配置（视觉验收夹具）", Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] });
        var collapsed = new Expander
        {
            Header = "思考与采样默认（已设 2 项）",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new TextBlock { Text = "temperature: 0.7 / reasoning-effort: high" }
        };
        var expanded = new Expander
        {
            Header = "全局服务参数（server）",
            IsExpanded = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = "lazy: true — 启动时不立即加载模型" },
                    new TextBlock { Text = "more-samplers: on — 允许扩展采样器" }
                }
            }
        };
        var optedOut = new Expander
        {
            Header = "测试结果卡（局部状态色已排除全局样式）",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new TextBlock { Text = "Passed" }
        };
        optedOut.Resources["ExpanderHeaderBackground"] = new SolidColorBrush(Windows.UI.Color.FromArgb(140, 20, 120, 60));
        DropdownGlass.SetEnabled(optedOut, false);
        stack.Children.Add(collapsed);
        stack.Children.Add(expanded);
        stack.Children.Add(optedOut);
        card.Child = stack;
        visualRoot.Children.Add(card);

        root.Children.Clear();
        root.Children.Add(visualRoot);
        await UntilAsync(() => surface.CurrentRenderState is
            { ShowLiquidRainbow: true, EffectiveMaterialStyle: WindowMaterialStyle.LiquidGlass },
            "Expander visual rainbow surface loaded");

        async Task<(byte[] Pixels, int Width, int Height)> SnapAsync(string name, ElementTheme theme, WindowMaterialStyle style, bool highContrast)
        {
            WindowBackdropCoordinator.HighContrastOverride = () => highContrast;
            WindowBackdropCoordinator.TransparencyEnabledOverride = () => !highContrast;
            surface.HighContrastOverride = () => highContrast;
            root.RequestedTheme = theme;
            visualRoot.RequestedTheme = theme;
            await settings.SetMaterialStyleAsync(style);
            DropdownGlass.SetPreferences(style, MainWindowBackgroundMode.LiquidRainbow);
            MaterialSurface.Apply(card, surface.CurrentRenderState, floating: false);
            // Force Expander re-check when high contrast flips in the fixture.
            if (highContrast)
            {
                stack.Children.Remove(collapsed);
                stack.Children.Remove(expanded);
                stack.Children.Insert(1, collapsed);
                stack.Children.Insert(2, expanded);
            }
            await Task.Delay(250);
            visualRoot.UpdateLayout();
            var rtb = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
            await rtb.RenderAsync(visualRoot);
            var buffer = await rtb.GetPixelsAsync();
            var pixels = new byte[buffer.Length];
            using (var reader = Windows.Storage.Streams.DataReader.FromBuffer(buffer))
                reader.ReadBytes(pixels);
            var path = await SavePngAsync(pixels, rtb.PixelWidth, rtb.PixelHeight, name, Windows.Graphics.Imaging.BitmapAlphaMode.Ignore);
            _screenshots.Add(path);
            return (pixels, rtb.PixelWidth, rtb.PixelHeight);
        }

        double SampleEdgeLuma(byte[] pixels, int width, int height, FrameworkElement target, bool topLeft)
        {
            var scaleX = width / visualRoot.ActualWidth;
            var scaleY = height / visualRoot.ActualHeight;
            var bounds = target.TransformToVisual(visualRoot)
                .TransformBounds(new Windows.Foundation.Rect(0, 0, target.ActualWidth, target.ActualHeight));
            var xStart = topLeft ? (int)Math.Round((bounds.Left + 8) * scaleX) : (int)Math.Round((bounds.Right - 24) * scaleX);
            var xEnd = topLeft ? (int)Math.Round((bounds.Left + 24) * scaleX) : (int)Math.Round((bounds.Right - 8) * scaleX);
            var yBandStart = topLeft ? (int)Math.Round(bounds.Top * scaleY) : (int)Math.Round((bounds.Bottom - 2) * scaleY);
            var yBandEnd = topLeft ? (int)Math.Round((bounds.Top + 2) * scaleY) : (int)Math.Round(bounds.Bottom * scaleY);
            double best = 0;
            for (var y = Math.Clamp(yBandStart, 0, height - 1); y <= Math.Clamp(yBandEnd, 0, height - 1); y++)
            {
                for (var x = Math.Clamp(xStart, 0, width - 1); x <= Math.Clamp(xEnd, 0, width - 1); x++)
                {
                    var idx = (y * width + x) * 4;
                    var luma = 0.114 * pixels[idx] + 0.587 * pixels[idx + 1] + 0.299 * pixels[idx + 2];
                    if (luma > best) best = luma;
                }
            }
            return best;
        }

        var darkGlass = await SnapAsync("expander-dark-liquid-rainbow", ElementTheme.Dark, WindowMaterialStyle.LiquidGlass, highContrast: false);
        await SnapAsync("expander-light-liquid-rainbow", ElementTheme.Light, WindowMaterialStyle.LiquidGlass, highContrast: false);
        var darkMica = await SnapAsync("expander-dark-mica", ElementTheme.Dark, WindowMaterialStyle.Mica, highContrast: false);
        await SnapAsync("expander-dark-highcontrast", ElementTheme.Dark, WindowMaterialStyle.LiquidGlass, highContrast: true);

        foreach (var (label, target) in new[] { ("collapsed", collapsed), ("expanded", expanded) })
        {
            var topLeftGlass = SampleEdgeLuma(darkGlass.Pixels, darkGlass.Width, darkGlass.Height, target, topLeft: true);
            var bottomRightGlass = SampleEdgeLuma(darkGlass.Pixels, darkGlass.Width, darkGlass.Height, target, topLeft: false);
            var topLeftMica = SampleEdgeLuma(darkMica.Pixels, darkMica.Width, darkMica.Height, target, topLeft: true);
            Check(topLeftGlass > bottomRightGlass + 20 && topLeftGlass > topLeftMica + 20,
                $"Dark LiquidGlass {label} Expander top-left border highlight rendered visibly (TL={topLeftGlass:F1}, BR={bottomRightGlass:F1}, MicaTL={topLeftMica:F1})");
        }
    }
}
