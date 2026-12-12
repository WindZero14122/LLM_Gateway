using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private readonly Dictionary<string, double> _statisticsTabScrollOffsets = new(StringComparer.Ordinal);
    private ScrollViewer? _attachedStatisticsUsageScrollViewer;
    private ScrollViewer? _attachedLogListScrollViewer;
    private bool _isStatisticsTitleCollapsed;
    private double _statisticsTitleExpandedHeight = 48.0;
    private bool _isApplyingStatisticsTitleState;
    private bool _restoringStatisticsTabScroll;
    private int _statisticsTabSwitchVersion;
    private bool _isStatisticsTabTransitioning;

    private void StatisticsUsageScrollViewer_Loaded(object sender, RoutedEventArgs e)
    {
        AttachStatisticsUsageScrollViewer();
        if (_currentSectionTag == "usage" && !IsRequestLogsVisible)
        {
            SyncStatisticsHeaderStateFromActiveScrollHost();
        }
    }

    private void LogList_Loaded(object sender, RoutedEventArgs e)
    {
        AttachLogListScrollViewer();
        if (_currentSectionTag == "usage" && IsRequestLogsVisible)
        {
            var version = _statisticsTabSwitchVersion;
            RestoreStatisticsTabScrollOffsetAsync(RequestLogsSubview, version);
        }
    }

    private void AttachStatisticsUsageScrollViewer()
    {
        if (!UsageSectionState.IsLoaded || StatisticsUsageScrollViewer is not { } viewer)
        {
            return;
        }

        if (ReferenceEquals(_attachedStatisticsUsageScrollViewer, viewer))
        {
            return;
        }

        if (_attachedStatisticsUsageScrollViewer is not null)
        {
            _attachedStatisticsUsageScrollViewer.ViewChanged -= ActiveStatisticsScrollViewer_ViewChanged;
        }

        _attachedStatisticsUsageScrollViewer = viewer;
        viewer.ViewChanged += ActiveStatisticsScrollViewer_ViewChanged;
    }

    private void AttachLogListScrollViewer()
    {
        if (!LogsSectionState.IsLoaded || LogList is null)
        {
            return;
        }

        LogList.ApplyTemplate();
        var viewer = FindDescendantScrollViewer(LogList);
        if (viewer is null || ReferenceEquals(_attachedLogListScrollViewer, viewer))
        {
            return;
        }

        if (_attachedLogListScrollViewer is not null)
        {
            _attachedLogListScrollViewer.ViewChanged -= ActiveStatisticsScrollViewer_ViewChanged;
        }

        _attachedLogListScrollViewer = viewer;
        viewer.ViewChanged += ActiveStatisticsScrollViewer_ViewChanged;
    }

    private void DetachStatisticsScrollViewers()
    {
        if (_attachedStatisticsUsageScrollViewer is not null)
        {
            _attachedStatisticsUsageScrollViewer.ViewChanged -= ActiveStatisticsScrollViewer_ViewChanged;
            _attachedStatisticsUsageScrollViewer = null;
        }

        if (_attachedLogListScrollViewer is not null)
        {
            _attachedLogListScrollViewer.ViewChanged -= ActiveStatisticsScrollViewer_ViewChanged;
            _attachedLogListScrollViewer = null;
        }
    }

    private static ScrollViewer? FindDescendantScrollViewer(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer viewer)
            {
                return viewer;
            }

            var nested = FindDescendantScrollViewer(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private ScrollViewer? GetActiveStatisticsScrollViewer()
    {
        if (!UsageSectionState.IsLoaded)
        {
            return null;
        }

        if (IsRequestLogsVisible)
        {
            AttachLogListScrollViewer();
            return _attachedLogListScrollViewer;
        }

        AttachStatisticsUsageScrollViewer();
        return _attachedStatisticsUsageScrollViewer;
    }

    private void SaveCurrentStatisticsTabScrollOffset(string tabKey)
    {
        var normalizedTab = StatisticsHeaderScrollRules.NormalizeTabKey(tabKey);
        var viewer = normalizedTab == RequestLogsSubview
            ? _attachedLogListScrollViewer
            : _attachedStatisticsUsageScrollViewer;
        if (viewer is not null)
        {
            _statisticsTabScrollOffsets[normalizedTab] = viewer.VerticalOffset;
        }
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
            ApplyStatisticsTitleCollapsedState(false);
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

        SyncStatisticsHeaderStateFromActiveScrollHost();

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

                SyncStatisticsHeaderStateFromActiveScrollHost();
            });
        }
    }

    private void ActiveStatisticsScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_currentSectionTag != "usage" ||
            _isApplyingStatisticsTitleState ||
            _restoringStatisticsTabScroll ||
            _isStatisticsTabTransitioning)
        {
            return;
        }

        var activeViewer = GetActiveStatisticsScrollViewer();
        if (sender is not ScrollViewer viewer || !ReferenceEquals(viewer, activeViewer))
        {
            return;
        }

        _statisticsTabScrollOffsets[StatisticsHeaderScrollRules.NormalizeTabKey(_statisticsSubview)] = viewer.VerticalOffset;
        UpdateStatisticsHeaderFromScrollViewer(viewer);
    }

    private void SyncStatisticsHeaderStateFromActiveScrollHost()
    {
        if (_currentSectionTag != "usage")
        {
            return;
        }

        var viewer = GetActiveStatisticsScrollViewer();
        if (viewer is null)
        {
            ApplyStatisticsTitleCollapsedState(false);
            return;
        }

        UpdateStatisticsHeaderFromScrollViewer(viewer);
    }

    private void UpdateStatisticsHeaderFromScrollViewer(ScrollViewer viewer)
    {
        if (StatisticsTitleHost is { Visibility: Visibility.Visible, ActualHeight: > 0 } titleHost)
        {
            _statisticsTitleExpandedHeight = titleHost.ActualHeight + titleHost.Margin.Bottom;
        }

        var nextCollapsed = StatisticsHeaderScrollRules.ComputeNextCollapsed(
            _isStatisticsTitleCollapsed,
            viewer.VerticalOffset,
            viewer.ScrollableHeight,
            _statisticsTitleExpandedHeight);

        ApplyStatisticsTitleCollapsedState(nextCollapsed);
    }

    private void ApplyStatisticsTitleCollapsedState(bool collapsed)
    {
        if (!UsageSectionState.IsLoaded || StatisticsTitleHost is not { } titleHost)
        {
            return;
        }

        if (collapsed == _isStatisticsTitleCollapsed &&
            titleHost.Visibility == (collapsed ? Visibility.Collapsed : Visibility.Visible))
        {
            return;
        }

        _isApplyingStatisticsTitleState = true;
        try
        {
            _isStatisticsTitleCollapsed = collapsed;
            titleHost.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        }
        finally
        {
            _isApplyingStatisticsTitleState = false;
        }
    }
}
