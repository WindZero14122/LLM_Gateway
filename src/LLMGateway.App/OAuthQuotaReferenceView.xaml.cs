using System.Globalization;
using LLMGateway.Core.Quota;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.App;

public sealed partial class OAuthQuotaReferenceView : UserControl
{
    private sealed class RenderedWindowSlot
    {
        public RenderedWindowSlot(
            string windowKey,
            Border card,
            TextBlock titleText,
            TextBlock estimateText,
            QuotaRing ring,
            TextBlock usedText,
            TextBlock remainingText,
            TextBlock resetText,
            TextBlock estimateStatusText,
            OAuthQuotaReferenceWindow currentWindow)
        {
            WindowKey = windowKey;
            Card = card;
            TitleText = titleText;
            EstimateText = estimateText;
            Ring = ring;
            UsedText = usedText;
            RemainingText = remainingText;
            ResetText = resetText;
            EstimateStatusText = estimateStatusText;
            CurrentWindow = currentWindow;
        }

        public string WindowKey { get; }
        public Border Card { get; }
        public TextBlock TitleText { get; }
        public TextBlock EstimateText { get; }
        public QuotaRing Ring { get; }
        public TextBlock UsedText { get; }
        public TextBlock RemainingText { get; }
        public TextBlock ResetText { get; }
        public TextBlock EstimateStatusText { get; }
        public OAuthQuotaReferenceWindow CurrentWindow { get; set; }
    }

    private sealed class RenderedGroupSlot
    {
        public RenderedGroupSlot(
            string groupKey,
            StackPanel panel,
            TextBlock titleText,
            TextBlock descriptionText,
            List<RenderedWindowSlot> windows)
        {
            GroupKey = groupKey;
            Panel = panel;
            TitleText = titleText;
            DescriptionText = descriptionText;
            Windows = windows;
        }

        public string GroupKey { get; }
        public StackPanel Panel { get; }
        public TextBlock TitleText { get; }
        public TextBlock DescriptionText { get; }
        public List<RenderedWindowSlot> Windows { get; }
    }

    private readonly List<RenderedGroupSlot> _renderedGroups = [];
    private readonly OAuthQuotaRolloverTracker _rolloverTracker = new();
    private readonly OAuthQuotaFreshnessState _freshness = new();

    private OAuthQuotaReferencePresentation? _presentation;
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    private bool _paceUnavailable;
    private bool _showHeader = true;
    private bool _showGroupDescription = true;
    private bool _hasEntered;
    private Func<bool>? _animationsEnabledOverride;
    private Action<Border>? _applyCardAppearance;

    public bool ShowGroupDescription
    {
        get => _showGroupDescription;
        set
        {
            if (_showGroupDescription != value)
            {
                _showGroupDescription = value;
                UpdateGroupDescriptionsVisibility();
            }
        }
    }

    public OAuthQuotaReferenceView()
    {
        InitializeComponent();
        Loaded += (_, _) => ApplyThemeBrushesInPlace();
        ActualThemeChanged += (_, _) => ApplyThemeBrushesInPlace();
        Unloaded += (_, _) => StopAnimations();
    }

    // Keep the standalone quota view independent of window and backdrop services.
    // Only the current renderer is retained, never a list of older cards.
    internal void ApplyCardAppearance(Action<Border> apply)
    {
        _applyCardAppearance = apply;
        foreach (var group in _renderedGroups)
            foreach (var slot in group.Windows)
                apply(slot.Card);
    }

    internal void Apply(
        OAuthQuotaReferencePresentation presentation,
        DateTimeOffset now,
        bool showHeader = true,
        bool? showGroupDescription = null,
        bool isCached = false)
    {
        _presentation = presentation;
        _now = now;
        _paceUnavailable = isCached;
        _showHeader = showHeader;
        if (showGroupDescription is { } showDescription)
        {
            _showGroupDescription = showDescription;
        }

        if (!_hasEntered)
        {
            _freshness.OnEntered(now);
            _hasEntered = true;
        }

        if (presentation.FetchedAtUtc is null)
        {
            _freshness.ClearSnapshot();
        }
        else if (isCached)
        {
            _freshness.RecordCachedSnapshot(presentation.FetchedAtUtc);
        }
        else
        {
            _freshness.RecordLiveSnapshot(presentation.FetchedAtUtc);
        }

        Render(presentation, isCached);
    }

