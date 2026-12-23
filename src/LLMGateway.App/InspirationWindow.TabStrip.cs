using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace LLMGateway.App;

public sealed partial class InspirationWindow
{
    private HashSet<SidebarTab> _hiddenSidebarTabs = [];
    private bool _userChangedSidebarTabs;

    internal async Task ReloadPortablePreferencesAsync()
    {
        await _initializationTask;
        if (_windowClosed || _settingsRepository is null) return;
        await _tabOrderPersistenceLock.WaitAsync();
        try
        {
            var values = await _settingsRepository.GetAppSettingsAsync([SidebarTabStripLogic.OrderSettingKey, SidebarTabStripLogic.HiddenSettingKey]);
            if (_windowClosed) return;
            ApplyTabOrder(SidebarTabStripLogic.ParseOrder(values[SidebarTabStripLogic.OrderSettingKey]), persist: false);
            ApplySidebarTabVisibility(values[SidebarTabStripLogic.HiddenSettingKey], fromSettings: true);
        }
        finally { _tabOrderPersistenceLock.Release(); }
        await RestoreQuotaVisibilityAsync();
    }

    internal void ApplySidebarTabVisibility(string? value, bool fromSettings)
    {
        if (_windowClosed) return;
        _userChangedSidebarTabs |= fromSettings;
        CancelTabDrag();
        _hiddenSidebarTabs = SidebarTabStripLogic.ParseHidden(value);
        foreach (var tab in _tabOrder)
            GetTabButton(tab).Visibility = _hiddenSidebarTabs.Contains(tab) ? Visibility.Collapsed : Visibility.Visible;
        var next = SidebarTabStripLogic.ResolveVisibleTab(_tabOrder, _hiddenSidebarTabs, _selectedTab);
        if (next != _selectedTab) SelectTab(next);
        else SyncTabCheckedStates();
        UpdateAgentProgressPolling();
    }

    private SidebarTab[] _tabOrder = [.. SidebarTabStripLogic.DefaultOrder];
    private readonly SidebarTabDragStateMachine _tabDragState = new();
    private readonly SemaphoreSlim _tabOrderPersistenceLock = new(1, 1);
    private readonly Dictionary<ToggleButton, PointerEventHandler> _tabPressHandlers = new();
    private DispatcherQueueTimer? _tabHoldTimer;
    private DispatcherQueueTimer? _tabDragScrollTimer;
    private PointerEventHandler? _tabPointerMovedHandler;
    private PointerEventHandler? _tabPointerReleasedHandler;
    private PointerEventHandler? _tabPointerCanceledHandler;
    private PointerEventHandler? _tabPointerCaptureLostHandler;
    private KeyEventHandler? _tabKeyDownHandler;
    private Popup? _tabDragPreviewPopup;
    private Pointer? _activeTabDragPointer;
    private long _tabOrderPersistenceRevision;
    private long _lastPersistedTabOrderRevision;
    private bool _userReorderedTabs;
    private bool _releasingTabDragCapture;
    private double _lastTabDragViewportX;
    private Point _lastTabDragRootPoint;

    private void InitializeTabStrip()
    {
        _tabHoldTimer = DispatcherQueue.CreateTimer();
        _tabHoldTimer.Interval = TimeSpan.FromMilliseconds(SidebarTabStripLogic.LongPressHoldMilliseconds);
        _tabHoldTimer.IsRepeating = false;
        _tabHoldTimer.Tick += (_, _) => UiAsyncEventGuard.RunSafe(OnTabHoldTimerTick, "InspirationWindow.TabHoldTimer");

        _tabDragScrollTimer = DispatcherQueue.CreateTimer();
        _tabDragScrollTimer.Interval = TimeSpan.FromMilliseconds(50);
        _tabDragScrollTimer.IsRepeating = true;
        _tabDragScrollTimer.Tick += (_, _) => UiAsyncEventGuard.RunSafe(OnTabDragScrollTick, "InspirationWindow.TabDragScrollTimer");

        foreach (var tab in SidebarTabStripLogic.DefaultOrder)
        {
            var button = GetTabButton(tab);
            PointerEventHandler pressedHandler = (_, args) => OnTabButtonPointerPressed(tab, button, args);
            _tabPressHandlers[button] = pressedHandler;
            button.AddHandler(UIElement.PointerPressedEvent, pressedHandler, true);
            AttachTabContextFlyout(tab, button);
        }

        _tabPointerMovedHandler = WindowRoot_TabPointerMoved;
        _tabPointerReleasedHandler = WindowRoot_TabPointerReleased;
        _tabPointerCanceledHandler = WindowRoot_TabPointerCanceled;
        _tabPointerCaptureLostHandler = WindowRoot_TabPointerCaptureLost;
        _tabKeyDownHandler = WindowRoot_TabKeyDown;

        WindowRoot.AddHandler(UIElement.PointerMovedEvent, _tabPointerMovedHandler, true);
        WindowRoot.AddHandler(UIElement.PointerReleasedEvent, _tabPointerReleasedHandler, true);
        WindowRoot.AddHandler(UIElement.PointerCanceledEvent, _tabPointerCanceledHandler, true);
        WindowRoot.AddHandler(UIElement.PointerCaptureLostEvent, _tabPointerCaptureLostHandler, true);
        WindowRoot.AddHandler(UIElement.KeyDownEvent, _tabKeyDownHandler, true);
    }

