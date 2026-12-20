using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class InspirationWindow
{
    private DispatcherQueueTimer? _agentProgressTimer;
    private SidebarAgentProgressView? _lastAgentProgressView;
    private bool _agentProgressHostVisible;
    private bool _agentProgressRefreshing;
    private bool _agentProgressRefreshAgain;

    private void InitializeAgentProgress()
    {
        _agentProgressTimer = DispatcherQueue.CreateTimer();
        _agentProgressTimer.Interval = TimeSpan.FromSeconds(2);
        _agentProgressTimer.IsRepeating = true;
        _agentProgressTimer.Tick += AgentProgressTimer_Tick;
    }

    private void UpdateAgentProgressHost(bool visible)
    {
        _agentProgressHostVisible = visible;
        UpdateAgentProgressPolling();
    }

    private void UpdateAgentProgressPolling()
    {
        if (_agentProgressTimer is not { } timer) return;
        if (_agentProgressHostVisible && !_hiddenSidebarTabs.Contains(SidebarTab.Tasks))
        {
            if (!timer.IsRunning)
            {
                RefreshAgentProgress();
                timer.Start();
            }
            return;
        }

        timer.Stop();
        _lastAgentProgressView = null;
        AgentProgressTaskList.Children.Clear();
        AgentProgressBadge.Text = "";
        AgentProgressBadge.Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(AgentProgressTabButton, "\u4efb\u52a1");
    }

    private void CloseAgentProgress()
    {
        UpdateAgentProgressHost(false);
        if (_agentProgressTimer is not { } timer) return;
        timer.Tick -= AgentProgressTimer_Tick;
        _agentProgressTimer = null;
    }

    private void AgentProgressTimer_Tick(DispatcherQueueTimer sender, object args) => RefreshAgentProgress();

    private void UpdateAgentProgressPage(bool selected)
    {
        AgentProgressScroll.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        if (!selected)
        {
            AgentProgressTaskList.Children.Clear();
            return;
        }

        if (_agentProgressHostVisible)
            RefreshAgentProgress(forcePage: true);
    }

    private async void RefreshAgentProgress(bool forcePage = false)
    {
        if (_windowClosed || !_agentProgressHostVisible || _hiddenSidebarTabs.Contains(SidebarTab.Tasks)) return;
        if (_agentProgressRefreshing)
        {
            _agentProgressRefreshAgain |= forcePage;
            return;
        }

        _agentProgressRefreshing = true;
        try
        {
            var app = Application.Current as App;
            var snapshot = app?.AgentProgressBoard.Snapshot();
            var catalog = app is not null && snapshot is { Enabled: true } &&
                snapshot.Items.Any(item => item.RequestedModelId is not null)
                ? await app.AgentProgressOAuthCatalog.VerifyAsync(app.ReadAgentProgressOAuthGenerationAsync)
                : null;
            if (_windowClosed || !_agentProgressHostVisible || _hiddenSidebarTabs.Contains(SidebarTab.Tasks)) return;
            if (catalog is not null && app?.AgentProgressOAuthCatalog.IsCurrent(catalog) != true) catalog = null;
            RenderAgentProgress(SidebarAgentProgressPresentation.Project(app?.AgentProgressBoard.Snapshot(), catalog), forcePage);
        }
        finally
        {
            _agentProgressRefreshing = false;
            if (_agentProgressRefreshAgain)
            {
                _agentProgressRefreshAgain = false;
                RefreshAgentProgress(forcePage: true);
            }
        }
    }

    private void RenderAgentProgress(SidebarAgentProgressView view, bool forcePage)
    {
        var previous = _lastAgentProgressView;
        var changed = previous is null || previous.Count != view.Count || previous.Hint != view.Hint ||
            previous.LastUpdate != view.LastUpdate || !previous.Rows.SequenceEqual(view.Rows);
        if (changed)
        {
            AgentProgressBadge.Text = view.Count;
            AgentProgressBadge.Visibility = view.Count.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            AutomationProperties.SetName(AgentProgressTabButton, view.Count.Length == 0
                ? "\u4efb\u52a1" : "\u4efb\u52a1\uff0c\u672a\u7ed3\u675f " + view.Count + " \u9879");
            _lastAgentProgressView = view;
        }

        if (_selectedTab != SidebarTab.Tasks || (!forcePage && !changed))
            return;

        AgentProgressHint.Text = view.Hint;
        AgentProgressHint.Visibility = view.Hint.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        AgentProgressLastUpdate.Text = view.LastUpdate;
        AgentProgressLastUpdate.Visibility = view.LastUpdate.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        AgentProgressTaskList.Children.Clear();
        foreach (var row in view.Rows)
        {
            var panel = new StackPanel { Spacing = 4 };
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
                Style = (Style)Application.Current.Resources["SidebarAgentProgressTaskCardStyle"],
                Margin = new Thickness(row.Depth * 12, 0, 0, 0),
                Child = panel,
            };

            card.Loaded += AgentProgressCard_Loaded;
            card.ActualThemeChanged += AgentProgressCard_ActualThemeChanged;
            card.Unloaded += AgentProgressCard_Unloaded;
            AgentProgressTaskList.Children.Add(card);
        }
    }

    private void ApplyAgentProgressCardMaterials(MainWindowBackgroundRenderState state)
    {
        foreach (var card in AgentProgressTaskList.Children.OfType<Border>())
            ApplyAgentProgressCardMaterial(card, state);
    }

    private void ApplyAgentProgressCardMaterial(Border card, MainWindowBackgroundRenderState state)
    {
        if (!_windowClosed && card.IsLoaded)
            MaterialSurface.Apply(card, state, floating: false, liquidGlassOnly: true);
    }

    private void AgentProgressCard_Loaded(object sender, RoutedEventArgs args) =>
        ApplyAgentProgressCardMaterial((Border)sender, BackgroundSurface.CurrentRenderState);

    private void AgentProgressCard_ActualThemeChanged(FrameworkElement sender, object args) =>
        ApplyAgentProgressCardMaterial((Border)sender, BackgroundSurface.CurrentRenderState);

    private static void AgentProgressCard_Unloaded(object sender, RoutedEventArgs args) =>
        MaterialSurface.Restore((Border)sender);
}
