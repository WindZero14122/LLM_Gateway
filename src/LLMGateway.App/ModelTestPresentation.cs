using LLMGateway.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LLMGateway.App;

/// <summary>Builds the reusable WinUI pieces shown by supplier model-test dialogs.</summary>
internal static class ModelTestPresentation
{
    private static int _payloadControlId;

    internal sealed record SuiteOptions(StackPanel Row, RadioButton Basic, RadioButton Detailed);

    internal static SuiteOptions CreateSuiteOptions()
    {
        var basic = new RadioButton
        {
            Content = "基础测试",
            IsChecked = true,
            GroupName = "TestSuite"
        };
        var detailed = new RadioButton
        {
            Content = "详细测试",
            GroupName = "TestSuite"
        };
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 24,
            Children = { basic, detailed }
        };
        return new SuiteOptions(row, basic, detailed);
    }

    internal sealed record CredentialOption(string Id, string Alias, string Mask, bool Enabled);

    internal static ComboBox CreateCredentialCombo(IReadOnlyList<CredentialOption> choices, string? primaryId)
    {
        const string header = "本次使用的 API Key";
        var combo = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(combo, header);
        AutomationProperties.SetAutomationId(combo, "ModelTestCredentialPicker");
        var selectedIndex = -1;
        foreach (var option in choices)
        {
            if (string.Equals(option.Id, primaryId, StringComparison.OrdinalIgnoreCase)) selectedIndex = combo.Items.Count;
            combo.Items.Add(new ComboBoxItem
            {
                Content = $"{option.Alias} · {option.Mask}{(option.Enabled ? string.Empty : " · 已停用，仅测试使用")}",
                Tag = option
            });
        }
        combo.SelectedIndex = selectedIndex >= 0 ? selectedIndex : combo.Items.Count > 0 ? 0 : -1;
        return combo;
    }

    internal static CredentialOption? GetSelectedCredential(ComboBox? combo)
        => (combo?.SelectedItem as ComboBoxItem)?.Tag as CredentialOption;

    internal static ScrollViewer CreateBatchResultsViewer(TextBlock statusText, StackPanel resultDetails)
    {
        return new ScrollViewer
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            // ContentDialog's right content padding is 24 DIP. Let only the
            // scrollbar reach that edge; keep card/text padding inside it.
            Margin = new Thickness(0, 0, -24, 0),
            Content = new StackPanel
            {
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                // Keep the vertical scrollbar clear of long wrapped result text.
                Margin = new Thickness(0, 0, 44, 0),
                Children = { statusText, resultDetails }
            }
        };
    }

    internal static Grid CreateResultCard(
        ContentDialog dialog,
        string modelName,
        string resultKey,
        ModelTestResult result,
        string statusText)
    {
        var passed = result.Status == TestStatus.Passed;
        var headerBackground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[
            passed ? "SystemFillColorSuccessBackgroundBrush" : "SystemFillColorCriticalBackgroundBrush"];
        var contentBackground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"];
        var contentForeground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
        var headerBorder = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"];
        var header = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Foreground = contentForeground,
            Inlines =
            {
                new Microsoft.UI.Xaml.Documents.Run
                {
                    Text = modelName,
                    FontWeight = Microsoft.UI.Text.FontWeights.Bold
                },
                new Microsoft.UI.Xaml.Documents.Run { Text = $" · {DisplayTestName(resultKey)} · {statusText}" }
            }
        };
        var expander = new Expander
        {
            Header = header,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = contentBackground,
            Content = new StackPanel
            {
                Spacing = 3,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Children =
                {
                    new TextBlock { Text = "Detail: " + result.Detail, TextWrapping = TextWrapping.Wrap, Foreground = contentForeground },
                    new TextBlock { Text = "Source: " + result.Source, TextWrapping = TextWrapping.Wrap, Foreground = contentForeground },
                    new TextBlock { Text = "TestedAtUtc: " + result.TestedAtUtc.ToString("O"), TextWrapping = TextWrapping.Wrap, Foreground = contentForeground },
                    new TextBlock { Text = "Duration: " + DisplayFormatters.FormatDurationMilliseconds(result.DurationMilliseconds, 3, "null"), TextWrapping = TextWrapping.Wrap, Foreground = contentForeground },
                    new TextBlock { Text = "MetricJson: " + (result.MetricJson ?? "null"), TextWrapping = TextWrapping.Wrap, Foreground = contentForeground },
                    CreatePayloadSection("原始请求 JSON", result.RawRequest),
                    CreatePayloadSection("原始返回文本", result.RawResponse)
                }
            }
        };
        DropdownGlass.SetEnabled(expander, false);

        // Expander.Background paints the expanded content. The built-in header
        // uses separate theme resources, so override those locally per card.
        expander.Resources["ExpanderHeaderBackground"] = headerBackground;
        expander.Resources["ExpanderHeaderForeground"] = contentForeground;
        expander.Resources["ExpanderHeaderForegroundPointerOver"] = contentForeground;
        expander.Resources["ExpanderHeaderForegroundPressed"] = contentForeground;
        expander.Resources["ExpanderHeaderBorderBrush"] = headerBorder;
        expander.Resources["ExpanderHeaderBorderPointerOverBrush"] = headerBorder;
        expander.Resources["ExpanderHeaderBorderPressedBrush"] = headerBorder;
        expander.Resources["ExpanderChevronForeground"] = contentForeground;
        expander.Resources["ExpanderChevronPointerOverForeground"] = contentForeground;
        expander.Resources["ExpanderChevronPressedForeground"] = contentForeground;
        // Keep the stock template and its input, focus and expansion behavior.
        var rim = new Border
        {
            Name = "ResultGlassEdge",
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            CornerRadius = expander.CornerRadius,
            BorderThickness = new Thickness(1)
        };
        AutomationProperties.SetAccessibilityView(rim, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        var host = new Grid { Children = { expander, rim } };
        Storyboard? material = null;
        long? token = null;
        void Clear()
        {
            material?.Stop();
            material = null;
            rim.Visibility = Visibility.Collapsed;
            rim.BorderBrush = null;
        }
        void Refresh()
        {
            Clear();
            var state = (int)dialog.GetValue(DialogCardMaterial.StateProperty);
            if (state == 0 || VisualTreeHelper.GetChildrenCount(expander) == 0 ||
                VisualTreeHelper.GetChild(expander, 0) is not FrameworkElement template ||
                template.FindName("ExpanderHeader") is not ToggleButton button)
                return;
            bool light = state == DialogCardMaterial.Light;
            var fill = WindowBackdropCoordinator.CreateInAppFrostedBrush(light, isLiquidGlass: true);
            if (headerBackground is SolidColorBrush statusBrush)
            {
                fill.TintColor = statusBrush.Color;
                fill.TintOpacity = 0.46;
                var color = statusBrush.Color;
                fill.FallbackColor = Windows.UI.Color.FromArgb(132, color.R, color.G, color.B);
            }
            // Do not destroy the template's ThemeResource expression: stopping
            // these transient overrides puts its own brushes back.
            material = new Storyboard();
            Override(button, "Background", fill);
            Override(expander, "Background", WindowBackdropCoordinator.CreateInAppFrostedBrush(light, true));
            material.Begin();
            rim.CornerRadius = expander.CornerRadius;
            rim.BorderBrush = LiquidGlassLighting.CreateXamlBrush(light, LiquidGlassLightLayer.Edge);
            rim.Visibility = Visibility.Visible;
            void Override(FrameworkElement element, string property, Brush brush)
            {
                var animation = new ObjectAnimationUsingKeyFrames { Duration = TimeSpan.Zero };
                animation.KeyFrames.Add(new DiscreteObjectKeyFrame { KeyTime = TimeSpan.Zero, Value = brush });
                Storyboard.SetTarget(animation, element);
                Storyboard.SetTargetProperty(animation, property);
                material.Children.Add(animation);
            }
        }
        expander.Loaded += (_, _) =>
        {
            token ??= dialog.RegisterPropertyChangedCallback(DialogCardMaterial.StateProperty, (_, _) => Refresh());
            Refresh();
        };
        expander.Unloaded += (_, _) =>
        {
            if (token is long registered)
                dialog.UnregisterPropertyChangedCallback(DialogCardMaterial.StateProperty, registered);
            token = null;
            Clear();
        };
        return host;
    }

    internal static void AddRawPayloadDetails(StackPanel target, ModelTestResult result)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(result);
        target.Children.Add(CreatePayloadSection("原始请求 JSON", result.RawRequest));
        target.Children.Add(CreatePayloadSection("原始返回文本", result.RawResponse));
    }

    private static StackPanel CreatePayloadSection(string title, string? payload)
    {
        var textBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = string.IsNullOrEmpty(payload) ? 64 : 180,
            MaxHeight = 240,
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        // Set AcceptsReturn before assigning text; otherwise TextBox may normalize
        // embedded newlines as a single-line control and keep only the first line.
        textBox.Text = payload is null
            ? "（无内容）"
            : ModelTestPayloadFormatter.FormatForDisplay(payload);
        ScrollViewer.SetHorizontalScrollBarVisibility(textBox, ScrollBarVisibility.Disabled);
        ScrollViewer.SetHorizontalScrollMode(textBox, ScrollMode.Disabled);
        var automationId = "ModelTestPayload_" + Interlocked.Increment(ref _payloadControlId);
        AutomationProperties.SetName(textBox, title);
        AutomationProperties.SetAutomationId(textBox, automationId);
        return new StackPanel
        {
            Spacing = 3,
            Children =
            {
                new TextBlock
                {
                    Text = title,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                },
                textBox
            }
        };
    }

    private static string DisplayTestName(string key) => key switch
    {
        TestCapabilityKeys.Text => "Text",
        TestCapabilityKeys.ToolCalling => "ToolCalling",
        TestCapabilityKeys.Vision => "Vision",
        _ => key
    };

}