    private void ShutdownTabStrip()
    {
        CancelTabDrag();
        _tabHoldTimer?.Stop();
        _tabDragScrollTimer?.Stop();
        foreach (var (button, handler) in _tabPressHandlers)
            button.RemoveHandler(UIElement.PointerPressedEvent, handler);
        _tabPressHandlers.Clear();

        if (_tabPointerMovedHandler is not null)
            WindowRoot.RemoveHandler(UIElement.PointerMovedEvent, _tabPointerMovedHandler);
        if (_tabPointerReleasedHandler is not null)
            WindowRoot.RemoveHandler(UIElement.PointerReleasedEvent, _tabPointerReleasedHandler);
        if (_tabPointerCanceledHandler is not null)
            WindowRoot.RemoveHandler(UIElement.PointerCanceledEvent, _tabPointerCanceledHandler);
        if (_tabPointerCaptureLostHandler is not null)
            WindowRoot.RemoveHandler(UIElement.PointerCaptureLostEvent, _tabPointerCaptureLostHandler);
        if (_tabKeyDownHandler is not null)
            WindowRoot.RemoveHandler(UIElement.KeyDownEvent, _tabKeyDownHandler);

        _tabPointerMovedHandler = null;
        _tabPointerReleasedHandler = null;
        _tabPointerCanceledHandler = null;
        _tabPointerCaptureLostHandler = null;
        _tabKeyDownHandler = null;
    }

