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
        var header = new TextBlock
        {
            Text = $"{modelName} · {DisplayTestName(resultKey)} · {statusText}",
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        return new Expander
        {
            Header = header,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel
            {
                Spacing = 3,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Children =
                {
                    new TextBlock { Text = "Detail: " + result.Detail, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = "Source: " + result.Source, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = "TestedAtUtc: " + result.TestedAtUtc.ToString("O"), TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = "Duration: " + DisplayFormatters.FormatDurationMilliseconds(result.DurationMilliseconds, 3, "null"), TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = "MetricJson: " + (result.MetricJson ?? "null"), TextWrapping = TextWrapping.Wrap }
                }
            }
        };
    }

    internal static string FormatModelSummary(
        string modelName,
        IEnumerable<KeyValuePair<string, ModelTestResult>> results,
        Func<TestStatus, string> formatStatus)
    {
        var details = results
            .OrderBy(static pair => SummaryOrder(pair.Key))
            .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{DisplayTestName(pair.Key)}: {formatStatus(pair.Value.Status)}");
        return modelName + Environment.NewLine + string.Join("，", details);
    }

    private static string DisplayTestName(string key) => key switch
    {
        TestCapabilityKeys.Text => "Text",
        TestCapabilityKeys.ToolCalling => "ToolCalling",
        TestCapabilityKeys.Vision => "Vision",
        _ => key
    };

    private static int SummaryOrder(string key) => key switch
    {
        TestCapabilityKeys.Text => 0,
        TestCapabilityKeys.ToolCalling => 1,
        TestCapabilityKeys.Vision => 2,
        _ => 3
    };
}
