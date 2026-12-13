using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private readonly Dictionary<string, double> _statisticsTabScrollOffsets = new(StringComparer.Ordinal);
    private ScrollViewer? _statisticsViewer;
    private bool _restoringStatisticsTabScroll;
    private int _statisticsTabSwitchVersion;
    private bool _isStatisticsTabTransitioning;

    private void StatisticsSection_SizeChanged(object sender, SizeChangedEventArgs e)
        => ApplyStatisticsViewportInsets();

    private void ApplyStatisticsViewportInsets()
    {
        if (StatisticsSection is not { } section || LogList is not { } list) return;
        var margin = MainContentMargin(ActualWidth >= WidePageMarginThreshold);
        var gutter = Math.Min(margin.Right, 20);
        section.Margin = new Thickness(margin.Left, 0, margin.Right, 0);
        list.Margin = new Thickness(0, 0, -gutter, 0);
        // ListView passes Padding to its scrolling ItemsPresenter, not to its viewport.
        list.Padding = new Thickness(0, margin.Top, gutter, margin.Bottom);
    }

    private void LogList_Loaded(object sender, RoutedEventArgs e)
    {
        if (_currentSectionTag == "usage")
            RestoreStatisticsTabScrollOffsetAsync(_statisticsSubview, _statisticsTabSwitchVersion);
    }

    private ScrollViewer? GetActiveStatisticsScrollViewer()
    {
        if (!UsageSectionState.IsLoaded || LogList is not { } list) return null;
        list.ApplyTemplate();
        if (FindVisualDescendantByName(list, "ScrollViewer") is not ScrollViewer viewer) return null;
        if (!ReferenceEquals(viewer, _statisticsViewer))
        {
            DetachStatisticsScrollViewers();
            _statisticsViewer = viewer;
            viewer.ViewChanged += ActiveStatisticsScrollViewer_ViewChanged;
        }
        return viewer;
    }

    private void DetachStatisticsScrollViewers()
    {
        if (_statisticsViewer is null) return;
        _statisticsViewer.ViewChanged -= ActiveStatisticsScrollViewer_ViewChanged;
        _statisticsViewer = null;
    }

    private void SaveCurrentStatisticsTabScrollOffset(string tabKey)
    {
        if (_statisticsViewer is not null)
            _statisticsTabScrollOffsets[StatisticsHeaderScrollRules.NormalizeTabKey(tabKey)] = _statisticsViewer.VerticalOffset;
    }

    private void RestoreStatisticsTabScrollOffsetAsync(string tabKey, int switchVersion)
    {
        if (_currentSectionTag != "usage" || switchVersion != _statisticsTabSwitchVersion)
        {
            return;
        }

        var normalizedTab = StatisticsHeaderScrollRules.NormalizeTabKey(tabKey);
        var savedOffset = _statisticsTabScrollOffsets.GetValueOrDefault(normalizedTab, 0.0);
        var viewer = GetActiveStatisticsScrollViewer();
        if (viewer is null)
        {
            return;
        }

        _restoringStatisticsTabScroll = true;
        try
        {
            viewer.UpdateLayout();
            var target = Math.Min(savedOffset, viewer.ScrollableHeight);
            viewer.ChangeView(null, target, null, disableAnimation: true);
        }
        finally
        {
            _restoringStatisticsTabScroll = false;
        }

        if (savedOffset > 0.5 && viewer.ScrollableHeight + 1.0 < savedOffset)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_currentSectionTag != "usage" ||
                    switchVersion != _statisticsTabSwitchVersion ||
                    StatisticsHeaderScrollRules.NormalizeTabKey(_statisticsSubview) != normalizedTab)
                {
                    return;
                }

                var currentViewer = GetActiveStatisticsScrollViewer();
                if (currentViewer is null)
                {
                    return;
                }

                _restoringStatisticsTabScroll = true;
                try
                {
                    currentViewer.UpdateLayout();
                    var target = Math.Min(savedOffset, currentViewer.ScrollableHeight);
                    currentViewer.ChangeView(null, target, null, disableAnimation: true);
                }
                finally
                {
                    _restoringStatisticsTabScroll = false;
                }
            });
        }
    }

    private void ActiveStatisticsScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_currentSectionTag != "usage" ||
            _restoringStatisticsTabScroll ||
            _isStatisticsTabTransitioning)
        {
            return;
        }

        if (sender is not ScrollViewer viewer || !ReferenceEquals(viewer, _statisticsViewer))
        {
            return;
        }

        _statisticsTabScrollOffsets[StatisticsHeaderScrollRules.NormalizeTabKey(_statisticsSubview)] = viewer.VerticalOffset;
    }
}