    private void AttachTabContextFlyout(SidebarTab tab, ToggleButton button)
    {
        var menu = new MenuFlyout();
        var moveLeft = new MenuFlyoutItem { Text = "向左移" };
        var moveRight = new MenuFlyoutItem { Text = "向右移" };
        menu.Items.Add(moveLeft);
        menu.Items.Add(moveRight);
        menu.Opening += (_, _) =>
        {
            moveLeft.IsEnabled = SidebarTabStripLogic.MoveVisibleAdjacent(_tabOrder, _hiddenSidebarTabs, tab, -1) is not null;
            moveRight.IsEnabled = SidebarTabStripLogic.MoveVisibleAdjacent(_tabOrder, _hiddenSidebarTabs, tab, 1) is not null;
        };
        moveLeft.Click += (_, _) => UiAsyncEventGuard.RunSafe(
            () => MoveTabByMenu(tab, -1, button), "InspirationWindow.TabMoveLeft");
        moveRight.Click += (_, _) => UiAsyncEventGuard.RunSafe(
            () => MoveTabByMenu(tab, 1, button), "InspirationWindow.TabMoveRight");
        if (tab == SidebarTab.Browser)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var revealToolbar = new MenuFlyoutItem { Text = "显示浏览器工具栏" };
            AutomationProperties.SetAutomationId(revealToolbar, "SidebarBrowserTabRevealToolbarMenuItem");
            revealToolbar.Click += (_, _) => UiAsyncEventGuard.RunSafe(() =>
            {
                void QueueReveal()
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_windowClosed || _hiddenSidebarTabs.Contains(SidebarTab.Browser)) return;
                        if (_selectedTab != SidebarTab.Browser)
                            SelectTab(SidebarTab.Browser);
                        RevealBrowserToolbarFromFallback();
                    });
                }

                if (menu.IsOpen)
                {
                    void OnClosed(object? _, object __)
                    {
                        menu.Closed -= OnClosed;
                        QueueReveal();
                    }

                    menu.Closed += OnClosed;
                    menu.Hide();
                }
                else
                {
                    QueueReveal();
                }
            }, "InspirationWindow.TabRevealBrowserToolbar");
            menu.Items.Add(revealToolbar);
        }
        else if (tab == SidebarTab.Files)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var revealFilesToolbar = new MenuFlyoutItem { Text = "显示文件工具栏" };
            AutomationProperties.SetAutomationId(revealFilesToolbar, "SidebarFilesTabRevealToolbarMenuItem");
            revealFilesToolbar.Click += (_, _) => UiAsyncEventGuard.RunSafe(() =>
            {
                void QueueReveal()
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_windowClosed || _hiddenSidebarTabs.Contains(SidebarTab.Files)) return;
                        if (_selectedTab != SidebarTab.Files)
                            SelectTab(SidebarTab.Files);
                        RevealFilesToolbarFromFallback();
                    });
                }

                if (menu.IsOpen)
                {
                    void OnClosed(object? _, object __)
                    {
                        menu.Closed -= OnClosed;
                        QueueReveal();
                    }

                    menu.Closed += OnClosed;
                    menu.Hide();
                }
                else
                {
                    QueueReveal();
                }
            }, "InspirationWindow.TabRevealFilesToolbar");
            menu.Items.Add(revealFilesToolbar);
        }
        button.ContextFlyout = menu;
    }

    private void MoveTabByMenu(SidebarTab tab, int offset, ToggleButton button)
    {
        if (SidebarTabStripLogic.MoveVisibleAdjacent(_tabOrder, _hiddenSidebarTabs, tab, offset) is not { } next) return;
        CancelTabDrag();
        _userReorderedTabs = true;
        ApplyTabOrder(next, persist: true);
        button.Focus(FocusState.Keyboard);
        button.StartBringIntoView();
    }

    private ToggleButton GetTabButton(SidebarTab tab) => tab switch
    {
        SidebarTab.Inspiration => InspirationTabButton,
        SidebarTab.Files => FilesTabButton,
        SidebarTab.Cost => CostTabButton,
        SidebarTab.Browser => BrowserTabButton,
        SidebarTab.Terminal => TerminalTabButton,
        SidebarTab.Tasks => AgentProgressTabButton,
        SidebarTab.Git => GitTabButton,
        _ => throw new ArgumentOutOfRangeException(nameof(tab), tab, "Unknown sidebar tab.")
    };

    private void SyncTabCheckedStates()
    {
        InspirationTabButton.IsChecked = _selectedTab == SidebarTab.Inspiration;
        FilesTabButton.IsChecked = _selectedTab == SidebarTab.Files;
        CostTabButton.IsChecked = _selectedTab == SidebarTab.Cost;
        BrowserTabButton.IsChecked = _selectedTab == SidebarTab.Browser;
        TerminalTabButton.IsChecked = _selectedTab == SidebarTab.Terminal;
        AgentProgressTabButton.IsChecked = _selectedTab == SidebarTab.Tasks;
        GitTabButton.IsChecked = _selectedTab == SidebarTab.Git;
    }

    private void HandleTabButtonClick(SidebarTab tab)
    {
        if (_tabDragState.TryConsumeSuppressedClick(tab))
        {
            SyncTabCheckedStates();
            return;
        }

        var wasAlreadyBrowser = tab == SidebarTab.Browser && _selectedTab == SidebarTab.Browser;
        var wasProjectPickerOpen = ProjectPickerPopup.Visibility == Visibility.Visible;
        SelectTab(tab);
        if (wasAlreadyBrowser && !wasProjectPickerOpen)
            BrowserPageContent.RevealToolbarForInput();
    }

    private void OnTabButtonPointerPressed(SidebarTab tab, ToggleButton button, PointerRoutedEventArgs e)
        => UiAsyncEventGuard.RunSafe(() =>
        {
            if (_windowClosed || _hiddenSidebarTabs.Count != 0) return;
            var headerPoint = e.GetCurrentPoint(TabHeader);
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !headerPoint.Properties.IsLeftButtonPressed)
                return;

            CancelTabDrag();
            var sourceIndex = Array.IndexOf(_tabOrder, tab);
            if (!_tabDragState.OnPointerPressed(tab, sourceIndex, e.Pointer.PointerId, headerPoint.Position.X, headerPoint.Position.Y))
                return;

            _activeTabDragPointer = e.Pointer;
            _lastTabDragRootPoint = e.GetCurrentPoint(null).Position;
            _lastTabDragViewportX = e.GetCurrentPoint(TabStripScrollViewer).Position.X;
            _tabHoldTimer?.Stop();
            _tabHoldTimer?.Start();
        }, "InspirationWindow.TabPointerPressed", _ => CancelTabDrag());

    private void OnTabHoldTimerTick()
    {
        _tabHoldTimer?.Stop();
        if (_windowClosed || _activeTabDragPointer is not { } pointer)
            return;

        if (!_tabDragState.OnHoldElapsed())
            return;

        var sourceButton = GetTabButton(_tabDragState.ActiveTab);
        if (!TryCaptureTabDragPointer(sourceButton, pointer))
        {
            CancelTabDrag();
            return;
        }

        HideProjectPicker();
        sourceButton.Opacity = 0.35;
        SyncTabCheckedStates();
        ShowTabDragPreviewPopup(_tabDragState.ActiveTab, _lastTabDragRootPoint);
        UpdateTabDropIndicator();
        _tabDragScrollTimer?.Start();
    }

    private bool TryCaptureTabDragPointer(ToggleButton sourceButton, Pointer pointer)
    {
        _releasingTabDragCapture = true;
        try
        {
            if (sourceButton.PointerCaptures?.Any(p => p.PointerId == pointer.PointerId) == true)
                sourceButton.ReleasePointerCapture(pointer);

            return TabHeader.CapturePointer(pointer);
        }
        finally
        {
            _releasingTabDragCapture = false;
        }
    }

    private void ShowTabDragPreviewPopup(SidebarTab tab, Point rootPoint)
    {
        CloseTabDragPreviewPopup();
        if (WindowRoot.XamlRoot is null) return;

        var preview = new Border
        {
            Padding = new Thickness(10, 5, 10, 5),
            MinWidth = SidebarTabStripLogic.FixedTabWidthDip,
            Height = SidebarTabStripLogic.TabHeightDip,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
            BorderBrush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
            Child = new TextBlock
            {
                Text = SidebarTabStripLogic.GetLabel(tab),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        _tabDragPreviewPopup = new Popup
        {
            XamlRoot = WindowRoot.XamlRoot,
            IsHitTestVisible = false,
            Child = preview
        };
        UpdateTabDragPreviewPosition(rootPoint);
        _tabDragPreviewPopup.IsOpen = true;
    }

    private void UpdateTabDragPreviewPosition(Point rootPoint)
    {
        if (_tabDragPreviewPopup is null) return;
        var headerOrigin = TabHeader.TransformToVisual(null).TransformPoint(new Point(0, 0));
        var headerY = headerOrigin.Y + Math.Max(0, (TabHeader.ActualHeight - SidebarTabStripLogic.TabHeightDip) / 2.0);
        _tabDragPreviewPopup.HorizontalOffset = rootPoint.X - SidebarTabStripLogic.FixedTabWidthDip / 2.0;
        _tabDragPreviewPopup.VerticalOffset = headerY;
    }

    private void CloseTabDragPreviewPopup()
    {
        if (_tabDragPreviewPopup is null) return;
        _tabDragPreviewPopup.IsOpen = false;
        _tabDragPreviewPopup = null;
    }

    private void UpdateTabDropIndicator()
    {
        if (_tabDragState.Phase != SidebarTabDragPhase.Dragging)
        {
            TabDropIndicator.Visibility = Visibility.Collapsed;
            return;
        }

        var offsetX = SidebarTabStripLogic.CalculateDropIndicatorOffsetX(
            _tabDragState.InsertionSlot,
            _tabOrder.Length);
        TabDropIndicator.Margin = new Thickness(offsetX, 0, 0, 0);
        TabDropIndicator.Visibility = Visibility.Visible;
    }

    private void WindowRoot_TabPointerMoved(object sender, PointerRoutedEventArgs e)
        => UiAsyncEventGuard.RunSafe(() =>
        {
            if (_tabDragState.Phase == SidebarTabDragPhase.Idle || _tabDragState.ActivePointerId != e.Pointer.PointerId)
                return;

            var headerPoint = e.GetCurrentPoint(TabHeader).Position;
            var stripPoint = e.GetCurrentPoint(TabStripPanel).Position;
            var viewportPoint = e.GetCurrentPoint(TabStripScrollViewer).Position;
            var rootPoint = e.GetCurrentPoint(null).Position;
            _lastTabDragViewportX = viewportPoint.X;
            _lastTabDragRootPoint = rootPoint;

            var action = _tabDragState.OnPointerMoved(
                e.Pointer.PointerId,
                headerPoint.X,
                headerPoint.Y,
                stripPoint.X,
                _tabOrder.Length);

            if (action == SidebarTabMoveAction.CancelHold)
            {
                _tabHoldTimer?.Stop();
                _activeTabDragPointer = null;
                return;
            }

            if (action == SidebarTabMoveAction.UpdateDrag)
            {
                e.Handled = true;
                UpdateTabDragPreviewPosition(rootPoint);
                UpdateTabDropIndicator();
            }
        }, "InspirationWindow.TabPointerMoved", _ => CancelTabDrag());

    private void OnTabDragScrollTick()
    {
        if (_tabDragState.Phase != SidebarTabDragPhase.Dragging)
        {
            _tabDragScrollTimer?.Stop();
            return;
        }

        var delta = SidebarTabStripLogic.CalculateEdgeAutoScrollDelta(
            _lastTabDragViewportX,
            TabStripScrollViewer.ViewportWidth,
            TabStripScrollViewer.ScrollableWidth);
        if (delta == 0) return;

        var nextOffset = Math.Clamp(
            TabStripScrollViewer.HorizontalOffset + delta,
            0,
            TabStripScrollViewer.ScrollableWidth);
        if (Math.Abs(nextOffset - TabStripScrollViewer.HorizontalOffset) < 0.5)
            return;

        TabStripScrollViewer.ChangeView(nextOffset, null, null, disableAnimation: true);
        var stripPoint = WindowRoot.TransformToVisual(TabStripPanel).TransformPoint(
            TabStripScrollViewer.TransformToVisual(WindowRoot).TransformPoint(new Point(_lastTabDragViewportX, 0)));
        _tabDragState.OnPointerMoved(
            _tabDragState.ActivePointerId,
            0,
            0,
            stripPoint.X,
            _tabOrder.Length);
        UpdateTabDropIndicator();
    }

    private void WindowRoot_TabPointerReleased(object sender, PointerRoutedEventArgs e)
        => UiAsyncEventGuard.RunSafe(() =>
        {
            if (_tabDragState.Phase == SidebarTabDragPhase.Idle || _tabDragState.ActivePointerId != e.Pointer.PointerId)
                return;

            _tabHoldTimer?.Stop();
            if (_tabDragState.Phase == SidebarTabDragPhase.Dragging)
            {
                var headerPoint = e.GetCurrentPoint(TabHeader).Position;
                var stripPoint = e.GetCurrentPoint(TabStripPanel).Position;
                _tabDragState.OnPointerMoved(
                    e.Pointer.PointerId,
                    headerPoint.X,
                    headerPoint.Y,
                    stripPoint.X,
                    _tabOrder.Length);
            }

            var result = _tabDragState.OnPointerReleased(e.Pointer.PointerId);
            if (result.Kind == SidebarTabDragReleaseKind.OrdinaryClick)
            {
                _activeTabDragPointer = null;
                return;
            }

            if (result.Kind is SidebarTabDragReleaseKind.CommitReorder or SidebarTabDragReleaseKind.CancelDrag)
            {
                e.Handled = true;
                CleanupTabDragVisualsAndCapture();
                SyncTabCheckedStates();

                if (result.Kind == SidebarTabDragReleaseKind.CommitReorder)
                {
                    _userReorderedTabs = true;
                    ApplyTabOrder(SidebarTabStripLogic.Move(_tabOrder, result.SourceIndex, result.TargetIndex), persist: true);
                }

                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, _tabDragState.ClearSuppressedClick);
            }
        }, "InspirationWindow.TabPointerReleased", _ => CancelTabDrag());

    private void WindowRoot_TabPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_tabDragState.Phase != SidebarTabDragPhase.Idle && _tabDragState.ActivePointerId == e.Pointer.PointerId)
            CancelTabDrag();
    }

    private void WindowRoot_TabPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_releasingTabDragCapture) return;
        if (_tabDragState.Phase == SidebarTabDragPhase.Dragging && _tabDragState.ActivePointerId == e.Pointer.PointerId)
            CancelTabDrag();
    }

    private void WindowRoot_TabKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && _tabDragState.Phase != SidebarTabDragPhase.Idle)
        {
            e.Handled = true;
            CancelTabDrag();
        }
    }

    private void CancelTabDrag()
    {
        _tabHoldTimer?.Stop();
        var changed = _tabDragState.Cancel();
        CleanupTabDragVisualsAndCapture();
        if (changed)
        {
            SyncTabCheckedStates();
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, _tabDragState.ClearSuppressedClick);
        }
    }

    private void CleanupTabDragVisualsAndCapture()
    {
        _tabDragScrollTimer?.Stop();
        CloseTabDragPreviewPopup();
        TabDropIndicator.Visibility = Visibility.Collapsed;
        foreach (var tab in SidebarTabStripLogic.DefaultOrder)
            GetTabButton(tab).Opacity = 1.0;

        if (_activeTabDragPointer is { } pointer)
        {
            _releasingTabDragCapture = true;
            try
            {
                if (TabHeader.PointerCaptures?.Any(p => p.PointerId == pointer.PointerId) == true)
                    TabHeader.ReleasePointerCapture(pointer);
            }
            finally
            {
                _releasingTabDragCapture = false;
            }
        }

        _activeTabDragPointer = null;
    }

    private void TabStripScrollViewer_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (TabStripScrollViewer.ScrollableWidth <= 0) return;
        var properties = e.GetCurrentPoint(TabStripScrollViewer).Properties;
        if (properties.MouseWheelDelta == 0) return;

        var delta = properties.IsHorizontalMouseWheel
            ? properties.MouseWheelDelta * 36.0 / 120.0
            : -properties.MouseWheelDelta * 36.0 / 120.0;
        var target = Math.Clamp(TabStripScrollViewer.HorizontalOffset + delta, 0, TabStripScrollViewer.ScrollableWidth);
        if (Math.Abs(target - TabStripScrollViewer.HorizontalOffset) > 0.5)
        {
            TabStripScrollViewer.ChangeView(target, null, null, disableAnimation: false);
            e.Handled = true;
        }
    }

    private void ApplyTabOrder(IReadOnlyList<SidebarTab> order, bool persist)
    {
        var normalized = SidebarTabStripLogic.NormalizeOrder(order);
        _tabOrder = normalized;
        for (var targetIndex = 0; targetIndex < normalized.Length; targetIndex++)
        {
            var button = GetTabButton(normalized[targetIndex]);
            var currentIndex = TabStripPanel.Children.IndexOf(button);
            if (currentIndex < 0)
                TabStripPanel.Children.Insert(targetIndex, button);
            else if (currentIndex != targetIndex)
                TabStripPanel.Children.Move((uint)currentIndex, (uint)targetIndex);
        }

        SyncTabCheckedStates();
        if (persist)
            _ = PersistTabOrderAsync(normalized);
    }

    private async Task<bool> PersistTabOrderAsync(SidebarTab[] order)
    {
        var revision = Interlocked.Increment(ref _tabOrderPersistenceRevision);
        try
        {
            if (_settingsRepository is null) return false;
            await _tabOrderPersistenceLock.WaitAsync();
            try
            {
                if (revision < _lastPersistedTabOrderRevision ||
                    revision < Interlocked.Read(ref _tabOrderPersistenceRevision))
                    return true;

                await _settingsRepository.InitializeAsync();
                if (revision < _lastPersistedTabOrderRevision ||
                    revision < Interlocked.Read(ref _tabOrderPersistenceRevision))
                    return true;

                await _settingsRepository.SetAppSettingAsync(
                    SidebarTabStripLogic.OrderSettingKey,
                    SidebarTabStripLogic.SerializeOrder(order));
                _lastPersistedTabOrderRevision = revision;
                return true;
            }
            finally
            {
                _tabOrderPersistenceLock.Release();
            }
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
            return false;
        }
    }
}