    internal void UpdateCountdowns(DateTimeOffset now)
    {
        _now = now;
        foreach (var group in _renderedGroups)
        {
            foreach (var slot in group.Windows)
            {
                slot.ResetText.Text = FormatReset(slot.CurrentWindow);
                UpdateQuotaSideText(slot);
            }
        }
    }

    internal void ShowRefreshWarning(DateTimeOffset attemptedAt)
    {
        _now = attemptedAt;
        _freshness.RecordWarning(OAuthQuotaWarning.RefreshFailed);
        _paceUnavailable = true;
        foreach (var group in _renderedGroups)
            foreach (var slot in group.Windows)
                UpdateQuotaSideText(slot);
        RenderHeader();
    }

    internal void UpdateStatusOnly(string? status)
    {
        if (_presentation is not null)
        {
            _presentation = _presentation with { Status = status };
        }

        StatusText.Text = status ?? string.Empty;
        StatusText.Visibility = string.IsNullOrWhiteSpace(StatusText.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    internal void NotifyPageEntered(DateTimeOffset now)
    {
        _now = now;
        _hasEntered = true;
        _freshness.OnEntered(now);
        RenderHeader();
    }

    internal void NotifyPageLeft(DateTimeOffset now)
    {
        _freshness.OnLeft(now);
        StopAnimations();
    }

    internal void ResetTracking()
    {
        _rolloverTracker.Reset();
        _freshness.Reset();
        _hasEntered = false;
        StopAnimations();
    }

    internal void SetAnimationsEnabledOverride(Func<bool>? provider)
    {
        _animationsEnabledOverride = provider;
        foreach (var group in _renderedGroups)
        {
            foreach (var slot in group.Windows)
            {
                slot.Ring.AnimationsEnabledOverride = provider;
            }
        }
    }

    private void StopAnimations()
    {
        foreach (var group in _renderedGroups)
        {
            foreach (var slot in group.Windows)
            {
                slot.Ring.StopAnimation();
            }
        }
    }

    private void Render(OAuthQuotaReferencePresentation presentation, bool isCached)
    {
        RenderHeader();

        var expectedLayout = BuildExpectedLayout(presentation.Groups);
        if (!MatchesRenderedLayout(expectedLayout))
        {
            RebuildLayout(expectedLayout);
        }

        for (var groupIndex = 0; groupIndex < presentation.Groups.Count; groupIndex++)
        {
            var group = presentation.Groups[groupIndex];
            var groupSlot = _renderedGroups[groupIndex];

            groupSlot.TitleText.Text = group.DisplayName;
            groupSlot.TitleText.Visibility = string.IsNullOrWhiteSpace(group.DisplayName)
                ? Visibility.Collapsed
                : Visibility.Visible;

            var showDesc = _showGroupDescription && !string.IsNullOrWhiteSpace(group.Description);
            groupSlot.DescriptionText.Text = showDesc ? group.Description! : string.Empty;
            groupSlot.DescriptionText.Visibility = showDesc ? Visibility.Visible : Visibility.Collapsed;

            for (var windowIndex = 0; windowIndex < group.Windows.Count; windowIndex++)
            {
                var window = group.Windows[windowIndex];
                var slot = groupSlot.Windows[windowIndex];
                UpdateWindowSlot(slot, window, presentation.FetchedAtUtc, isCached);
            }
        }

        AccountInfoText.Text = presentation.AccountInfo ?? string.Empty;
        AccountInfoText.Visibility = string.IsNullOrWhiteSpace(AccountInfoText.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
        StatusText.Text = presentation.Status ?? string.Empty;
        StatusText.Visibility = string.IsNullOrWhiteSpace(StatusText.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void RenderHeader()
    {
        HeaderText.Visibility = _showHeader ? Visibility.Visible : Visibility.Collapsed;
        if (_presentation is not { } presentation)
        {
            HeaderText.Text = string.Empty;
            ToolTipService.SetToolTip(HeaderText, null);
            return;
        }

        if (_showHeader)
        {
            var suffix = _freshness.FormatHeaderSuffix(_now);
            HeaderText.Text = string.IsNullOrEmpty(suffix)
                ? presentation.Title
                : presentation.Title + " " + suffix;
            var tooltip = _freshness.FormatHeaderTooltip();
            ToolTipService.SetToolTip(HeaderText, tooltip is null ? null : presentation.Title + " " + tooltip);
        }
        else
        {
            HeaderText.Text = presentation.Title;
            ToolTipService.SetToolTip(HeaderText, null);
        }
    }

    private void UpdateGroupDescriptionsVisibility()
    {
        if (_presentation is not { } presentation)
        {
            return;
        }

        for (var i = 0; i < _renderedGroups.Count && i < presentation.Groups.Count; i++)
        {
            var group = presentation.Groups[i];
            var slot = _renderedGroups[i];
            var showDesc = _showGroupDescription && !string.IsNullOrWhiteSpace(group.Description);
            slot.DescriptionText.Text = showDesc ? group.Description! : string.Empty;
            slot.DescriptionText.Visibility = showDesc ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ApplyThemeBrushesInPlace()
    {
        var cardBrush = CardSecondaryBrush();
        var secondaryBrush = SecondaryBrush();

        foreach (var group in _renderedGroups)
        {
            group.DescriptionText.Foreground = secondaryBrush;
            foreach (var slot in group.Windows)
            {
                slot.Card.Background = cardBrush;
                _applyCardAppearance?.Invoke(slot.Card);
                slot.ResetText.Foreground = secondaryBrush;
                slot.EstimateStatusText.Foreground = secondaryBrush;
            }
        }
    }

    private sealed record ExpectedWindowLayout(string WindowKey);

    private sealed record ExpectedGroupLayout(
        string GroupKey,
        IReadOnlyList<ExpectedWindowLayout> Windows);

    private static List<ExpectedGroupLayout> BuildExpectedLayout(IReadOnlyList<OAuthQuotaReferenceGroup> groups)
    {
        var result = new List<ExpectedGroupLayout>(groups.Count);
        var groupOccurrences = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var group in groups)
        {
            var baseGroupKey = !string.IsNullOrWhiteSpace(group.Key)
                ? group.Key!
                : !string.IsNullOrWhiteSpace(group.DisplayName)
                    ? group.DisplayName
                    : "_default";
            groupOccurrences.TryGetValue(baseGroupKey, out var groupCount);
            groupOccurrences[baseGroupKey] = groupCount + 1;
            var groupKey = groupCount == 0 ? baseGroupKey : $"{baseGroupKey}#{groupCount}";

            var windowOccurrences = new Dictionary<string, int>(StringComparer.Ordinal);
            var windowLayouts = new List<ExpectedWindowLayout>(group.Windows.Count);
            foreach (var window in group.Windows)
            {
                var baseWindowKey = !string.IsNullOrWhiteSpace(window.Key)
                    ? window.Key!
                    : window.DisplayName;
                windowOccurrences.TryGetValue(baseWindowKey, out var winCount);
                windowOccurrences[baseWindowKey] = winCount + 1;
                var uniqueWinKey = winCount == 0 ? baseWindowKey : $"{baseWindowKey}#{winCount}";
                windowLayouts.Add(new ExpectedWindowLayout($"{groupKey}::{uniqueWinKey}"));
            }

            result.Add(new ExpectedGroupLayout(groupKey, windowLayouts));
        }

        return result;
    }

    private bool MatchesRenderedLayout(IReadOnlyList<ExpectedGroupLayout> expected)
    {
        if (_renderedGroups.Count != expected.Count)
        {
            return false;
        }

        for (var i = 0; i < expected.Count; i++)
        {
            if (!string.Equals(_renderedGroups[i].GroupKey, expected[i].GroupKey, StringComparison.Ordinal))
            {
                return false;
            }

            if (_renderedGroups[i].Windows.Count != expected[i].Windows.Count)
            {
                return false;
            }

            for (var j = 0; j < expected[i].Windows.Count; j++)
            {
                if (!string.Equals(_renderedGroups[i].Windows[j].WindowKey, expected[i].Windows[j].WindowKey, StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private void RebuildLayout(IReadOnlyList<ExpectedGroupLayout> expected)
    {
        StopAnimations();
        GroupsPanel.Children.Clear();
        _renderedGroups.Clear();

        var placeholderWindow = new OAuthQuotaReferenceWindow(
            string.Empty, null, null, null, null, null, QuotaRingState.Unknown);

        foreach (var groupLayout in expected)
        {
            var groupPanel = new StackPanel { Spacing = 8 };
            var titleText = new TextBlock
            {
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed
            };
            var descriptionText = new TextBlock
            {
                FontSize = 12,
                Foreground = SecondaryBrush(),
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed
            };
            groupPanel.Children.Add(titleText);
            groupPanel.Children.Add(descriptionText);

            var windowSlots = new List<RenderedWindowSlot>(groupLayout.Windows.Count);
            foreach (var windowLayout in groupLayout.Windows)
            {
                var slot = CreateWindowSlot(windowLayout.WindowKey, placeholderWindow);
                windowSlots.Add(slot);
                groupPanel.Children.Add(slot.Card);
            }

            _renderedGroups.Add(new RenderedGroupSlot(
                groupLayout.GroupKey,
                groupPanel,
                titleText,
                descriptionText,
                windowSlots));
            GroupsPanel.Children.Add(groupPanel);
        }
    }

    private RenderedWindowSlot CreateWindowSlot(string windowKey, OAuthQuotaReferenceWindow initialWindow)
    {
        var content = new StackPanel { Spacing = 8 };
        var heading = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(),
                new ColumnDefinition { Width = GridLength.Auto }
            },
            ColumnSpacing = 6
        };

        var titleText = new TextBlock
        {
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        heading.Children.Add(titleText);

        var estimateText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        Grid.SetColumn(estimateText, 1);
        heading.Children.Add(estimateText);
        content.Children.Add(heading);

        var body = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = GridLength.Auto },
                new ColumnDefinition()
            },
            ColumnSpacing = 16
        };
        var ring = new QuotaRing
        {
            Width = 76,
            Height = 76,
            AnimationsEnabledOverride = _animationsEnabledOverride
        };
        body.Children.Add(ring);

        var details = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center
        };
        var usedText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var remainingText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var resetText = new TextBlock
        {
            FontSize = 12,
            Foreground = SecondaryBrush(),
            TextWrapping = TextWrapping.Wrap
        };
        var estimateStatusText = new TextBlock
        {
            FontSize = 12,
            Foreground = SecondaryBrush(),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        details.Children.Add(usedText);
        details.Children.Add(remainingText);
        details.Children.Add(resetText);
        details.Children.Add(estimateStatusText);
        Grid.SetColumn(details, 1);
        body.Children.Add(details);
        content.Children.Add(body);

        var card = new Border
        {
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(0),
            Background = CardSecondaryBrush(),
            Child = content
        };

        _applyCardAppearance?.Invoke(card);
        return new RenderedWindowSlot(
            windowKey,
            card,
            titleText,
            estimateText,
            ring,
            usedText,
            remainingText,
            resetText,
            estimateStatusText,
            initialWindow);
    }

    private void UpdateWindowSlot(
        RenderedWindowSlot slot,
        OAuthQuotaReferenceWindow window,
        DateTimeOffset? fetchedAtUtc,
        bool isCached)
    {
        slot.CurrentWindow = window;
        slot.TitleText.Text = window.DisplayName;

        if (window.EstimateValue is { } estimate)
        {
            var suffix = EstimateSuffix(window.EstimateMetadata);
            slot.EstimateText.Text = $"(≈¥{estimate.ToString("N2", CultureInfo.CurrentCulture)}{suffix})";
            slot.EstimateText.Visibility = Visibility.Visible;
            var tooltip = BuildEstimateToolTip(window);
            ToolTipService.SetToolTip(slot.EstimateText, string.IsNullOrWhiteSpace(tooltip) ? null : tooltip);
        }
        else
        {
            slot.EstimateText.Text = string.Empty;
            slot.EstimateText.Visibility = Visibility.Collapsed;
            ToolTipService.SetToolTip(slot.EstimateText, null);
        }

        var shouldCharge = _rolloverTracker.TryConsumeConfirmedRollover(
            slot.WindowKey,
            window.RemainingSweepFraction,
            window.ResetsAtUtc,
            fetchedAtUtc,
            isCached,
            out var fromFraction);

        slot.Ring.Update(
            window.RemainingSweepFraction ?? 0d,
            window.RingState,
            window.RemainingPercent is { } remaining ? ProviderQuotaText.Percent(remaining) : "—",
            continuousColor: true,
            animateCharge: shouldCharge,
            chargeFromFraction: shouldCharge ? fromFraction : null);

        slot.UsedText.Text = "已用 " + (window.UsedPercent is { } used ? ProviderQuotaText.Percent(used) : "—");
        UpdateQuotaSideText(slot);
        slot.ResetText.Text = FormatReset(window);

        if (!string.IsNullOrWhiteSpace(window.EstimateStatus))
        {
            slot.EstimateStatusText.Text = window.EstimateStatus;
            slot.EstimateStatusText.Visibility = Visibility.Visible;
        }
        else
        {
            slot.EstimateStatusText.Text = string.Empty;
            slot.EstimateStatusText.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateQuotaSideText(RenderedWindowSlot slot)
    {
        var window = slot.CurrentWindow;
        if (!window.ShowsPace)
        {
            slot.RemainingText.Text = "剩余 " + (window.RemainingPercent is { } left ? ProviderQuotaText.Percent(left) : "—");
            return;
        }

        slot.RemainingText.Text = OAuthQuotaReferencePresentation.FormatCodexPace(
            window.Pace, _presentation?.FetchedAtUtc, window.ResetsAtUtc, _now, _paceUnavailable);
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

    private static Brush CardSecondaryBrush()
        => (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"];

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
            "按 API 价格估算的整周期等效额度，仅供参考。"
        };
        if (!string.IsNullOrWhiteSpace(window.EstimateReference)) parts.Add(window.EstimateReference);
        if (window.EstimateMetadata is { } meta)
        {
            if (!string.IsNullOrWhiteSpace(meta.Confidence)) parts.Add($"置信度: {meta.Confidence}");
            parts.Add($"统计时段: {meta.ObservedFromUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} 至 {meta.ObservedToUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
            parts.Add($"额度变化: {meta.ObservedPercentDelta:N2}%");
            parts.Add(meta.KnownCostCny is { } knownCost
                ? $"已知 API 等效成本: ¥{knownCost:N4}"
                : "已知 API 等效成本: 暂无数据");
            parts.Add($"完整计价调用: {meta.FullyPricedAttemptCount}，部分计价: {meta.PartiallyPricedAttemptCount}，未计价: {meta.UnpricedAttemptCount}，未归属: {meta.UnattributedAttemptCount}");
            if (meta.Warnings.Count > 0) parts.Add($"提示: {string.Join(", ", meta.Warnings)}");
        }
        return string.Join(Environment.NewLine, parts);
    }
}
