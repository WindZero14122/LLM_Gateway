using System.Globalization;
using LLMGateway.Core.Quota;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.App;

public sealed partial class OAuthQuotaReferenceView : UserControl
{
    private OAuthQuotaReferencePresentation? _presentation;
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    private bool _showHeader = true;
    private bool _showGroupDescription = true;

    public bool ShowGroupDescription
    {
        get => _showGroupDescription;
        set
        {
            if (_showGroupDescription != value)
            {
                _showGroupDescription = value;
                Render();
            }
        }
    }

    public OAuthQuotaReferenceView()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) => Render();
    }

    internal void Apply(OAuthQuotaReferencePresentation presentation, DateTimeOffset now, bool showHeader = true, bool? showGroupDescription = null)
    {
        _presentation = presentation;
        _now = now;
        _showHeader = showHeader;
        if (showGroupDescription is { } showDescription)
        {
            _showGroupDescription = showDescription;
        }
        Render();
    }

    internal void UpdateCountdowns(DateTimeOffset now)
    {
        _now = now;
        Render();
    }

    private void Render()
    {
        GroupsPanel.Children.Clear();
        if (_presentation is not { } presentation)
        {
            HeaderText.Visibility = _showHeader ? Visibility.Visible : Visibility.Collapsed;
            HeaderText.Text = string.Empty;
            AccountInfoText.Text = string.Empty;
            AccountInfoText.Visibility = Visibility.Collapsed;
            StatusText.Text = string.Empty;
            StatusText.Visibility = Visibility.Collapsed;
            return;
        }

        HeaderText.Visibility = _showHeader ? Visibility.Visible : Visibility.Collapsed;
        if (presentation.FetchedAtUtc is { } fetchedAt)
        {
            HeaderText.Text = presentation.Title + " " + ProviderQuotaText.UpdatedAtRelative(fetchedAt, _now);
            ToolTipService.SetToolTip(HeaderText, presentation.Title + " " + ProviderQuotaText.UpdatedAt(fetchedAt));
        }
        else
        {
            HeaderText.Text = presentation.Title;
            ToolTipService.SetToolTip(HeaderText, null);
        }

        foreach (var group in presentation.Groups)
        {
            var groupPanel = new StackPanel { Spacing = 8 };
            if (!string.IsNullOrWhiteSpace(group.DisplayName))
            {
                groupPanel.Children.Add(new TextBlock
                {
                    Text = group.DisplayName,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });
            }
            if (_showGroupDescription && !string.IsNullOrWhiteSpace(group.Description))
            {
                groupPanel.Children.Add(new TextBlock
                {
                    Text = group.Description,
                    FontSize = 12,
                    Foreground = SecondaryBrush(),
                    TextWrapping = TextWrapping.Wrap
                });
            }
            foreach (var window in group.Windows) groupPanel.Children.Add(CreateWindow(window));
            GroupsPanel.Children.Add(groupPanel);
        }

        AccountInfoText.Text = presentation.AccountInfo ?? string.Empty;
        AccountInfoText.Visibility = string.IsNullOrWhiteSpace(AccountInfoText.Text)
            ? Visibility.Collapsed : Visibility.Visible;
        StatusText.Text = presentation.Status ?? string.Empty;
        StatusText.Visibility = string.IsNullOrWhiteSpace(StatusText.Text)
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private FrameworkElement CreateWindow(OAuthQuotaReferenceWindow window)
    {
        var content = new StackPanel { Spacing = 8 };
        var heading = new Grid { ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } }, ColumnSpacing = 6 };
        heading.Children.Add(new TextBlock
        {
            Text = window.DisplayName,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        if (window.EstimateValue is { } estimate)
        {
            var suffix = EstimateSuffix(window.EstimateMetadata);
            var estimateText = new TextBlock
            {
                Text = $"(≈¥{estimate.ToString("N2", CultureInfo.CurrentCulture)}{suffix})",
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetColumn(estimateText, 1);

            var tooltip = BuildEstimateToolTip(window);
            if (!string.IsNullOrWhiteSpace(tooltip))
                ToolTipService.SetToolTip(estimateText, tooltip);
            heading.Children.Add(estimateText);
        }
        content.Children.Add(heading);

        var body = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition() }, ColumnSpacing = 16 };
        var ring = new QuotaRing { Width = 76, Height = 76 };
        ring.Update(window.RemainingSweepFraction ?? 0d, window.RingState,
            window.RemainingPercent is { } remaining ? ProviderQuotaText.Percent(remaining) : "—");
        body.Children.Add(ring);

        var details = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        details.Children.Add(new TextBlock
        {
            Text = "已用 " + (window.UsedPercent is { } used ? ProviderQuotaText.Percent(used) : "—"),
            TextWrapping = TextWrapping.Wrap
        });
        details.Children.Add(new TextBlock
        {
            Text = "剩余 " + (window.RemainingPercent is { } left ? ProviderQuotaText.Percent(left) : "—"),
            TextWrapping = TextWrapping.Wrap
        });
        details.Children.Add(new TextBlock
        {
            Text = FormatReset(window),
            FontSize = 12,
            Foreground = SecondaryBrush(),
            TextWrapping = TextWrapping.Wrap
        });
        if (!string.IsNullOrWhiteSpace(window.EstimateStatus))
        {
            details.Children.Add(new TextBlock
            {
                Text = window.EstimateStatus,
                FontSize = 12,
                Foreground = SecondaryBrush(),
                TextWrapping = TextWrapping.Wrap
            });
        }
        Grid.SetColumn(details, 1);
        body.Children.Add(details);
        content.Children.Add(body);

        return new Border
        {
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(0),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
            Child = content
        };
    }

    private string FormatReset(OAuthQuotaReferenceWindow window)
    {
        if (window.ResetsAtUtc is { } reset)
            return ProviderQuotaText.ResetCountdown(reset, _now);
        return string.IsNullOrWhiteSpace(window.ResetDescription)
            ? "重置时间 —"
            : "重置时间 " + window.ResetDescription.Trim();
    }
    private static Brush SecondaryBrush()
        => (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];


    private static string EstimateSuffix(LLMGateway.Core.OAuth.OAuthQuotaEstimateMetadata? metadata)
    {
        if (metadata is null) return string.Empty;
        var tags = new List<string>();
        if (metadata.Quality == LLMGateway.Core.OAuth.QuotaEstimateQuality.Conservative) tags.Add("保守");
        if (metadata.IsHistorical) tags.Add("历史");
        return tags.Count == 0 ? string.Empty : "·" + string.Join("·", tags);
    }

    private static string? BuildEstimateToolTip(OAuthQuotaReferenceWindow window)
    {
        var parts = new List<string>
        {
            "整周期 API 等效参考，不是官方订阅面值或扣额保证。"
        };
        if (!string.IsNullOrWhiteSpace(window.EstimateReference)) parts.Add(window.EstimateReference);
        if (window.EstimateMetadata is { } meta)
        {
            if (!string.IsNullOrWhiteSpace(meta.Confidence)) parts.Add($"置信度: {meta.Confidence}");
            parts.Add($"采样区间: {meta.ObservedFromUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} 至 {meta.ObservedToUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
            parts.Add($"额度变化: {meta.ObservedPercentDelta:N2}%");
            parts.Add(meta.KnownCostCny is { } knownCost
                ? $"已知 API 等效成本: ¥{knownCost:N4}"
                : "已知 API 等效成本: 无可用证据");
            parts.Add($"完整计价调用: {meta.FullyPricedAttemptCount}，部分计价: {meta.PartiallyPricedAttemptCount}，未计价: {meta.UnpricedAttemptCount}，未归属: {meta.UnattributedAttemptCount}");
            if (meta.Warnings.Count > 0) parts.Add($"提示: {string.Join(", ", meta.Warnings)}");
        }
        return string.Join(Environment.NewLine, parts);
    }
}
