using LLMGateway.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

/// <summary>Builds the reusable WinUI pieces shown by supplier model-test dialogs.</summary>
internal static class ModelTestPresentation
{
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

    internal static ScrollViewer CreateBatchResultsViewer(TextBlock statusText, StackPanel resultDetails)
    {
        return new ScrollViewer
        {
            MaxHeight = 480,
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

    internal static Expander CreateResultCard(
        string modelName,
        string resultKey,
        ModelTestResult result,
        string statusText)
    {
        var passed = result.Status == TestStatus.Passed;
        var background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
            passed
                ? Windows.UI.Color.FromArgb(255, 46, 125, 50)
                : Windows.UI.Color.FromArgb(255, 198, 40, 40));
        var foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 255, 255));
        var contentBackground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"];
        var contentForeground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
        var header = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Foreground = foreground,
            Margin = new Thickness(16, 10, 16, 10),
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
        return new Expander
        {
            Header = header,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = background,
            Foreground = foreground,
            Padding = new Thickness(0),
            Content = new Border
            {
                Background = contentBackground,
                Padding = new Thickness(16, 10, 16, 10),
                Child = new StackPanel
                {
                    Spacing = 3,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Children =
                    {
                        new TextBlock { Text = "Detail: " + result.Detail, TextWrapping = TextWrapping.Wrap, Foreground = contentForeground },
                        new TextBlock { Text = "Source: " + result.Source, TextWrapping = TextWrapping.Wrap, Foreground = contentForeground },
                        new TextBlock { Text = "TestedAtUtc: " + result.TestedAtUtc.ToString("O"), TextWrapping = TextWrapping.Wrap, Foreground = contentForeground },
                        new TextBlock { Text = "Duration: " + DisplayFormatters.FormatDurationMilliseconds(result.DurationMilliseconds, 3, "null"), TextWrapping = TextWrapping.Wrap, Foreground = contentForeground },
                        new TextBlock { Text = "MetricJson: " + (result.MetricJson ?? "null"), TextWrapping = TextWrapping.Wrap, Foreground = contentForeground }
                    }
                }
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
