using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class InspirationWindow
{
    private DispatcherQueueTimer? _agentProgressTimer;
    private SidebarAgentProgressView? _lastAgentProgressView;
    private bool _agentProgressPanelOpen;

    private void InitializeAgentProgress()
    {
        _agentProgressTimer = DispatcherQueue.CreateTimer();
        _agentProgressTimer.Interval = TimeSpan.FromSeconds(2);
        _agentProgressTimer.IsRepeating = true;
        _agentProgressTimer.Tick += AgentProgressTimer_Tick;
        AgentProgressFlyout.Opening += AgentProgressFlyout_Opening;
        AgentProgressFlyout.Closed += AgentProgressFlyout_Closed;
        WindowRoot.SizeChanged += AgentProgressHost_SizeChanged;
    }

    private void UpdateAgentProgressHost(bool visible)
    {
        if (_agentProgressTimer is not { } timer) return;
        if (visible)
        {
            if (!timer.IsRunning)
            {
                RefreshAgentProgress();
                timer.Start();
            }
            return;
        }

        timer.Stop();
        _agentProgressPanelOpen = false;
        AgentProgressFlyout.Hide();
        _lastAgentProgressView = null;
        AgentProgressTaskList.Children.Clear();
        AgentProgressBadge.Text = "";
        AgentProgressBadge.Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(AgentProgressButton, "\u4efb\u52a1");
    }

    private void CloseAgentProgress()
    {
        UpdateAgentProgressHost(false);
        if (_agentProgressTimer is not { } timer) return;
        timer.Tick -= AgentProgressTimer_Tick;
        _agentProgressTimer = null;
        AgentProgressFlyout.Opening -= AgentProgressFlyout_Opening;
        AgentProgressFlyout.Closed -= AgentProgressFlyout_Closed;
        WindowRoot.SizeChanged -= AgentProgressHost_SizeChanged;
    }

    private void AgentProgressTimer_Tick(DispatcherQueueTimer sender, object args) => RefreshAgentProgress();

    private void AgentProgressFlyout_Opening(object? sender, object args)
    {
        HideProjectPickerImmediate();
        BrowserPageContent.ClearHoverState();
        FilesPageContent.ClearHoverState();
        _agentProgressPanelOpen = true;
        ResizeAgentProgressPanel();
        MaterialSurface.Apply(AgentProgressPanel, BackgroundSurface.CurrentRenderState);
        RefreshAgentProgress(forcePanel: true);
    }

    private void AgentProgressHost_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_agentProgressPanelOpen) ResizeAgentProgressPanel();
    }

    private void ResizeAgentProgressPanel()
    {
        AgentProgressPanel.Width = SidebarAgentProgressPresentation.PanelWidth(WindowRoot.ActualWidth);
        AgentProgressScroll.MaxHeight = Math.Clamp(ContentHost.ActualHeight - 104, 72, 330);
    }

    private void AgentProgressFlyout_Closed(object? sender, object args)
    {
        _agentProgressPanelOpen = false;
        AgentProgressTaskList.Children.Clear();
    }

    private void RefreshAgentProgress(bool forcePanel = false)
    {
        if (_windowClosed) return;
        var snapshot = (Application.Current as App)?.AgentProgressBoard.Snapshot();
        var view = SidebarAgentProgressPresentation.Project(snapshot);
        var previous = _lastAgentProgressView;
        var changed = previous is null || previous.Count != view.Count || previous.Hint != view.Hint ||
            previous.LastUpdate != view.LastUpdate || !previous.Rows.SequenceEqual(view.Rows);
        if (changed)
        {
            AgentProgressBadge.Text = view.Count;
            AgentProgressBadge.Visibility = view.Count.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            AutomationProperties.SetName(AgentProgressButton, view.Count.Length == 0
                ? "\u4efb\u52a1" : "\u4efb\u52a1\uff0c\u672a\u7ed3\u675f " + view.Count + " \u9879");
            _lastAgentProgressView = view;
        }

        if (!_agentProgressPanelOpen || (!forcePanel && !changed))
            return;

        AgentProgressHint.Text = view.Hint;
        AgentProgressHint.Visibility = view.Hint.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        AgentProgressLastUpdate.Text = view.LastUpdate;
        AgentProgressLastUpdate.Visibility = view.LastUpdate.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        AgentProgressTaskList.Children.Clear();
        foreach (var row in view.Rows)
        {
            var panel = new StackPanel { Spacing = 4, Margin = new Thickness(row.Depth * 12, 0, 0, 0) };
            panel.Children.Add(new TextBlock { Text = row.Title, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock
            {
                Text = row.Role + " \u00b7 " + row.Status + " \u00b7 " + row.Timestamp,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.82,
            });
            var detail = new TextBlock
            {
                Text = row.Request,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
            };
            detail.Opacity = 0.78;
            panel.Children.Add(detail);
            var card = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(9, 7, 9, 7),
                Child = panel,
            };

            AgentProgressTaskList.Children.Add(card);
        }
    }
}
