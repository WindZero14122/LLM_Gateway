using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.Web.WebView2.Core;
using LLMGateway.Server.Logging;
using Windows.System;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace LLMGateway.App;

public sealed partial class SidebarBrowserPage : UserControl
{
    private const string MobileUserAgentFormat = "Mozilla/5.0 (Linux; Android 14; Pixel 8 Pro) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{0}.0.0.0 Mobile Safari/537.36";

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly SidebarBrowserToolbarState _toolbarState = new();
    private SidebarBrowserTabStore _tabs = new();
    private readonly Dictionary<string, WebView2> _webViews = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _webViewInitializations = new(StringComparer.Ordinal);
    private readonly Dictionary<WebView2, List<Action>> _webViewEventDetachers = new();
    private readonly Dictionary<WebView2, string> _webViewDefaultUserAgents = new();
    private readonly HashSet<string> _loadingTabs = new(StringComparer.Ordinal);
    private readonly DispatcherQueueTimer _toolbarTransitionTimer;
    private readonly DispatcherQueueTimer _toolbarExitGuardTimer;
    private readonly DispatcherQueueTimer _tabsPickerCloseTimer;
    private readonly DispatcherQueueTimer _statusDismissTimer;
    private readonly CoreWebView2EnvironmentOptions _environmentOptions = new();
    private Flyout _tabsFlyout = new();
    private readonly StackPanel _tabsFlyoutRoot = new() { Spacing = 6 };
    private readonly SidebarBrowserTabPickerController _tabPickerController = new();
    private readonly List<ToolbarActionEntry> _toolbarActionEntries = new();
    private MenuFlyout? _openActionFlyout;
    private Button? _zoomResetButton;
    private TextBlock? _zoomLabel;
    private TextBlock? _viewModeLabel;
    private ToggleButton? _desktopViewButton;
    private ToggleButton? _mobileViewButton;
    private bool _applyingZoom;
    private SidebarBrowserToolbarActionsMode? _lastActionsLayoutMode;

    private readonly record struct ToolbarActionEntry(FrameworkElement Element, bool CompactableButton);
    private FrameworkElement? _toolbarTrigger;
    private IntPtr _sidebarWindowHandle;
    private string? _profilePath;
    private string? _currentProjectId;
    private string? _startupTargetProjectId;
    private Func<Task<string?>>? _loadSettings;
    private Func<string, Task>? _saveSettings;
    private SidebarBrowserSettings _settings = new();
    private Task<CoreWebView2Environment>? _environmentTask;
    private string? _defaultDesktopUserAgent;
    private bool _settingsLoaded;
    private bool _settingsLoadInFlight;
    private bool _settingsSaveInFlight;
    private bool _settingsSavePending;
    private bool _settingsSaveFailed;
    private bool _initialActivationHandled;
    private bool _closed;
    private bool _addressBoxFocused;
    private readonly SidebarBrowserToolbarKeyboardReveal _toolbarKeyboardReveal = new();
    private WeakReference<UIElement>? _toolbarKeyboardInputTarget;
    private bool _isPaneActive;
    private int _pendingBrowserDialogs;
    private readonly SidebarBrowserHoverTracker _hoverTracker = new();
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();
    private Storyboard? _toolbarAnimationStoryboard;
    private EventHandler<object>? _toolbarAnimationCompletedHandler;
    private SidebarBrowserToolbarVisualPhase _toolbarVisualPhase = SidebarBrowserToolbarVisualPhase.Closed;
    private long _toolbarAnimationGeneration;
    private bool _toolbarEntrancePreparing;
    private bool _statusIsError;

    private bool IsToolbarLogicallyOpen =>
        ToolbarPopup.IsOpen &&
        SidebarBrowserToolbarState.IsLogicallyOpen(_toolbarVisualPhase);

    public SidebarBrowserPage()
    {
        InitializeComponent();
        Unloaded += (_, _) => Shutdown();

        _toolbarTransitionTimer = DispatcherQueue.CreateTimer();
        _toolbarTransitionTimer.Interval = TimeSpan.FromMilliseconds(25);
        _toolbarTransitionTimer.IsRepeating = true;
        _toolbarTransitionTimer.Tick += ToolbarTransitionTimer_Tick;
        _toolbarExitGuardTimer = DispatcherQueue.CreateTimer();
        _toolbarExitGuardTimer.Interval = SidebarTopSlide.ExitDuration + SidebarBrowserToolbarState.ExitGuardMargin;
        _toolbarExitGuardTimer.IsRepeating = false;
        _toolbarExitGuardTimer.Tick += ToolbarExitGuardTimer_Tick;
        _tabsPickerCloseTimer = DispatcherQueue.CreateTimer();
        _tabsPickerCloseTimer.Interval = TimeSpan.FromMilliseconds(40);
        _tabsPickerCloseTimer.IsRepeating = true;
        _tabsPickerCloseTimer.Tick += TabsPickerCloseTimer_Tick;
        _statusDismissTimer = DispatcherQueue.CreateTimer();
        _statusDismissTimer.Interval = TimeSpan.FromSeconds(4);
        _statusDismissTimer.IsRepeating = false;
        _statusDismissTimer.Tick += StatusDismissTimer_Tick;

        GlobalBookmarkCards.SizeChanged += (_, _) => RenderQuickStartCards();
        ProjectBookmarkCards.SizeChanged += (_, _) => RenderQuickStartCards();
        AddKeyboardAccelerator(VirtualKey.L, FocusAddressBox);
        AddKeyboardAccelerator(VirtualKey.F, OpenFindBar);
        AddZoomKeyboardAccelerators(RootGrid);
        InitializeToolbarBlur();
        TopBarOverlay.Loaded += (_, _) =>
        {
            _toolbarAppearanceWatcher ??= WindowBackdropCoordinator.WatchAppearance(
                TopBarOverlay, TopBarOverlay.XamlRoot, ApplyToolbarBackdrop);
        };
        TopBarOverlay.Unloaded += (_, _) =>
        {
            _toolbarAppearanceWatcher?.Dispose();
            _toolbarAppearanceWatcher = null;
            StopToolbarBlur();
        };
        TopBarContainer.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(ToolbarInput_PointerPressed), handledEventsToo: true);
        TopBarContainer.GettingFocus += ToolbarInput_GettingFocus;
        TopBarContainer.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(ToolbarInput_PreviewKeyDown), handledEventsToo: true);
        AddressBox.RegisterPropertyChangedCallback(AutoSuggestBox.IsSuggestionListOpenProperty,
            (_, _) => OnFlyoutStateChanged(AddressBox.IsSuggestionListOpen));
        InitializeFlyouts();
        UpdateTabsButtonPresentation();
        UpdateToolbarState();
    }

    private IDisposable? _toolbarAppearanceWatcher;
    private Thickness _toolbarInsets;
    internal event Action? ToolbarSurfaceVisibilityChanged;
    internal Border ToolbarSurface => TopBarOverlay;
    internal bool IsToolbarSurfaceVisible => ToolbarPopup.IsOpen;

    internal void AlignToolbarWithHeader(Thickness insets)
    {
        _toolbarInsets = insets;
        ToolbarPopup.HorizontalOffset = _toolbarInsets.Left;
        ToolbarPopup.Opened += (_, _) => ToolbarSurfaceVisibilityChanged?.Invoke();
        ToolbarPopup.Closed += (_, _) => ToolbarSurfaceVisibilityChanged?.Invoke();
    }

    private void BrowserLayer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        TopBarContainer.Width = Math.Max(0, e.NewSize.Width - _toolbarInsets.Left - _toolbarInsets.Right);
        TopBarContainer.Clip = new RectangleGeometry
        {
            Rect = new Windows.Foundation.Rect(0, 0, TopBarContainer.Width, e.NewSize.Height)
        };
        TopBarContainer.MaxHeight = e.NewSize.Height;
        if (!ToolbarPopup.IsOpen)
        {
            var availableRowWidth = TopBarContainer.Width - 16.0;
            UpdateZoomLabelVisibility(availableRowWidth);
            UpdateViewModeLabelVisibility(availableRowWidth);
        }
        RebuildBrowserActionsLayout();
        ApplyToolbarVisibility(_toolbarState.IsExpanded);
    }

    internal void Initialize(
        string profilePath,
        Func<Task<string?>> loadSettings,
        Func<string, Task> saveSettings,
        FrameworkElement toolbarTrigger,
        IntPtr sidebarWindowHandle)
    {
        _toolbarTrigger = toolbarTrigger;
        _sidebarWindowHandle = sidebarWindowHandle;
        _profilePath = profilePath;
        _loadSettings = loadSettings;
        _saveSettings = saveSettings;
    }

    internal void SetProjectContext(string? projectId)
    {
        _currentProjectId = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim();
        UpdateHomeButton();
        RenderQuickStartCards();
    }

    internal void ApplyAppearanceState(MainWindowBackgroundRenderState state)
    {
        if (_closed || QuickStartOverlay is null)
            return;

        if (state.UseTransparentContentBackdrop)
        {
            QuickStartOverlay.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            return;
        }

        if (Application.Current?.Resources.TryGetValue("ApplicationPageBackgroundThemeBrush", out var raw) == true &&
            raw is Brush themeBrush)
        {
            QuickStartOverlay.Background = themeBrush;
        }
        else
        {
            QuickStartOverlay.ClearValue(Panel.BackgroundProperty);
        }
    }

    internal void OnActivated(string? currentProjectId) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        SetProjectContext(currentProjectId);
        if (_closed) return;
        if (_initialActivationHandled)
        {
            if (!_settingsLoaded) return;
            if (string.Equals(_startupTargetProjectId, _currentProjectId, StringComparison.Ordinal)) return;
            if (_tabs.ActiveTab is { } active &&
                (!string.IsNullOrWhiteSpace(active.Url) || _loadingTabs.Contains(active.Id)))
            {
                _startupTargetProjectId = _currentProjectId;
                return;
            }

            await ApplyStartupTargetForCurrentProjectAsync();
            return;
        }

        _initialActivationHandled = true;
        await LoadSettingsAsync();
        if (_closed) return;

        PinButton.IsChecked = _settings.ToolbarPinnedByDefault;
        UpdateHomeButton();
        RenderQuickStartCards();

        await ApplyStartupTargetForCurrentProjectAsync();
        UpdateToolbarState();
    }, nameof(OnActivated), _ => ShowStatus("浏览器操作未能完成，请重试。", isError: true));

    private async Task ApplyStartupTargetForCurrentProjectAsync()
    {
        _startupTargetProjectId = _currentProjectId;
        var startup = SidebarBrowserSettings.ResolveStartupTarget(_settings, _currentProjectId);
        if (startup.Mode == SidebarBrowserStartupMode.RestoreLastSession && startup.Tabs.Count > 0)
        {
            RestoreTabs(startup.Tabs, startup.ActiveTabId);
            var active = _tabs.ActiveTab;
            if (active is not null && !string.IsNullOrWhiteSpace(active.Url))
                await NavigateTabAsync(active.Id, active.Url);
        }
        else if (startup.TargetUri is not null)
        {
            await NavigateCurrentAsync(startup.TargetUri.AbsoluteUri);
        }
        else
        {
            EnsureQuickStartVisible();
        }
    }

    internal void Shutdown()
    {
        if (_closed) return;
        _closed = true;
        ShutdownProgressChecks();
        _toolbarTransitionTimer.Stop();
        _toolbarTransitionTimer.Tick -= ToolbarTransitionTimer_Tick;
        _toolbarExitGuardTimer.Stop();
        _toolbarExitGuardTimer.Tick -= ToolbarExitGuardTimer_Tick;
        _tabsPickerCloseTimer.Stop();
        _tabsPickerCloseTimer.Tick -= TabsPickerCloseTimer_Tick;
        _statusDismissTimer.Stop();
        _statusDismissTimer.Tick -= StatusDismissTimer_Tick;
        HideToolbarImmediate();
        _openActionFlyout?.Hide();
        _tabsFlyout.Hide();
        _tabPickerController.Reset();

        foreach (var webView in _webViews.Values.ToArray())
            ReleaseWebView(webView);
        _webViews.Clear();
        _webViewDefaultUserAgents.Clear();
        _defaultDesktopUserAgent = null;
        _webViewInitializations.Clear();
        _loadingTabs.Clear();
    }

    private void ReleaseWebView(WebView2 webView)
    {
        Exception? cleanupFailure = null;
        void TryCleanup(Action cleanup)
        {
            try
            {
                cleanup();
            }
            catch (Exception exception)
            {
                cleanupFailure ??= exception;
            }
        }

        if (_webViewEventDetachers.Remove(webView, out var detachHandlers))
        {
            foreach (var detachHandler in detachHandlers)
                TryCleanup(detachHandler);
        }

        TryCleanup(() => webView.KeyDown -= WebView_KeyDown);
        TryCleanup(() => webView.PreviewKeyDown -= WebView_KeyDown);
        TryCleanup(webView.KeyboardAccelerators.Clear);
        TryCleanup(() => _webViewDefaultUserAgents.Remove(webView));
        TryCleanup(() => NotifyProgressCheckWebViewReleased(webView));
        TryCleanup(() => BrowserHost.Children.Remove(webView));
        TryCleanup(webView.Close);

        if (cleanupFailure is not null)
            App.WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, cleanupFailure, "SidebarBrowserPage.ReleaseWebView");
    }

    private void InitializeFlyouts()
    {
        var presenterStyle = new Style(typeof(FlyoutPresenter));
        presenterStyle.Setters.Add(new Setter(DropdownGlass.EnabledProperty, true));
        presenterStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(6)));
        presenterStyle.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 220.0));
        presenterStyle.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 310.0));

        _tabsFlyoutRoot.PointerEntered += TabsFlyoutRoot_PointerEntered;
        _tabsFlyoutRoot.PointerMoved += TabsFlyoutRoot_PointerMoved;
        _tabsFlyoutRoot.PointerExited += TabsFlyoutRoot_PointerExited;
        _tabsFlyoutRoot.PointerCanceled += TabsFlyoutRoot_PointerExited;
        _tabsFlyoutRoot.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(ToolbarInput_PointerPressed), handledEventsToo: true);
        _tabsFlyoutRoot.GettingFocus += ToolbarInput_GettingFocus;
        _tabsFlyoutRoot.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(ToolbarInput_PreviewKeyDown), handledEventsToo: true);
        _tabsFlyoutRoot.GotFocus += TabsFlyoutRoot_GotFocus;
        _tabsFlyoutRoot.LostFocus += TabsFlyoutRoot_LostFocus;
        _tabsFlyoutRoot.KeyDown += TabsFlyoutRoot_KeyDown;

        _tabsFlyout = new Flyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            ShouldConstrainToRootBounds = false,
            FlyoutPresenterStyle = presenterStyle,
            Content = _tabsFlyoutRoot
        };
        _tabsFlyout.Opened += (_, _) =>
        {
            UpdateTabsPickerCloseTimer();
            OnFlyoutStateChanged(true);
        };
        _tabsFlyout.Closed += (_, _) =>
        {
            _tabsPickerCloseTimer.Stop();
            _tabPickerController.OnExternalDismissed();
            OnFlyoutStateChanged(false);
        };

        AddBrowserAction("新建标签页", (_, _) => CreateTab());
        AddBrowserAction("将当前页设为默认主页", (_, _) => SetCurrentPageAsHomePage());
        AddBrowserAction("默认页设置…", (_, _) => _ = ShowBrowserSettingsAsync());
        AddBrowserAction("复制当前网址", (_, _) => CopyCurrentAddress());
        AddBrowserAction("在默认浏览器打开", (_, _) => _ = OpenInDefaultBrowserAsync());
        AddBrowserZoomActions();
        AddBrowserViewActions();
        AddBrowserAction("查找网页内容…", (_, _) => OpenFindBar());
        AddBrowserAction("清除当前站点 Cookie 与缓存…", (_, _) => _ = ClearCurrentSiteDataAsync());
        AddBrowserAction("打开开发者工具", (_, _) => OpenDevTools());
        AddProgressCheckActions();
        RebuildBrowserActionsLayout();
    }

    internal void RebuildBrowserActionsLayout()
    {
        if (_closed || BrowserActions is null || _toolbarActionEntries.Count == 0)
            return;

        var availableHeight = BrowserLayer?.ActualHeight ?? 0;
        var mode = SidebarBrowserToolbarLayoutPolicy.ResolveActionsLayoutMode(
            availableHeight,
            FindBar?.Visibility == Visibility.Visible,
            _stopProgressCheckButton?.Visibility == Visibility.Visible);
        var isCompact = mode == SidebarBrowserToolbarActionsMode.CompactTwoColumn;

        _lastActionsLayoutMode = mode;
        BrowserActions.Spacing = isCompact ? 4 : 2;
        BrowserActions.Padding = isCompact ? new Thickness(7, 0, 7, 5) : new Thickness(7, 0, 7, 7);

        foreach (var child in BrowserActions.Children)
        {
            if (child is Grid pairGrid && ReferenceEquals(pairGrid.Tag, _toolbarActionEntries))
                pairGrid.Children.Clear();
        }
        BrowserActions.Children.Clear();

        var pendingCompactButtons = new List<Button>(2);
        void FlushCompactPair()
        {
            if (pendingCompactButtons.Count == 0)
                return;

            if (pendingCompactButtons.Count == 1)
            {
                var single = pendingCompactButtons[0];
                ApplyActionButtonDensity(single, compact: true);
                BrowserActions.Children.Add(single);
                pendingCompactButtons.Clear();
                return;
            }

            var pairGrid = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ColumnSpacing = 4,
                Tag = _toolbarActionEntries
            };
            pairGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            pairGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            for (var col = 0; col < 2; col++)
            {
                var btn = pendingCompactButtons[col];
                ApplyActionButtonDensity(btn, compact: true);
                Grid.SetColumn(btn, col);
                pairGrid.Children.Add(btn);
            }

            BrowserActions.Children.Add(pairGrid);
            pendingCompactButtons.Clear();
        }

        foreach (var entry in _toolbarActionEntries)
        {
            if (isCompact && entry.CompactableButton && entry.Element is Button button)
            {
                if (button.Visibility != Visibility.Visible)
                    continue;
                pendingCompactButtons.Add(button);
                if (pendingCompactButtons.Count == 2)
                    FlushCompactPair();
            }
            else
            {
                FlushCompactPair();
                if (entry.Element is Button fullButton)
                    ApplyActionButtonDensity(fullButton, compact: false);
                BrowserActions.Children.Add(entry.Element);
            }
        }

        FlushCompactPair();
    }

    private static void ApplyActionButtonDensity(Button button, bool compact)
    {
        if (compact)
        {
            button.MinWidth = 0;
            button.MinHeight = 30;
            button.Padding = new Thickness(8, 4, 8, 4);
            button.FontSize = 12;
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            if (button.Content is string text)
                ToolTipService.SetToolTip(button, text);
        }
        else
        {
            button.ClearValue(FrameworkElement.MinHeightProperty);
            button.ClearValue(Control.PaddingProperty);
            button.ClearValue(Control.FontSizeProperty);
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
        }
    }

    internal SidebarBrowserToolbarActionsMode CurrentToolbarActionsLayoutMode
        => _lastActionsLayoutMode ?? SidebarBrowserToolbarActionsMode.SingleColumn;

    private void AddZoomKeyboardAccelerators(UIElement element)
    {
        AddKeyboardAccelerator(element, (VirtualKey)187, () => ChangeZoom(0.1));
        AddKeyboardAccelerator(element, VirtualKey.Add, () => ChangeZoom(0.1));
        AddKeyboardAccelerator(element, (VirtualKey)189, () => ChangeZoom(-0.1));
        AddKeyboardAccelerator(element, VirtualKey.Subtract, () => ChangeZoom(-0.1));
        AddKeyboardAccelerator(element, VirtualKey.Number0, ResetZoom);
        AddKeyboardAccelerator(element, VirtualKey.NumberPad0, ResetZoom);
    }

    private void AddKeyboardAccelerator(VirtualKey key, Action action)
        => AddKeyboardAccelerator(RootGrid, key, action);

    private static void AddKeyboardAccelerator(
        UIElement element,
        VirtualKey key,
        Action action,
        VirtualKeyModifiers modifiers = VirtualKeyModifiers.Control)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        accelerator.Invoked += (_, args) =>
        {
            args.Handled = true;
            action();
        };
        element.KeyboardAccelerators.Add(accelerator);
    }

    private Button AddBrowserAction(string title, RoutedEventHandler handler)
    {
        var button = new Button
        {
            Content = title,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left
        };
        button.Click += handler;
        _toolbarActionEntries.Add(new ToolbarActionEntry(button, CompactableButton: true));
        BrowserActions.Children.Add(button);
        return button;
    }

    private void AddBrowserActionMenu(string title, params MenuFlyoutItem[] items)
    {
        var flyout = new MenuFlyout();
        foreach (var item in items) flyout.Items.Add(item);
        flyout.Opened += (_, _) =>
        {
            _openActionFlyout = flyout;
            OnFlyoutStateChanged(true);
        };
        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_openActionFlyout, flyout)) _openActionFlyout = null;
            OnFlyoutStateChanged(false);
        };
        BrowserActions.Children.Add(new DropDownButton
        {
            Content = title,
            Flyout = flyout,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left
        });
    }

    private void AddBrowserZoomActions()
    {
        var row = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        AutomationProperties.SetAutomationId(row, "SidebarBrowserZoomRow");
        AutomationProperties.SetName(row, "页面缩放");

        _zoomLabel = new TextBlock
        {
            Text = "页面缩放",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 8, 0),
            TextWrapping = TextWrapping.NoWrap,
            Visibility = Visibility.Collapsed
        };
        Grid.SetColumn(_zoomLabel, 0);
        row.Children.Add(_zoomLabel);

        var buttonsGrid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ColumnSpacing = 4
        };
        for (var i = 0; i < 3; i++)
            buttonsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(buttonsGrid, 1);

        var zoomOutButton = CreateZoomButton("缩小", "SidebarBrowserZoomOutButton", "页面缩放：缩小", "缩小页面", (_, _) => ChangeZoom(-0.1));
        Grid.SetColumn(zoomOutButton, 0);
        buttonsGrid.Children.Add(zoomOutButton);

        var resetZoomButton = CreateZoomButton("100%", "SidebarBrowserZoomResetButton", "页面缩放：100%", "重置页面缩放为 100%", (_, _) => ResetZoom());
        _zoomResetButton = resetZoomButton;
        Grid.SetColumn(resetZoomButton, 1);
        buttonsGrid.Children.Add(resetZoomButton);

        var zoomInButton = CreateZoomButton("放大", "SidebarBrowserZoomInButton", "页面缩放：放大", "放大页面", (_, _) => ChangeZoom(0.1));
        Grid.SetColumn(zoomInButton, 2);
        buttonsGrid.Children.Add(zoomInButton);

        row.Children.Add(buttonsGrid);
        row.SizeChanged += (_, e) => UpdateZoomLabelVisibility(e.NewSize.Width);
        _toolbarActionEntries.Add(new ToolbarActionEntry(row, CompactableButton: false));
        BrowserActions.Children.Add(row);
        UpdateZoomResetButton();
    }

    private static Button CreateZoomButton(
        string label,
        string automationId,
        string automationName,
        string toolTip,
        RoutedEventHandler handler)
    {
        var button = new Button
        {
            Content = label,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
            MinWidth = 0,
            MinHeight = 32,
            Padding = new Thickness(6, 4, 6, 5),
            IsTabStop = true
        };
        AutomationProperties.SetAutomationId(button, automationId);
        AutomationProperties.SetName(button, automationName);
        ToolTipService.SetToolTip(button, toolTip);
        button.Click += handler;
        return button;
    }

    private void UpdateZoomLabelVisibility(double availableRowWidthDip)
    {
        if (_closed || _zoomLabel is null) return;
        var expected = SidebarBrowserToolbarState.ShouldShowInlineZoomLabel(availableRowWidthDip)
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (_zoomLabel.Visibility != expected) _zoomLabel.Visibility = expected;
    }

    private void AddBrowserViewActions()
    {
        var row = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        AutomationProperties.SetAutomationId(row, "SidebarBrowserViewModeRow");
        AutomationProperties.SetName(row, "网页视图");

        _viewModeLabel = new TextBlock
        {
            Text = "网页视图",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 8, 0),
            TextWrapping = TextWrapping.NoWrap,
            Visibility = Visibility.Collapsed
        };
        Grid.SetColumn(_viewModeLabel, 0);
        row.Children.Add(_viewModeLabel);

        var buttonsGrid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ColumnSpacing = 4
        };
        for (var i = 0; i < 2; i++)
            buttonsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(buttonsGrid, 1);

        _desktopViewButton = CreateViewModeButton("桌面版", "SidebarBrowserDesktopViewButton", "网页视图：桌面版", "切换到桌面版网页视图", (_, _) => SetUserAgent(false));
        Grid.SetColumn(_desktopViewButton, 0);
        buttonsGrid.Children.Add(_desktopViewButton);

        _mobileViewButton = CreateViewModeButton("移动版", "SidebarBrowserMobileViewButton", "网页视图：移动版", "切换到移动版网页视图", (_, _) => SetUserAgent(true));
        Grid.SetColumn(_mobileViewButton, 1);
        buttonsGrid.Children.Add(_mobileViewButton);

        row.Children.Add(buttonsGrid);
        row.SizeChanged += (_, e) => UpdateViewModeLabelVisibility(e.NewSize.Width);
        UpdateViewModeButtons();
        _toolbarActionEntries.Add(new ToolbarActionEntry(row, CompactableButton: false));
        BrowserActions.Children.Add(row);
    }

    private static ToggleButton CreateViewModeButton(
        string label,
        string automationId,
        string automationName,
        string toolTip,
        RoutedEventHandler handler)
    {
        var button = new ToggleButton
        {
            Content = label,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
            MinWidth = 0,
            MinHeight = 32,
            Padding = new Thickness(6, 4, 6, 5),
            IsThreeState = false,
            IsTabStop = true
        };
        AutomationProperties.SetAutomationId(button, automationId);
        AutomationProperties.SetName(button, automationName);
        ToolTipService.SetToolTip(button, toolTip);
        button.Click += handler;
        return button;
    }

    private void UpdateViewModeButtons()
    {
        if (_closed) return;
        var state = SidebarBrowserToolbarState.GetViewModeCheckedStates(_settings.UseMobileUserAgent);
        if (_desktopViewButton is not null)
        {
            _desktopViewButton.IsChecked = state.IsDesktopChecked;
            ToolTipService.SetToolTip(_desktopViewButton, state.IsDesktopChecked ? "当前为桌面版网页视图" : "切换到桌面版网页视图");
        }
        if (_mobileViewButton is not null)
        {
            _mobileViewButton.IsChecked = state.IsMobileChecked;
            ToolTipService.SetToolTip(_mobileViewButton, state.IsMobileChecked ? "当前为移动版网页视图" : "切换到移动版网页视图");
        }
    }

    private void UpdateViewModeLabelVisibility(double availableRowWidthDip)
    {
        if (_closed || _viewModeLabel is null) return;
        var expected = SidebarBrowserToolbarState.ShouldShowInlineViewModeLabel(availableRowWidthDip)
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (_viewModeLabel.Visibility != expected) _viewModeLabel.Visibility = expected;
    }

    private static MenuFlyoutItem CreateMenuItem(string title, RoutedEventHandler handler)
    {
        var item = new MenuFlyoutItem { Text = title };
        item.Click += handler;
        return item;
    }

    private void ToolbarTransitionTimer_Tick(DispatcherQueueTimer sender, object args) =>
        UiAsyncEventGuard.RunSafe(() =>
        {
            if (_closed) return;
            SyncToolbarPointerExit();
            UpdateToolbarState();
        }, nameof(ToolbarTransitionTimer_Tick));

    private void StatusDismissTimer_Tick(DispatcherQueueTimer sender, object args) => UiAsyncEventGuard.RunSafe(() =>
    {
        _statusDismissTimer.Stop();
        if (!_closed && !_statusIsError) ShowStatus(null);
    }, nameof(StatusDismissTimer_Tick));

    private void UpdateToolbarState(bool collapseImmediately = false)
    {
        if (_closed) return;
        var hasActivePage = HasActivePage();
        var signals = new SidebarBrowserToolbarSignals(
            PinButton.IsChecked == true,
            hasActivePage,
            StatusBanner.Visibility == Visibility.Visible,
            _hoverTracker.IsPointerOnTrigger,
            _hoverTracker.IsPointerInToolbar,
            _addressBoxFocused || _toolbarKeyboardReveal.IsPending || HasKeyboardFocusWithin(TopBarContainer),
            _openActionFlyout is not null || _tabsFlyout.IsOpen || AddressBox.IsSuggestionListOpen,
            FindBar.Visibility == Visibility.Visible);
        var now = _clock.Elapsed;
        var expanded = _toolbarState.Update(signals, now, collapseImmediately);
        ApplyToolbarVisibility(expanded);

        var transitionPending = _hoverTracker.IsPointerOver ||
                                _toolbarState.GetRemainingDwellDelay(now).HasValue ||
                                _toolbarState.GetRemainingCollapseDelay(now).HasValue;
        // Never re-arm a single-shot timer from its own tick; keep a short pulse
        // while a transition is pending or a native pointer exit may be missed.
        if (transitionPending && !_toolbarTransitionTimer.IsRunning)
            _toolbarTransitionTimer.Start();
        else if (!transitionPending && _toolbarTransitionTimer.IsRunning)
            _toolbarTransitionTimer.Stop();
    }

    private void SyncToolbarPointerExit(bool reconcileOpenToolbar = false)
    {
        var canKeepToolbarOpen = _toolbarState.IsExpanded &&
            (reconcileOpenToolbar || _hoverTracker.IsPointerOver || _toolbarState.GetRemainingCollapseDelay(_clock.Elapsed).HasValue);
        if ((!_hoverTracker.IsPointerOver && !canKeepToolbarOpen) || !TryGetSidebarPointer(out var pointer))
            return;

        // WebView2 or a child popup can receive the next move without a WinUI exit.
        // Reconcile an already open toolbar. Opening remains event-driven.
        if (_hoverTracker.IsPointerOnTrigger && !ContainsPointer(_toolbarTrigger, pointer))
            _hoverTracker.ExitTrigger();
        if (canKeepToolbarOpen && IsToolbarLogicallyOpen && ContainsPointer(TopBarContainer, pointer))
            _hoverTracker.EnterToolbar();
        else
            _hoverTracker.ExitToolbar();
    }

    private bool TryGetSidebarPointer(out Windows.Foundation.Point pointer)
    {
        pointer = default;
        if (_sidebarWindowHandle == IntPtr.Zero ||
            XamlRoot is not { RasterizationScale: > 0 } root ||
            !GetCursorPos(out var screen))
            return false;

        var origin = new ToolbarNativePoint();
        if (!ClientToScreen(_sidebarWindowHandle, ref origin)) return false;
        pointer = new Windows.Foundation.Point(
            (screen.X - (double)origin.X) / root.RasterizationScale,
            (screen.Y - (double)origin.Y) / root.RasterizationScale);
        return true;
    }

    private static bool ContainsPointer(FrameworkElement? element, Windows.Foundation.Point point)
    {
        if (element is not { IsLoaded: true, Visibility: Visibility.Visible, ActualWidth: > 0, ActualHeight: > 0 })
            return false;
        try
        {
            var bounds = element.TransformToVisual(null).TransformBounds(
                new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
            return bounds.Contains(point);
        }
        catch (COMException)
        {
            // The native popup may be torn down between pointer polling and layout.
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ToolbarNativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out ToolbarNativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr window, ref ToolbarNativePoint point);

    private bool HasActivePage()
    {
        var active = _tabs.ActiveTab;
        return active is not null && (!string.IsNullOrWhiteSpace(active.Url) || _loadingTabs.Contains(active.Id));
    }

    private void ApplyToolbarVisibility(bool isExpanded)
    {
        if (!ToolbarPopup.IsOpen && _toolbarVisualPhase != SidebarBrowserToolbarVisualPhase.Closed)
        {
            StopToolbarAnimation();
            ResetToolbarVisuals();
            _toolbarVisualPhase = SidebarBrowserToolbarVisualPhase.Closed;
        }

        // The windowed popup receives input before the WebView's native surface.
        var visible = !_closed && _isPaneActive && isExpanded && _pendingBrowserDialogs == 0 &&
                      BrowserLayer.ActualWidth > 0 && BrowserLayer.ActualHeight > 0;
        var hideImmediately = _closed || !_isPaneActive || _pendingBrowserDialogs > 0 ||
                              BrowserLayer.ActualWidth <= 0 || BrowserLayer.ActualHeight <= 0;
        var previousPhase = _toolbarVisualPhase;
        var needsAnimationCheck = !hideImmediately &&
                                  !(previousPhase == SidebarBrowserToolbarVisualPhase.Open && visible) &&
                                  !(previousPhase == SidebarBrowserToolbarVisualPhase.Closed && !visible);
        var animationsEnabled = needsAnimationCheck && AreSystemAnimationsEnabled();

        switch (SidebarBrowserToolbarState.ResolveTransitionAction(
                    previousPhase,
                    visible,
                    hideImmediately,
                    animationsEnabled))
        {
            case SidebarBrowserToolbarTransitionAction.AnimateOpen:
                StartToolbarEntranceAnimation(previousPhase);
                break;
            case SidebarBrowserToolbarTransitionAction.ShowImmediate:
                ShowToolbarImmediate();
                break;
            case SidebarBrowserToolbarTransitionAction.AnimateClose:
                StartToolbarExitAnimation();
                break;
            case SidebarBrowserToolbarTransitionAction.HideImmediate:
                HideToolbarImmediate();
                break;
            default:
                if (!visible && previousPhase == SidebarBrowserToolbarVisualPhase.Closed && ToolbarPopup.IsOpen)
                    HideToolbarImmediate();
                break;
        }
    }

    private bool AreSystemAnimationsEnabled()
    {
        try
        {
            return _uiSettings.AnimationsEnabled;
        }
        catch
        {
            return false;
        }
    }

    private void StartToolbarEntranceAnimation(SidebarBrowserToolbarVisualPhase previousPhase)
    {
        // Capture live animated properties before Stop() reverts them to local values.
        TopBarContainer.Measure(new Windows.Foundation.Size(TopBarContainer.Width, BrowserLayer.ActualHeight));
        var motion = SidebarTopSlide.Resolve(TopBarContainer.DesiredSize.Height, BrowserLayer.ActualHeight,
            TopBarOverlayTransform.Y, opening: true, fromClosed: previousPhase == SidebarBrowserToolbarVisualPhase.Closed);
        var generation = StopToolbarAnimation();

        _toolbarVisualPhase = SidebarBrowserToolbarVisualPhase.Opening;
        TopBarOverlayTransform.Y = motion.From;
        if (previousPhase == SidebarBrowserToolbarVisualPhase.Closed)
        {
            // Open invisibly to lay out the popup and sample the viewport before revealing it.
            _toolbarEntrancePreparing = true;
            TopBarContainer.IsHitTestVisible = false;
            TopBarOverlay.Opacity = 0;
            if (!ToolbarPopup.IsOpen) ToolbarPopup.IsOpen = true;
            _ = RevealToolbarWhenBackdropReadyAsync(motion, generation);
            return;
        }

        BeginToolbarEntrance(motion, generation);
    }

    private async Task RevealToolbarWhenBackdropReadyAsync(SidebarTopSlide motion, long generation)
    {
        await WaitForToolbarBlurAsync(generation);
        if (_closed || generation != _toolbarAnimationGeneration ||
            _toolbarVisualPhase != SidebarBrowserToolbarVisualPhase.Opening || !ToolbarPopup.IsOpen)
            return;

        // Layout can change the popup height while its first backdrop is being prepared.
        motion = SidebarTopSlide.Resolve(TopBarOverlay.ActualHeight, BrowserLayer.ActualHeight,
            motion.From, opening: true, fromClosed: true);
        BeginToolbarEntrance(motion, generation);
    }

    private void BeginToolbarEntrance(SidebarTopSlide motion, long generation)
    {
        _toolbarEntrancePreparing = false;
        TopBarContainer.IsHitTestVisible = true;
        TopBarOverlayTransform.Y = motion.From;
        StartToolbarStoryboard(
            motion,
            SidebarTopSlide.EntranceDuration,
            EasingMode.EaseOut,
            generation,
            isClosing: false);
        TopBarOverlay.Opacity = 1;
        CompleteToolbarKeyboardReveal();
    }

    private void StartToolbarExitAnimation()
    {
        if (_toolbarEntrancePreparing)
        {
            HideToolbarImmediate();
            return;
        }

        // Capture live animated properties before Stop() reverts them to local values.
        var motion = SidebarTopSlide.Resolve(TopBarContainer.ActualHeight, BrowserLayer.ActualHeight,
            TopBarOverlayTransform.Y, opening: false);
        var generation = StopToolbarAnimation();

        _toolbarVisualPhase = SidebarBrowserToolbarVisualPhase.Closing;
        TopBarContainer.IsHitTestVisible = false;
        ClearClosingToolbarInputState();
        if (_closed ||
            generation != _toolbarAnimationGeneration ||
            _toolbarVisualPhase != SidebarBrowserToolbarVisualPhase.Closing)
        {
            return;
        }
        TopBarOverlayTransform.Y = motion.From;

        StartToolbarStoryboard(
            motion,
            SidebarTopSlide.ExitDuration,
            EasingMode.EaseIn,
            generation,
            isClosing: true);
    }

    private void StartToolbarStoryboard(
        SidebarTopSlide motion,
        TimeSpan durationSpan,
        EasingMode easingMode,
        long generation,
        bool isClosing)
    {
        var duration = new Duration(durationSpan);

        var slide = new DoubleAnimation
        {
            From = motion.From,
            To = motion.To,
            Duration = duration,
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = easingMode }
        };
        Storyboard.SetTarget(slide, TopBarOverlayTransform);
        Storyboard.SetTargetProperty(slide, "Y");

        var storyboard = new Storyboard();
        storyboard.Children.Add(slide);

        EventHandler<object> completed = (sender, _) => CompleteToolbarAnimation(sender, generation, isClosing);
        storyboard.Completed += completed;
        _toolbarAnimationStoryboard = storyboard;
        _toolbarAnimationCompletedHandler = completed;

        try
        {
            storyboard.Begin();
            if (isClosing) _toolbarExitGuardTimer.Start();
        }
        catch (Exception)
        {
            if (isClosing) HideToolbarImmediate();
            else ShowToolbarImmediate();
        }
    }

    private void CompleteToolbarAnimation(object? sender, long generation, bool isClosing)
    {
        if (_closed ||
            generation != _toolbarAnimationGeneration ||
            !ReferenceEquals(sender, _toolbarAnimationStoryboard))
        {
            return;
        }

        if (isClosing)
        {
            if (_toolbarVisualPhase == SidebarBrowserToolbarVisualPhase.Closing)
                HideToolbarImmediate();
            return;
        }

        if (_toolbarVisualPhase != SidebarBrowserToolbarVisualPhase.Opening) return;
        ResetToolbarVisuals();
        StopToolbarAnimation();
        _toolbarVisualPhase = SidebarBrowserToolbarVisualPhase.Open;
    }

    private void ToolbarExitGuardTimer_Tick(DispatcherQueueTimer sender, object args) => UiAsyncEventGuard.RunSafe(() =>
    {
        sender.Stop();
        if (!_closed && _toolbarVisualPhase == SidebarBrowserToolbarVisualPhase.Closing)
            HideToolbarImmediate();
    }, nameof(ToolbarExitGuardTimer_Tick));

    private void ShowToolbarImmediate()
    {
        ResetToolbarVisuals();
        StopToolbarAnimation();
        _toolbarVisualPhase = SidebarBrowserToolbarVisualPhase.Open;
        if (!ToolbarPopup.IsOpen) ToolbarPopup.IsOpen = true;
        CompleteToolbarKeyboardReveal();
    }

    private void HideToolbarImmediate()
    {
        CancelToolbarKeyboardInput();
        ToolbarPopup.IsOpen = false;
        ResetToolbarVisuals();
        StopToolbarAnimation();
        _toolbarVisualPhase = SidebarBrowserToolbarVisualPhase.Closed;
    }

    private void ResetToolbarVisuals()
    {
        _toolbarEntrancePreparing = false;
        TopBarOverlay.Opacity = 1;
        TopBarOverlayTransform.Y = 0.0;
        TopBarContainer.IsHitTestVisible = true;
    }

    private long StopToolbarAnimation()
    {
        var generation = ++_toolbarAnimationGeneration;
        _toolbarExitGuardTimer.Stop();
        if (_toolbarAnimationStoryboard is not { } storyboard) return generation;
        _toolbarAnimationStoryboard = null;
        if (_toolbarAnimationCompletedHandler is { } handler)
        {
            storyboard.Completed -= handler;
            _toolbarAnimationCompletedHandler = null;
        }
        storyboard.Stop();
        return generation;
    }

    private async Task<ContentDialogResult> ShowBrowserDialogAsync(ContentDialog dialog)
    {
        _pendingBrowserDialogs++;
        ApplyToolbarVisibility(_toolbarState.IsExpanded);
        try
        {
            return await GatewayDialog.ShowAsync(dialog);
        }
        finally
        {
            _pendingBrowserDialogs--;
            UpdateToolbarState();
        }
    }

    internal void NotifyHamburgerPointerEntered()
    {
        if (_closed || _hoverTracker.IsPointerOnTrigger) return;
        _hoverTracker.EnterTrigger();
        _toolbarState.ClearManualDismissal();
        UpdateToolbarState();
    }

    internal void NotifyHamburgerPointerExited()
    {
        if (_closed) return;
        if (_hoverTracker.IsPointerOnTrigger || _toolbarState.IsDwellPending)
        {
            _hoverTracker.ExitTrigger();
            UpdateToolbarState();
        }
    }

    internal void ClearHoverState()
    {
        if (_closed) return;
        CancelToolbarKeyboardInput();
        _hoverTracker.Reset();
        _tabPickerController.Reset();
        _tabsPickerCloseTimer.Stop();
        _tabsFlyout.Hide();
        _toolbarState.ResetManualVisibility();
        UpdateToolbarState();
    }

    internal void SetElementSelectionActive(bool active)
    {
        if (_closed) return;
        _tabPickerController.OnElementSelectionChanged(active, _clock.Elapsed);
        UpdateTabsPickerCloseTimer();
    }

    internal void ToggleToolbarFromHeader()
    {
        if (_closed) return;
        var expanded = !IsToolbarLogicallyOpen;
        _toolbarState.SetManualVisibility(expanded);
        if (!expanded) DismissToolbarInput();
        UpdateToolbarState();
    }

    private void DismissToolbarInput()
    {
        CancelToolbarKeyboardInput();
        if (FindBar.Visibility == Visibility.Visible) CloseFindBar();
        MoveFocusOutOfToolbar();
        AddressBox.IsSuggestionListOpen = false;
        _addressBoxFocused = false;
        _hoverTracker.ExitToolbar();
        _openActionFlyout?.Hide();
        _tabsFlyout.Hide();
    }

    private void ClearClosingToolbarInputState()
    {
        CancelToolbarKeyboardInput();
        _hoverTracker.ExitToolbar();
        _addressBoxFocused = false;
        AddressBox.IsSuggestionListOpen = false;
        _openActionFlyout?.Hide();
        _tabsFlyout.Hide();
        if (XamlRoot is not null &&
            FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused &&
            IsDescendantOf(focused, TopBarContainer))
        {
            MoveFocusOutOfToolbar();
        }
    }

    private void MoveFocusOutOfToolbar()
    {
        if (_toolbarTrigger is null || !_toolbarTrigger.Focus(FocusState.Programmatic))
            RootGrid.Focus(FocusState.Programmatic);
    }

    internal void RevealToolbarForInput(bool focusAddressBox = false)
    {
        if (_closed) return;
        _toolbarState.ClearManualDismissal();
        _toolbarTransitionTimer.Stop();
        _toolbarKeyboardReveal.Request(focusAddressBox
            ? SidebarBrowserToolbarFocusTarget.Address
            : SidebarBrowserToolbarFocusTarget.Tabs);
        UpdateToolbarState();
        CompleteToolbarKeyboardReveal();
    }

    private void CompleteToolbarKeyboardReveal()
    {
        // Consume once after the popup becomes interactive. A failed Focus() is not
        // an editing lock: only AddressBox_GotFocus can hold the toolbar for editing.
        var target = _toolbarKeyboardReveal.TakeWhenInteractive(!_toolbarEntrancePreparing && IsToolbarLogicallyOpen);
        if (target == SidebarBrowserToolbarFocusTarget.None) return;

        _toolbarState.OnKeyboardInteraction();
        if (target == SidebarBrowserToolbarFocusTarget.Address)
        {
            if (AddressBox.Focus(FocusState.Keyboard))
            {
                AddressBox.UpdateLayout();
                FindVisualChild<TextBox>(AddressBox)?.SelectAll();
            }
        }
        else
        {
            TabsButton.Focus(FocusState.Keyboard);
        }
        DispatcherQueue.TryEnqueue(() => UpdateToolbarState());
    }

    private void CancelToolbarKeyboardInput()
    {
        _toolbarKeyboardReveal.Cancel();
        _toolbarKeyboardInputTarget = null;
    }

    private void TopBarOverlay_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!IsToolbarLogicallyOpen) return;
        _hoverTracker.EnterToolbar();
        UpdateToolbarState();
    }

    private void TopBarOverlay_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!IsToolbarLogicallyOpen) return;
        if (_toolbarState.IsExpanded && !_hoverTracker.IsPointerInToolbar)
        {
            _hoverTracker.EnterToolbar();
            UpdateToolbarState();
        }
    }

    private void TopBarOverlay_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _hoverTracker.ExitToolbar();
        UpdateToolbarState();
    }

    private void OnFlyoutStateChanged(bool isOpen)
    {
        if (isOpen)
        {
            UpdateToolbarState();
            return;
        }

        // Closing may restore focus to the button and swallow the popup's final PointerExited.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed) return;
            SyncToolbarPointerExit(reconcileOpenToolbar: true);
            UpdateToolbarState();
        });
    }

    private void AddressBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (!IsToolbarLogicallyOpen)
        {
            MoveFocusOutOfToolbar();
            return;
        }
        _addressBoxFocused = true;
        UpdateToolbarState();
    }

    private void AddressBox_LostFocus(object sender, RoutedEventArgs e)
    {
        _addressBoxFocused = false;
        DispatcherQueue.TryEnqueue(() => UpdateToolbarState());
    }

    private void ToolbarInput_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!IsToolbarLogicallyOpen) return;

        // ButtonBase can handle the routed event before it bubbles here; a click on an
        // already keyboard-focused button may not generate a new focus event at all.
        var isMouse = e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse;
        CancelToolbarKeyboardInput();
        _toolbarState.OnPointerInteraction(releaseManualReveal: isMouse);
        if (isMouse && ReferenceEquals(sender, TopBarContainer))
            _hoverTracker.EnterToolbar();
        if (ReferenceEquals(sender, _tabsFlyoutRoot))
            SyncTabsPickerKeyboardFocus();
        UpdateToolbarState();
    }

    private void ToolbarInput_GettingFocus(UIElement sender, GettingFocusEventArgs e)
    {
        if (e.FocusState == FocusState.Keyboard &&
            e.InputDevice is FocusInputDeviceKind.Keyboard or FocusInputDeviceKind.GameController)
            _toolbarState.OnKeyboardInteraction();
    }

    private void ToolbarInput_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!IsToolbarLogicallyOpen ||
            e.Key is VirtualKey.None or VirtualKey.Control or VirtualKey.Shift or VirtualKey.Menu or
                VirtualKey.LeftWindows or VirtualKey.RightWindows ||
            sender is not FrameworkElement scope || GetFocusWithin(scope) is not { } focused)
            return;

        // Space/Enter can invoke the same button without any focus transition,
        // including when WinUI left its FocusState as Pointer after a click.
        _toolbarKeyboardInputTarget = new(focused);
        _toolbarState.OnKeyboardInteraction();
        if (ReferenceEquals(scope, _tabsFlyoutRoot))
            SyncTabsPickerKeyboardFocus();
        UpdateToolbarState();
    }

    private bool HasKeyboardFocusWithin(FrameworkElement scope)
        => GetFocusWithin(scope) is { } focused &&
           _toolbarState.ShouldRetainKeyboardFocus(focused.FocusState == FocusState.Keyboard,
               _toolbarKeyboardInputTarget?.TryGetTarget(out var keyboardTarget) == true &&
               ReferenceEquals(focused, keyboardTarget));

    private static UIElement? GetFocusWithin(FrameworkElement scope)
        => scope.XamlRoot is { } root &&
           FocusManager.GetFocusedElement(root) is UIElement focused &&
           IsDescendantOf(focused, scope) ? focused : null;

    private void TopBarContainer_GotFocus(object sender, RoutedEventArgs e)
    {
        if (!IsToolbarLogicallyOpen)
        {
            MoveFocusOutOfToolbar();
            return;
        }
        UpdateToolbarState();
    }

    private void TopBarContainer_LostFocus(object sender, RoutedEventArgs e)
        => DispatcherQueue.TryEnqueue(() => UpdateToolbarState());

    private static bool IsDescendantOf(DependencyObject element, DependencyObject ancestor)
    {
        for (var current = element; current is not null; current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor)) return true;
        }
        return false;
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.ToolbarPinnedByDefault = PinButton.IsChecked == true;
        PersistSettings();
        UpdateToolbarState();
    }

    private void TabsButton_Click(object sender, RoutedEventArgs e)
    {
        var action = _tabPickerController.OnButtonInvoked();
        _tabsPickerCloseTimer.Stop();
        if (action == SidebarBrowserTabPickerAction.Close)
        {
            _tabsFlyout.Hide();
            return;
        }

        ShowTabsFlyout(transientHover: false);
    }

    private void TabsButton_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_closed || !IsToolbarLogicallyOpen)
            return;

        var isMouse = e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse;
        if (_tabPickerController.OnButtonPointerEntered(isMouse) == SidebarBrowserTabPickerAction.OpenTransient)
            ShowTabsFlyout(transientHover: true);
        UpdateTabsPickerCloseTimer();
    }

    private void TabsButton_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_closed) return;
        _tabPickerController.OnButtonPointerExited(_clock.Elapsed);
        UpdateTabsPickerCloseTimer();
    }

    private void TabsFlyoutRoot_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _tabPickerController.OnListPointerEntered();
        UpdateTabsPickerCloseTimer();
    }

    private void TabsFlyoutRoot_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_tabPickerController.IsOpen && !_tabPickerController.IsPointerInList)
        {
            _tabPickerController.OnListPointerEntered();
            UpdateTabsPickerCloseTimer();
        }
    }

    private void TabsFlyoutRoot_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_closed) return;
        _tabPickerController.OnListPointerExited(_clock.Elapsed);
        UpdateTabsPickerCloseTimer();
    }

    private void TabsFlyoutRoot_GotFocus(object sender, RoutedEventArgs e)
        => SyncTabsPickerKeyboardFocus();

    private void TabsFlyoutRoot_LostFocus(object sender, RoutedEventArgs e)
        => DispatcherQueue.TryEnqueue(SyncTabsPickerKeyboardFocus);

    private void SyncTabsPickerKeyboardFocus()
    {
        if (_closed || !_tabsFlyout.IsOpen) return;
        _tabPickerController.OnListFocusChanged(HasKeyboardFocusWithin(_tabsFlyoutRoot), _clock.Elapsed);
        UpdateTabsPickerCloseTimer();
    }

    private void UpdateTabsPickerCloseTimer()
    {
        // Keep sampling while a hover-open list is visible. Like the toolbar itself,
        // a transition from the list to WebView2 can miss a routed exit event.
        var shouldPoll = !_closed && _tabsFlyout.IsOpen && _tabPickerController.NeedsPointerReconciliation;
        if (shouldPoll && !_tabsPickerCloseTimer.IsRunning)
            _tabsPickerCloseTimer.Start();
        else if (!shouldPoll && _tabsPickerCloseTimer.IsRunning)
            _tabsPickerCloseTimer.Stop();
    }

    private void TabsFlyoutRoot_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            _tabsPickerCloseTimer.Stop();
            _tabsFlyout.Hide();
            _toolbarState.OnKeyboardInteraction();
            TabsButton.Focus(FocusState.Keyboard);
        }
    }

    private void TabsPickerCloseTimer_Tick(DispatcherQueueTimer sender, object args) => UiAsyncEventGuard.RunSafe(() =>
    {
        if (_closed || !_tabsFlyout.IsOpen)
        {
            sender.Stop();
            return;
        }

        SyncTabsPickerPointerPosition();
        if (_tabPickerController.ShouldCloseOnTick(_clock.Elapsed))
        {
            sender.Stop();
            _tabsFlyout.Hide();
        }
    }, nameof(TabsPickerCloseTimer_Tick));

    private void SyncTabsPickerPointerPosition()
    {
        if (!TryGetSidebarPointer(out var pointer)) return;
        _tabPickerController.ReconcilePointer(
            ContainsPointer(TabsButton, pointer),
            ContainsPointer(_tabsFlyoutRoot, pointer),
            _clock.Elapsed);
    }

    private void ShowTabsFlyout(bool transientHover)
    {
        RebuildTabsFlyout();
        if (!_tabsFlyout.IsOpen)
        {
            _tabsFlyout.ShowAt(TabsButton, new FlyoutShowOptions
            {
                Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
                ShowMode = transientHover ? FlyoutShowMode.Transient : FlyoutShowMode.Standard
            });
        }
    }

    private void RebuildTabsFlyout()
    {
        _tabsFlyoutRoot.Children.Clear();

        var newTabButton = new Button
        {
            Content = "＋ 新建标签页",
            IsEnabled = _tabs.Tabs.Count < SidebarBrowserTabStore.MaxTabs,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(8, 6, 8, 6)
        };
        AutomationProperties.SetAutomationId(newTabButton, "SidebarBrowserNewTabFlyoutButton");
        newTabButton.Click += (_, _) =>
        {
            _tabsFlyout.Hide();
            CreateTab();
        };
        _tabsFlyoutRoot.Children.Add(newTabButton);

        if (Application.Current?.Resources.TryGetValue("DividerStrokeColorDefaultBrush", out var dividerRaw) == true &&
            dividerRaw is Brush dividerBrush)
        {
            _tabsFlyoutRoot.Children.Add(new Border { Height = 1, Background = dividerBrush });
        }
        else
        {
            _tabsFlyoutRoot.Children.Add(new Border { Height = 1, Opacity = 0.16 });
        }

        var listPanel = new StackPanel { Spacing = 2 };
        foreach (var tab in _tabs.Tabs)
        {
            var isActive = string.Equals(tab.Id, _tabs.ActiveTabId, StringComparison.Ordinal);
            var title = SidebarBrowserTabPickerController.FormatTabListTitle(tab);

            var rowGrid = new Grid { ColumnSpacing = 4 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titlePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            if (isActive)
            {
                titlePanel.Children.Add(new TextBlock
                {
                    Text = "●",
                    FontSize = 10,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            titlePanel.Children.Add(new TextBlock
            {
                Text = title,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center
            });

            var activateButton = new Button
            {
                Content = titlePanel,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 6, 8, 6),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0)
            };
            var tooltip = string.IsNullOrWhiteSpace(tab.Url) ? title : $"{title}\n{tab.Url}";
            ToolTipService.SetToolTip(activateButton, tooltip);
            AutomationProperties.SetName(activateButton, isActive ? $"当前标签：{title}" : $"切换到标签：{title}");
            var capturedId = tab.Id;
            activateButton.Click += (_, _) =>
            {
                _tabsFlyout.Hide();
                ActivateTab(capturedId);
            };
            Grid.SetColumn(activateButton, 0);
            rowGrid.Children.Add(activateButton);

            var closeButton = new Button
            {
                Content = "×",
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(closeButton, "关闭标签");
            AutomationProperties.SetName(closeButton, $"关闭标签：{title}");
            closeButton.Click += (_, _) => CloseTab(capturedId);
            Grid.SetColumn(closeButton, 1);
            rowGrid.Children.Add(closeButton);

            listPanel.Children.Add(rowGrid);
        }

        var scrollViewer = new ScrollViewer
        {
            MaxHeight = 280,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = listPanel
        };
        _tabsFlyoutRoot.Children.Add(scrollViewer);
    }

    private void UpdateTabsButtonPresentation()
    {
        if (_closed || TabsButton is null || TabsButtonTitleText is null)
            return;

        var active = _tabs.ActiveTab;
        var title = SidebarBrowserTabPickerController.FormatCollapsedTabTitle(active);
        TabsButtonTitleText.Text = title;
        var accessible = SidebarBrowserTabPickerController.FormatCollapsedAccessibleName(active, _tabs.Tabs.Count);
        TabsButton.AutomationPropertiesNameFallback(accessible);
        var tip = active is not null && !string.IsNullOrWhiteSpace(active.Url)
            ? $"{title}\n{active.Url}"
            : title;
        ToolTipService.SetToolTip(TabsButton, tip);
    }

    private void CreateTab(string? url = null, string? title = null)
    {
        if (!_tabs.TryCreateTab(out var tab, url, title))
        {
            ShowStatus($"最多可同时打开 {SidebarBrowserTabStore.MaxTabs} 个标签页。", isError: true);
            return;
        }

        SwitchToTab(tab!.Id);
        PersistSession();
        if (!string.IsNullOrWhiteSpace(url)) _ = NavigateTabAsync(tab.Id, url);
    }

    private void ActivateTab(string tabId)
    {
        if (!_tabs.TryActivate(tabId)) return;
        SwitchToTab(tabId);
        PersistSession();
        var tab = _tabs.ActiveTab;
        if (tab is not null && !string.IsNullOrWhiteSpace(tab.Url))
            _ = NavigateTabAsync(tab.Id, tab.Url);
    }

    private void SwitchToTab(string tabId)
    {
        ClearToolbarBlur();
        _progressCheckCoordinator?.OnTabActivated(tabId);
        foreach (var (id, webView) in _webViews)
        {
            webView.Visibility = string.Equals(id, tabId, StringComparison.Ordinal)
                ? Visibility.Visible
                : Visibility.Collapsed;
            UpdateWebViewMemoryTarget(id, webView);
        }

        var active = _tabs.ActiveTab;
        if (active is null) return;
        AddressBox.Text = active.Url;
        UpdateTabsButtonPresentation();
        UpdateZoomResetButton();
        UpdateNavigationButtons(active.Id);
        UpdateFavoriteButton(active.Url);
        UpdateHomeButton();
        UpdateQuickStartVisibility(active);
        UpdateLoadProgress();
        UpdateToolbarState();
        RebuildTabsFlyout();
    }

    private void CloseTab(string tabId)
    {
        if (!_tabs.TryClose(tabId, out _)) return;
        _progressCheckCoordinator?.OnTabClosed(tabId);
        _tabDocumentGenerations.Remove(tabId);
        if (_webViews.Remove(tabId, out var webView))
            ReleaseWebView(webView);
        _webViewInitializations.Remove(tabId);
        _loadingTabs.Remove(tabId);

        if (_tabs.Tabs.Count == 0) _tabs.TryCreateTab(out _);
        if (_tabs.ActiveTab is { } active) SwitchToTab(active.Id);
        PersistSession();
    }

    private void RestoreTabs(IEnumerable<SidebarBrowserTab> tabs, string? activeTabId)
    {
        _progressCheckCoordinator?.OnTabsReset();
        _tabDocumentGenerations.Clear();
        foreach (var webView in _webViews.Values.ToArray())
            ReleaseWebView(webView);
        _webViews.Clear();
        _webViewDefaultUserAgents.Clear();
        _webViewInitializations.Clear();
        _loadingTabs.Clear();

        var restored = SidebarBrowserTabStore.Restore(tabs, activeTabId);
        var restoredActive = restored.Tabs.FirstOrDefault(tab => tab.Id == restored.ActiveTabId);
        _tabs = SidebarBrowserTabStore.Restore(Array.Empty<SidebarBrowserTab>(), null);
        string? newActiveTabId = null;
        foreach (var tab in restored.Tabs)
        {
            if (!_tabs.TryCreateTab(out var created, tab.Url, tab.Title, activate: false) || created is null) break;
            _tabs.TryUpdateTab(created.Id, isPinned: tab.IsPinned);
            if (tab.Id == restoredActive?.Id) newActiveTabId = created.Id;
        }
        if (newActiveTabId is not null) _tabs.TryActivate(newActiveTabId);
        if (_tabs.ActiveTab is null) _tabs.TryCreateTab(out _);
        if (_tabs.ActiveTab is { } current) SwitchToTab(current.Id);
    }

    private async Task LoadSettingsAsync()
    {
        if (_settingsLoaded || _settingsLoadInFlight || _closed) return;
        _settingsLoadInFlight = true;
        try
        {
            if (_loadSettings is not null)
                _settings = SidebarBrowserSettings.FromJson(await _loadSettings());
            _settingsLoaded = true;
        }
        catch (Exception)
        {
            ShowStatus("未能读取浏览器设置。当前会话将使用默认浏览器设置。", isError: true);
            _settingsLoaded = true;
        }
        finally
        {
            _settingsLoadInFlight = false;
            if (!_closed)
            {
                UpdateViewModeButtons();
                UpdateZoomResetButton();
            }
        }
    }

    private void PersistSettings() => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_closed || _saveSettings is null) return;
        _settingsSavePending = true;
        if (_settingsSaveInFlight) return;

        _settingsSaveInFlight = true;
        try
        {
            while (_settingsSavePending && !_closed)
            {
                _settingsSavePending = false;
                await _saveSettings(_settings.ToJson());
            }
            if (_settingsSaveFailed && !_closed)
            {
                _settingsSaveFailed = false;
                StatusRetryButton.Visibility = Visibility.Collapsed;
                if (StatusText.Text == "浏览器设置未能保存。当前页面设置仍保留在本次会话中，请重试。")
                    ShowStatus("浏览器设置已保存。", isError: false);
            }
        }
        catch (Exception)
        {
            _settingsSavePending = false;
            _settingsSaveFailed = true;
            StatusRetryButton.Visibility = Visibility.Visible;
            ShowStatus("浏览器设置未能保存。当前页面设置仍保留在本次会话中，请重试。", isError: true);
        }
        finally
        {
            _settingsSaveInFlight = false;
        }
    }, nameof(PersistSettings), _ => ShowStatus("浏览器设置未能保存，请重试。", isError: true));

    private void PersistSession()
    {
        _settings.RecentTabs = _tabs.Tabs.ToList();
        _settings.RecentActiveTabId = _tabs.ActiveTabId;
        PersistSettings();
    }

    private async Task NavigateCurrentAsync(string input)
    {
        var tab = _tabs.ActiveTab;
        if (tab is null)
        {
            if (!_tabs.TryCreateTab(out tab) || tab is null) return;
            SwitchToTab(tab.Id);
        }
        await NavigateTabAsync(tab.Id, input);
    }

    private async Task NavigateTabAsync(string tabId, string input)
    {
        if (!SidebarBrowserAddress.TryResolveUserInput(input, _settings.SearchUrlTemplate, out var target) || target is null)
        {
            ShowStatus("请输入 HTTP 或 HTTPS 网址，或输入要搜索的关键词。危险协议、带凭据的网址和反斜杠地址不会被搜索。", isError: true);
            UpdateToolbarState();
            return;
        }

        if (!_tabs.TryUpdateTab(tabId, url: target.AbsoluteUri)) return;
        if (string.Equals(tabId, _tabs.ActiveTabId, StringComparison.Ordinal))
        {
            AddressBox.Text = target.AbsoluteUri;
            UpdateQuickStartVisibility(_tabs.ActiveTab);
        }
        ShowStatus(null);

        var webView = await EnsureWebViewAsync(tabId);
        if (webView?.CoreWebView2 is not { } core || _closed) return;
        try
        {
            if (!string.Equals(core.Source, target.AbsoluteUri, StringComparison.Ordinal))
                core.Navigate(target.AbsoluteUri);
            if (string.Equals(tabId, _tabs.ActiveTabId, StringComparison.Ordinal))
            {
                AddressBox.IsSuggestionListOpen = false;
                RootGrid.Focus(FocusState.Programmatic);
                _addressBoxFocused = false;
                webView.Focus(FocusState.Programmatic);
            }
            PersistSession();
        }
        catch (Exception)
        {
            ShowStatus("浏览器暂时无法打开此网页，请重试。", isError: true);
        }
    }

    private Task<WebView2?> EnsureWebViewAsync(string tabId)
    {
        if (_webViews.TryGetValue(tabId, out var existing) && existing.CoreWebView2 is not null)
            return Task.FromResult<WebView2?>(existing);
        if (_webViewInitializations.TryGetValue(tabId, out var pending))
            return AwaitInitializationAsync(pending, tabId);

        var initialization = CreateWebViewAsync(tabId);
        _webViewInitializations[tabId] = initialization;
        return AwaitInitializationAsync(initialization, tabId);
    }

    private async Task<WebView2?> AwaitInitializationAsync(Task initialization, string tabId)
    {
        await initialization;
        return _webViews.TryGetValue(tabId, out var webView) ? webView : null;
    }

    private async Task CreateWebViewAsync(string tabId)
    {
        if (_closed || _profilePath is null) return;
        WebView2? webView = null;
        try
        {
            var environment = await GetEnvironmentAsync();
            if (_closed || !_tabs.Tabs.Any(tab => tab.Id == tabId)) return;

            webView = new WebView2
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Visibility = string.Equals(tabId, _tabs.ActiveTabId, StringComparison.Ordinal)
                    ? Visibility.Visible
                    : Visibility.Collapsed
            };
            _webViews[tabId] = webView;
            AutomationProperties.SetName(webView, "网页内容");
            AutomationProperties.SetAutomationId(webView, "SidebarBrowserWebView_" + tabId);
            webView.KeyDown += WebView_KeyDown;
            webView.PreviewKeyDown += WebView_KeyDown;
            AddKeyboardAccelerator(webView, VirtualKey.L, FocusAddressBox);
            AddKeyboardAccelerator(webView, VirtualKey.F, OpenFindBar);
            AddKeyboardAccelerator(webView, VirtualKey.Escape, CollapseFromEscape, VirtualKeyModifiers.None);
            AddZoomKeyboardAccelerators(webView);
            BrowserHost.Children.Add(webView);

            await webView.EnsureCoreWebView2Async(environment);
            if (_closed || !_tabs.Tabs.Any(tab => tab.Id == tabId))
            {
                if (_webViews.TryGetValue(tabId, out var stale) && stale == webView)
                {
                    _webViews.Remove(tabId);
                    ReleaseWebView(webView);
                }
                return;
            }
            if (!_webViews.TryGetValue(tabId, out var current) || current != webView) return;

            var core = webView.CoreWebView2;
            UpdateWebViewMemoryTarget(tabId, webView);
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsWebMessageEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            CaptureDefaultUserAgent(webView, core);
            if (_settings.UseMobileUserAgent)
                core.Settings.UserAgent = CreateMobileUserAgent(environment.BrowserVersionString);

            var detachHandlers = new List<Action>();
            _webViewEventDetachers[webView] = detachHandlers;

            Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2NavigationStartingEventArgs> navigationStartingHandler =
                (_, args) => OnNavigationStarting(tabId, args);
            detachHandlers.Add(() => core.NavigationStarting -= navigationStartingHandler);
            core.NavigationStarting += navigationStartingHandler;

            Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2NavigationStartingEventArgs> frameNavigationStartingHandler = (_, args) =>
            {
                if (args.Uri is not ("about:blank" or "about:srcdoc") &&
                    !SidebarBrowserAddress.IsWebAddress(args.Uri)) args.Cancel = true;
            };
            detachHandlers.Add(() => core.FrameNavigationStarting -= frameNavigationStartingHandler);
            core.FrameNavigationStarting += frameNavigationStartingHandler;

            Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2NavigationCompletedEventArgs> navigationCompletedHandler =
                (_, args) => OnNavigationCompleted(tabId, core, args);
            detachHandlers.Add(() => core.NavigationCompleted -= navigationCompletedHandler);
            core.NavigationCompleted += navigationCompletedHandler;

            Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2SourceChangedEventArgs> sourceChangedHandler =
                (_, _) => OnSourceChanged(tabId, core);
            detachHandlers.Add(() => core.SourceChanged -= sourceChangedHandler);
            core.SourceChanged += sourceChangedHandler;

            Windows.Foundation.TypedEventHandler<CoreWebView2, object> historyChangedHandler = (_, _) => OnHistoryChanged(tabId, core);
            detachHandlers.Add(() => core.HistoryChanged -= historyChangedHandler);
            core.HistoryChanged += historyChangedHandler;

            Windows.Foundation.TypedEventHandler<CoreWebView2, object> documentTitleChangedHandler = (_, _) => OnTitleChanged(tabId, core);
            detachHandlers.Add(() => core.DocumentTitleChanged -= documentTitleChangedHandler);
            core.DocumentTitleChanged += documentTitleChangedHandler;

            Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2DOMContentLoadedEventArgs> domContentLoadedHandler =
                (_, _) => OnDOMContentLoaded(tabId, core);
            detachHandlers.Add(() => core.DOMContentLoaded -= domContentLoadedHandler);
            core.DOMContentLoaded += domContentLoadedHandler;

            Windows.Foundation.TypedEventHandler<CoreWebView2Find, object> findMatchCountChangedHandler = (_, _) =>
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_webViewEventDetachers.ContainsKey(webView)) UpdateFindMatchText(core);
                });
            detachHandlers.Add(() => core.Find.MatchCountChanged -= findMatchCountChangedHandler);
            core.Find.MatchCountChanged += findMatchCountChangedHandler;

            Windows.Foundation.TypedEventHandler<CoreWebView2Find, object> findActiveMatchIndexChangedHandler = (_, _) =>
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_webViewEventDetachers.ContainsKey(webView)) UpdateFindMatchText(core);
                });
            detachHandlers.Add(() => core.Find.ActiveMatchIndexChanged -= findActiveMatchIndexChangedHandler);
            core.Find.ActiveMatchIndexChanged += findActiveMatchIndexChangedHandler;

            Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2NewWindowRequestedEventArgs> newWindowRequestedHandler =
                (_, args) => OnNewWindowRequested(tabId, args);
            detachHandlers.Add(() => core.NewWindowRequested -= newWindowRequestedHandler);
            core.NewWindowRequested += newWindowRequestedHandler;

            Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2LaunchingExternalUriSchemeEventArgs> launchingExternalUriSchemeHandler =
                (_, args) => args.Cancel = true;
            detachHandlers.Add(() => core.LaunchingExternalUriScheme -= launchingExternalUriSchemeHandler);
            core.LaunchingExternalUriScheme += launchingExternalUriSchemeHandler;

            Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2ProcessFailedEventArgs> processFailedHandler =
                (_, args) => OnProcessFailed(tabId, webView, args);
            detachHandlers.Add(() => core.ProcessFailed -= processFailedHandler);
            core.ProcessFailed += processFailedHandler;
        }
        catch (Exception)
        {
            if (_environmentTask?.IsFaulted == true || _environmentTask?.IsCanceled == true)
                _environmentTask = null;
            if (webView is not null &&
                _webViews.TryGetValue(tabId, out var current) &&
                current == webView)
            {
                _webViews.Remove(tabId);
                ReleaseWebView(webView);
            }
            if (!_closed) ShowStatus("无法启动网页浏览器。请确认 Microsoft Edge WebView2 Runtime 已安装，然后重试。", isError: true);
        }
        finally
        {
            _webViewInitializations.Remove(tabId);
        }
    }

    private void UpdateWebViewMemoryTarget(string tabId, WebView2 webView)
    {
        try
        {
            if (webView.CoreWebView2 is not { } core) return;

            // Low is a working-set hint, not suspension: hidden tabs keep their live
            // document and network connections, and restore Normal as soon as shown.
            var target = _isPaneActive && string.Equals(tabId, _tabs.ActiveTabId, StringComparison.Ordinal)
                ? CoreWebView2MemoryUsageTargetLevel.Normal
                : CoreWebView2MemoryUsageTargetLevel.Low;
            if (core.MemoryUsageTargetLevel != target)
                core.MemoryUsageTargetLevel = target;
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or
            InvalidOperationException or NotImplementedException or NotSupportedException)
        {
            // The installed runtime may not support the hint, or the tab may be closing.
        }
    }

    private Task<CoreWebView2Environment> GetEnvironmentAsync()
    {
        if (_environmentTask is not null) return _environmentTask;
        if (string.IsNullOrWhiteSpace(_profilePath))
            throw new InvalidOperationException("The browser profile path has not been initialized.");
        _environmentTask = CreateEnvironmentAsync();
        return _environmentTask;
    }

    private async Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        return await CoreWebView2Environment.CreateWithOptionsAsync(
            null, _profilePath, _environmentOptions);
    }

    private void OnNavigationStarting(string tabId, CoreWebView2NavigationStartingEventArgs args)
    {
        if (!SidebarBrowserAddress.IsWebAddress(args.Uri))
        {
            args.Cancel = true;
            return;
        }

        if (tabId == _tabs.ActiveTabId) ClearToolbarBlur();
        _loadingTabs.Add(tabId);
        IncrementDocumentGeneration(tabId);
        _progressCheckCoordinator?.OnNavigationStarting(tabId);
        _tabs.TryUpdateTab(tabId, url: args.Uri);
        UpdateLoadProgress();
        if (tabId == _tabs.ActiveTabId)
        {
            AddressBox.Text = args.Uri;
            ShowStatus(null);
            UpdateQuickStartVisibility(_tabs.ActiveTab);
        }
        UpdateToolbarState();
        UpdateZoomResetButton();
    }

    private void OnNavigationCompleted(
        string tabId,
        CoreWebView2 core,
        CoreWebView2NavigationCompletedEventArgs args)
    {
        _loadingTabs.Remove(tabId);
        UpdateLoadProgress();
        _progressCheckCoordinator?.OnNavigationCompleted(tabId, args.IsSuccess, core.Source);
        if (!SidebarBrowserAddress.IsWebAddress(core.Source))
        {
            UpdateToolbarState();
            return;
        }

        var title = string.IsNullOrWhiteSpace(core.DocumentTitle) ? core.Source : core.DocumentTitle;
        _tabs.TryUpdateTab(tabId, title, core.Source);
        if (args.IsSuccess)
        {
            _settings.RecordHistory(core.Source, core.DocumentTitle, DateTimeOffset.UtcNow);
            ApplyZoom(core, core.Source);
            PersistSession();
            PersistSettings();
            if (tabId == _tabs.ActiveTabId)
            {
                ShowStatus(null);
                UpdateAddressAndButtons(core);
                UpdateZoomResetButton();
            }
        }
        else if (args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled && tabId == _tabs.ActiveTabId)
        {
            ShowStatus("网页加载失败。请检查网址或网络连接后重试。", isError: true);
        }

        if (tabId == _tabs.ActiveTabId) SwitchToTab(tabId);
        UpdateToolbarState();
    }

    private void OnDOMContentLoaded(string tabId, CoreWebView2 core)
    {
        if (_closed || !SidebarBrowserAddress.IsWebAddress(core.Source))
            return;

        ApplyZoom(core, core.Source);
        if (string.Equals(tabId, _tabs.ActiveTabId, StringComparison.Ordinal))
            UpdateZoomResetButton();
    }

    private void OnSourceChanged(string tabId, CoreWebView2 core)
    {
        _progressCheckCoordinator?.OnSourceChanged(tabId, core.Source);
        if (!SidebarBrowserAddress.IsWebAddress(core.Source)) return;
        _tabs.TryUpdateTab(tabId, url: core.Source);
        if (tabId == _tabs.ActiveTabId)
        {
            if (!_addressBoxFocused) AddressBox.Text = core.Source;
            UpdateAddressAndButtons(core);
            UpdateFavoriteButton(core.Source);
            UpdateQuickStartVisibility(_tabs.ActiveTab);
            UpdateZoomResetButton();
        }
        PersistSession();
    }

    private void OnHistoryChanged(string tabId, CoreWebView2 core)
    {
        if (tabId == _tabs.ActiveTabId) UpdateNavigationButtons(tabId);
    }

    private void OnTitleChanged(string tabId, CoreWebView2 core)
    {
        if (!string.IsNullOrWhiteSpace(core.DocumentTitle))
        {
            _tabs.TryUpdateTab(tabId, title: core.DocumentTitle);
            if (tabId == _tabs.ActiveTabId)
                UpdateTabsButtonPresentation();
            if (_tabsFlyout.IsOpen || tabId == _tabs.ActiveTabId)
                RebuildTabsFlyout();
            PersistSession();
        }
    }

    private void OnProcessFailed(string tabId, WebView2 webView, CoreWebView2ProcessFailedEventArgs args)
    {
        DispatcherQueue.TryEnqueue(() => _progressCheckCoordinator?.OnWebViewProcessFailed(tabId, webView));
        if (args.ProcessFailedKind != CoreWebView2ProcessFailedKind.BrowserProcessExited) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || !_webViews.TryGetValue(tabId, out var current) || current != webView) return;
            _webViews.Remove(tabId);
            _webViewInitializations.Remove(tabId);
            ReleaseWebView(webView);
            if (tabId == _tabs.ActiveTabId) ShowStatus("浏览器已退出。点击刷新以重试。", isError: true);
        });
    }

    private void OnWebViewAccelerator(CoreWebView2AcceleratorKeyPressedEventArgs args)
    {
        if (args.KeyEventKind != CoreWebView2KeyEventKind.KeyDown) return;
        var virtualKey = (VirtualKey)args.VirtualKey;
        var control = (args.KeyEventLParam & (1L << 24)) != 0;

        if (control && virtualKey == VirtualKey.L)
        {
            args.Handled = true;
            DispatcherQueue.TryEnqueue(FocusAddressBox);
        }
        else if (control && virtualKey == VirtualKey.F)
        {
            args.Handled = true;
            DispatcherQueue.TryEnqueue(OpenFindBar);
        }
        else if (virtualKey == VirtualKey.Escape && FindBar.Visibility == Visibility.Visible)
        {
            args.Handled = true;
            DispatcherQueue.TryEnqueue(CloseFindBar);
        }
        else if (virtualKey == VirtualKey.Escape)
        {
            args.Handled = true;
            DispatcherQueue.TryEnqueue(CollapseFromEscape);
        }
    }

    private void WebView_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        var controlDown = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) &
                           Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        var altDown = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) &
                       Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        if (controlDown && e.Key == VirtualKey.L)
        {
            e.Handled = true;
            FocusAddressBox();
        }
        else if (controlDown && e.Key == VirtualKey.F)
        {
            e.Handled = true;
            OpenFindBar();
        }
        else if (TryHandleZoomShortcut((int)e.Key, controlDown, altDown))
        {
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape && FindBar.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            CloseFindBar();
        }
    }

    private void OnNewWindowRequested(
        string sourceTabId,
        CoreWebView2NewWindowRequestedEventArgs args)
    {
        if (!args.IsUserInitiated || !SidebarBrowserAddress.IsWebAddress(args.Uri))
        {
            args.Handled = true;
            return;
        }
        if (!_tabs.TryCreateTab(out var tab, args.Uri, "新标签页") || tab is null)
        {
            args.Handled = true;
            if (sourceTabId == _tabs.ActiveTabId) ShowStatus("标签页已达上限，请先关闭一个标签。", isError: true);
            return;
        }

        SwitchToTab(tab.Id);
        PersistSession();
        var deferral = args.GetDeferral();
        _ = AttachNewWindowAsync(tab.Id, args, deferral);
    }

    private async Task AttachNewWindowAsync(
        string tabId,
        CoreWebView2NewWindowRequestedEventArgs args,
        Windows.Foundation.Deferral deferral)
    {
        try
        {
            var webView = await EnsureWebViewAsync(tabId);
            if (_closed || webView?.CoreWebView2 is not { } core)
            {
                args.Handled = true;
                return;
            }
            args.NewWindow = core;
        }
        catch (Exception)
        {
            args.Handled = true;
            ShowStatus("无法在新标签中打开此网页。", isError: true);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void AddressBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var value = args.ChosenSuggestion as string ?? sender.Text;
        sender.IsSuggestionListOpen = false;
        _addressBoxFocused = false;
        _ = NavigateCurrentAsync(value);
    }

    private void AddressBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || e.Key != VirtualKey.Escape) return;

        UiAsyncEventGuard.RunSafe(() =>
        {
            switch (SidebarBrowserToolbarState.ResolveAddressEscapeAction(
                        AddressBox.IsSuggestionListOpen,
                        IsToolbarLogicallyOpen))
            {
                case SidebarBrowserAddressEscapeAction.CloseSuggestionList:
                    e.Handled = true;
                    AddressBox.IsSuggestionListOpen = false;
                    break;
                case SidebarBrowserAddressEscapeAction.CollapseToolbar:
                    e.Handled = true;
                    CollapseFromEscape();
                    break;
            }
        }, nameof(AddressBox_PreviewKeyDown));
    }

    private void AddressBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;

        e.Handled = true;
        _ = UiAsyncEventGuard.RunSafeAsync(async () =>
        {
            await NavigateCurrentAsync(AddressBox.Text);
            AddressBox.IsSuggestionListOpen = false;
        }, nameof(AddressBox_KeyDown), _ => ShowStatus("无法打开此网页，请检查网址后重试。", isError: true));
    }

    private void AddressBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is string value) sender.Text = value;
    }

    private void AddressBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason is not AutoSuggestionBoxTextChangeReason.UserInput and
            not AutoSuggestionBoxTextChangeReason.ProgrammaticChange) return;
        var query = sender.Text.Trim();
        sender.ItemsSource = string.IsNullOrEmpty(query)
            ? _settings.History.Take(10).Select(entry => entry.Url).ToArray()
            : _settings.History.Where(entry => entry.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                                entry.Url.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Take(10).Select(entry => entry.Url).ToArray();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
        => RunBrowserAction(core => core.GoBack());

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (_tabs.ActiveTab is not { } tab || !_webViews.TryGetValue(tab.Id, out var webView) || webView.CoreWebView2 is not { } core)
        {
            if (_tabs.ActiveTab is { Url.Length: > 0 } current) _ = NavigateTabAsync(current.Id, current.Url);
            return;
        }

        if (_loadingTabs.Contains(tab.Id)) core.Stop();
        else core.Reload();
    }

    private void RunBrowserAction(Action<CoreWebView2> action)
    {
        if (_tabs.ActiveTab is not { } tab || !_webViews.TryGetValue(tab.Id, out var webView) || webView.CoreWebView2 is not { } core)
            return;
        try { action(core); }
        catch (Exception) { ShowStatus("浏览器暂时无法完成操作，请重试。", isError: true); }
    }

    private void UpdateAddressAndButtons(CoreWebView2 core)
    {
        if (!_addressBoxFocused && SidebarBrowserAddress.IsWebAddress(core.Source)) AddressBox.Text = core.Source;
        BackButton.IsEnabled = core.CanGoBack;
        ReloadButton.IsEnabled = true;
        UpdateReloadGlyph();
    }

    private void UpdateNavigationButtons(string tabId)
    {
        if (_webViews.TryGetValue(tabId, out var webView) && webView.CoreWebView2 is { } core && tabId == _tabs.ActiveTabId)
        {
            BackButton.IsEnabled = core.CanGoBack;
            ReloadButton.IsEnabled = true;
            UpdateReloadGlyph();
        }
        else if (tabId == _tabs.ActiveTabId)
        {
            BackButton.IsEnabled = false;
            ReloadButton.IsEnabled = !string.IsNullOrWhiteSpace(_tabs.ActiveTab?.Url);
            UpdateReloadGlyph();
        }
    }

    private void UpdateReloadGlyph()
    {
        var isLoading = _tabs.ActiveTab is { } tab && _loadingTabs.Contains(tab.Id);
        ReloadIcon.Visibility = isLoading ? Visibility.Collapsed : Visibility.Visible;
        StopIcon.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateLoadProgress()
    {
        var isLoading = _tabs.ActiveTab is { } tab && _loadingTabs.Contains(tab.Id);
        LoadProgress.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        ReloadButton.AutomationPropertiesNameFallback(isLoading ? "停止加载" : "刷新网页");
        UpdateReloadGlyph();
    }

    private void ShowStatus(string? message, bool isError = false)
    {
        _statusDismissTimer.Stop();
        _statusIsError = isError;
        StatusText.Text = message ?? string.Empty;
        ToolTipService.SetToolTip(StatusText, message);
        StatusBanner.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        StatusText.Opacity = isError ? 1.0 : 0.8;
        if (!string.IsNullOrWhiteSpace(message) && !isError) _statusDismissTimer.Start();
        UpdateToolbarState();
    }

    private void StatusRetryButton_Click(object sender, RoutedEventArgs e)
        => PersistSettings();

    private void EnsureQuickStartVisible()
    {
        if (_tabs.ActiveTab is null) _tabs.TryCreateTab(out _);
        UpdateQuickStartVisibility(_tabs.ActiveTab);
        UpdateFavoriteButton(string.Empty);
        UpdateZoomResetButton();
        UpdateToolbarState();
    }

    private void UpdateQuickStartVisibility(SidebarBrowserTab? tab)
    {
        var hasPage = tab is not null && !string.IsNullOrWhiteSpace(tab.Url);
        QuickStartOverlay.Visibility = hasPage ? Visibility.Collapsed : Visibility.Visible;
        UpdateToolbarState();
    }

    private void RenderQuickStartCards()
    {
        if (GlobalBookmarkCards is null || _settings is null) return;
        var global = _settings.Bookmarks.Where(bookmark => bookmark.Scope == SidebarBrowserBookmarkScope.Global).ToArray();
        var project = _settings.Bookmarks.Where(bookmark => bookmark.Scope == SidebarBrowserBookmarkScope.Project &&
                                                             string.Equals(bookmark.ProjectId, _currentProjectId, StringComparison.Ordinal)).ToArray();
        RenderBookmarkGroup(GlobalBookmarkCards, global);
        RenderBookmarkGroup(ProjectBookmarkCards, project);
        GlobalBookmarksHeader.Visibility = global.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ProjectBookmarksHeader.Visibility = _currentProjectId is not null && project.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        ProjectBookmarkCards.Visibility = _currentProjectId is not null && project.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        QuickStartEmptyText.Visibility = global.Length + project.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderBookmarkGroup(Grid target, IReadOnlyList<SidebarBrowserBookmark> bookmarks)
    {
        target.Children.Clear();
        target.RowDefinitions.Clear();
        for (var index = 0; index < bookmarks.Count; index++)
        {
            if (index % 2 == 0) target.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var bookmark = bookmarks[index];
            var button = new Button
            {
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(12, 10, 12, 10)
            };
            AutomationProperties.SetName(button, bookmark.Title);
            var content = new StackPanel { Spacing = 3 };
            content.Children.Add(new TextBlock
            {
                Text = bookmark.Title,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            content.Children.Add(new TextBlock
            {
                Text = bookmark.Url,
                FontSize = 11,
                Opacity = 0.7,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            button.Content = content;
            button.Click += (_, _) => _ = NavigateCurrentAsync(bookmark.Url);
            button.ContextFlyout = CreateBookmarkContextFlyout(bookmark);
            Grid.SetRow(button, index / 2);
            Grid.SetColumn(button, index % 2);
            target.Children.Add(button);
        }
    }

    private MenuFlyout CreateBookmarkContextFlyout(SidebarBrowserBookmark bookmark)
    {
        var flyout = new MenuFlyout();
        flyout.Opened += (_, _) => OnFlyoutStateChanged(true);
        flyout.Closed += (_, _) => OnFlyoutStateChanged(false);
        flyout.Items.Add(CreateMenuItem("编辑收藏", (_, _) => _ = EditBookmarkAsync(bookmark)));
        flyout.Items.Add(CreateMenuItem("删除收藏", (_, _) => RemoveBookmark(bookmark)));
        return flyout;
    }

    private void UpdateFavoriteButton(string? url)
    {
        var current = NormalizeWebUrl(url);
        var favorite = current.Length > 0 && _settings.Bookmarks.Any(bookmark =>
            string.Equals(NormalizeWebUrl(bookmark.Url), current, StringComparison.OrdinalIgnoreCase) &&
            (bookmark.Scope == SidebarBrowserBookmarkScope.Global ||
             string.Equals(bookmark.ProjectId, _currentProjectId, StringComparison.Ordinal)));
        FavoriteButton.IsChecked = favorite;
        FavoriteButton.AutomationPropertiesNameFallback(favorite ? "取消收藏当前网页" : "收藏当前网页");
    }

    private void FavoriteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_tabs.ActiveTab is not { } tab || !SidebarBrowserAddress.TryParseWebAddressInput(tab.Url, out var address) || address is null)
        {
            FavoriteButton.IsChecked = false;
            ShowStatus("请先打开一个网页，再添加收藏。", isError: true);
            return;
        }

        var existing = _settings.Bookmarks.FirstOrDefault(bookmark =>
            string.Equals(NormalizeWebUrl(bookmark.Url), address.AbsoluteUri, StringComparison.OrdinalIgnoreCase) &&
            (bookmark.Scope == SidebarBrowserBookmarkScope.Global ||
             string.Equals(bookmark.ProjectId, _currentProjectId, StringComparison.Ordinal)));
        if (existing is not null)
        {
            _settings.Bookmarks.Remove(existing);
            ShowStatus("已取消收藏。", isError: false);
        }
        else
        {
            _settings.Bookmarks.Add(new SidebarBrowserBookmark(
                string.IsNullOrWhiteSpace(tab.Title) ? address.Host : tab.Title,
                address.AbsoluteUri,
                _currentProjectId is null ? SidebarBrowserBookmarkScope.Global : SidebarBrowserBookmarkScope.Project,
                _currentProjectId));
            ShowStatus("已添加到收藏夹。", isError: false);
        }
        UpdateFavoriteButton(address.AbsoluteUri);
        RenderQuickStartCards();
        PersistSettings();
    }

    private async Task EditBookmarkAsync(SidebarBrowserBookmark bookmark)
    {
        var title = new TextBox { Header = "名称", Text = bookmark.Title };
        var url = new TextBox { Header = "网址", Text = bookmark.Url };
        var scope = new ComboBox { Header = "收藏分组", SelectedIndex = bookmark.Scope == SidebarBrowserBookmarkScope.Project ? 1 : 0 };
        scope.Items.Add("全局");
        scope.Items.Add("当前项目");
        scope.IsEnabled = _currentProjectId is not null;
        var stack = new StackPanel { Spacing = 8, Children = { title, url, scope } };
        var dialog = new ContentDialog
        {
            Title = "编辑收藏",
            Content = stack,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            XamlRoot = XamlRoot
        };
        if (await ShowBrowserDialogAsync(dialog) != ContentDialogResult.Primary) return;
        if (!SidebarBrowserAddress.TryParseWebAddressInput(url.Text, out var parsed) || parsed is null)
        {
            ShowStatus("收藏网址必须是有效的 HTTP 或 HTTPS 地址。", isError: true);
            return;
        }

        var index = _settings.Bookmarks.IndexOf(bookmark);
        if (index < 0) return;
        var scopeValue = scope.SelectedIndex == 1 && _currentProjectId is not null
            ? SidebarBrowserBookmarkScope.Project
            : SidebarBrowserBookmarkScope.Global;
        _settings.Bookmarks[index] = bookmark with
        {
            Title = string.IsNullOrWhiteSpace(title.Text) ? parsed.Host : title.Text.Trim(),
            Url = parsed.AbsoluteUri,
            Scope = scopeValue,
            ProjectId = scopeValue == SidebarBrowserBookmarkScope.Project ? _currentProjectId : null
        };
        RenderQuickStartCards();
        UpdateFavoriteButton(_tabs.ActiveTab?.Url);
        PersistSettings();
    }

    private void RemoveBookmark(SidebarBrowserBookmark bookmark)
    {
        _settings.Bookmarks.Remove(bookmark);
        RenderQuickStartCards();
        UpdateFavoriteButton(_tabs.ActiveTab?.Url);
        PersistSettings();
    }

    private void SetCurrentPageAsHomePage()
    {
        var uri = CurrentPageUri();
        if (uri is null)
        {
            ShowStatus("请先打开有效网页，再设置默认主页。", isError: true);
            return;
        }

        if (_currentProjectId is null)
        {
            _settings.HomePageUrl = uri.AbsoluteUri;
            _settings.StartupMode = SidebarBrowserStartupMode.HomePage;
        }
        else
        {
            _settings.ProjectHomePages[_currentProjectId] = uri.AbsoluteUri;
            _settings.ProjectStartupModes[_currentProjectId] = SidebarBrowserStartupMode.HomePage;
        }
        PersistSettings();
        UpdateHomeButton();
        ShowStatus(_currentProjectId is null ? "已将当前网页设为全局默认主页。" : "已将当前网页设为当前项目主页。", isError: false);
    }

    private async Task ShowBrowserSettingsAsync()
    {
        await LoadSettingsAsync();
        var projectMode = false;
        var selectedMode = _settings.StartupMode;
        if (_currentProjectId is not null &&
            _settings.ProjectStartupModes.TryGetValue(_currentProjectId, out var storedProjectMode))
        {
            projectMode = true;
            selectedMode = storedProjectMode;
        }
        var mode = new ComboBox { Header = "启动时打开", MinWidth = 240, SelectedIndex = (int)selectedMode };
        mode.Items.Add("快捷起始页");
        mode.Items.Add("指定主页");
        mode.Items.Add("恢复上次浏览");

        var projectHomePage = _currentProjectId is not null
            ? _settings.ProjectHomePages.GetValueOrDefault(_currentProjectId, string.Empty)
            : string.Empty;
        var homePage = new TextBox
        {
            Header = "主页网址",
            Text = projectMode && selectedMode == SidebarBrowserStartupMode.HomePage
                ? projectHomePage
                : _settings.HomePageUrl,
            PlaceholderText = "https://example.com"
        };
        var searchTemplate = new TextBox
        {
            Header = "搜索网址模板（必须包含 {0}）",
            Text = _settings.SearchUrlTemplate
        };
        var scope = new ComboBox { Header = "设置范围", MinWidth = 240, SelectedIndex = projectMode ? 1 : 0 };
        scope.Items.Add("全局生效");
        scope.Items.Add(_currentProjectId is null ? "仅当前项目生效（未绑定）" : "仅当前项目生效");
        scope.IsEnabled = _currentProjectId is not null;
        var pinByDefault = new ToggleSwitch { Header = "默认固定工具栏", IsOn = _settings.ToolbarPinnedByDefault };
        var stack = new StackPanel { Spacing = 10, Children = { mode, homePage, searchTemplate, scope, pinByDefault } };
        var dialog = new ContentDialog
        {
            Title = "浏览器默认页设置",
            Content = stack,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await ShowBrowserDialogAsync(dialog) != ContentDialogResult.Primary) return;

        var applyToProject = scope.SelectedIndex == 1 && _currentProjectId is not null;
        var requestedMode = (SidebarBrowserStartupMode)Math.Clamp(mode.SelectedIndex, 0, 2);
        Uri? parsedHomePage = null;
        if (requestedMode == SidebarBrowserStartupMode.HomePage &&
            !SidebarBrowserAddress.TryParseWebAddressInput(homePage.Text, out parsedHomePage))
        {
            ShowStatus("主页网址无效。请使用 HTTP 或 HTTPS 地址；原有设置已保留。", isError: true);
            return;
        }
        if (!SidebarBrowserAddress.IsValidSearchUrlTemplate(searchTemplate.Text))
        {
            ShowStatus("搜索网址模板无效。请填写合法的 HTTP 或 HTTPS 模板，并且只包含一个 {0}。原设置已保留。", isError: true);
            return;
        }
        if (applyToProject)
        {
            _settings.ProjectStartupModes[_currentProjectId!] = requestedMode;
            if (requestedMode == SidebarBrowserStartupMode.HomePage)
                _settings.ProjectHomePages[_currentProjectId!] = parsedHomePage!.AbsoluteUri;
            else _settings.ProjectHomePages.Remove(_currentProjectId!);
        }
        else
        {
            _settings.StartupMode = requestedMode;
            if (requestedMode == SidebarBrowserStartupMode.HomePage)
                _settings.HomePageUrl = parsedHomePage!.AbsoluteUri;
        }

        _settings.SearchUrlTemplate = searchTemplate.Text.Trim();
        _settings.ToolbarPinnedByDefault = pinByDefault.IsOn;
        PinButton.IsChecked = pinByDefault.IsOn;
        UpdateHomeButton();
        PersistSettings();
        ShowStatus("浏览器默认页设置已保存。", isError: false);
        UpdateToolbarState();
    }

    private void Home_Click(object sender, RoutedEventArgs e)
    {
        var resolution = SidebarBrowserSettings.ResolveStartupTarget(_settings, _currentProjectId);
        if (resolution.TargetUri is not null)
        {
            _ = NavigateCurrentAsync(resolution.TargetUri.AbsoluteUri);
            return;
        }
        if (resolution.Mode == SidebarBrowserStartupMode.RestoreLastSession && resolution.Tabs.Count > 0)
        {
            RestoreTabs(resolution.Tabs, resolution.ActiveTabId);
            if (_tabs.ActiveTab is { Url.Length: > 0 } tab) _ = NavigateTabAsync(tab.Id, tab.Url);
            return;
        }

        if (_tabs.ActiveTab is { } active)
        {
            _progressCheckCoordinator?.OnSourceChanged(active.Id, string.Empty);
            _tabs.TryUpdateTab(active.Id, title: "快捷起始页", url: string.Empty);
        }
        if (_tabs.ActiveTab is { } current) SwitchToTab(current.Id);
        EnsureQuickStartVisible();
        PersistSession();
    }

    private void UpdateHomeButton()
    {
        var resolution = SidebarBrowserSettings.ResolveStartupTarget(_settings, _currentProjectId);
        HomeButton.IsEnabled = true;
        ToolTipService.SetToolTip(HomeButton, resolution.TargetUri is not null
            ? "打开默认主页"
            : resolution.Mode == SidebarBrowserStartupMode.RestoreLastSession ? "恢复上次浏览" : "快捷起始页");
    }

    private void CopyCurrentAddress()
    {
        var uri = CurrentPageUri();
        if (uri is null) return;
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(uri.AbsoluteUri);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        ShowStatus("已复制当前网址。", isError: false);
    }

    private async Task OpenInDefaultBrowserAsync()
    {
        var uri = CurrentPageUri();
        if (uri is null || !SidebarBrowserAddress.IsWebAddress(uri.AbsoluteUri))
        {
            ShowStatus("只能在默认浏览器中打开有效的 HTTP 或 HTTPS 地址。", isError: true);
            return;
        }

        try
        {
            if (!await Windows.System.Launcher.LaunchUriAsync(uri))
                ShowStatus("未能打开系统默认浏览器。", isError: true);
        }
        catch (Exception)
        {
            ShowStatus("未能打开系统默认浏览器。", isError: true);
        }
    }

    private async Task ClearCurrentSiteDataAsync()
    {
        if (_tabs.ActiveTab is not { } tab || !_webViews.TryGetValue(tab.Id, out var webView) ||
            webView.CoreWebView2 is not { } core || !Uri.TryCreate(core.Source, UriKind.Absolute, out var uri) ||
            !SidebarBrowserAddress.IsWebAddress(core.Source))
        {
            ShowStatus("请先打开要清理的网页。", isError: true);
            return;
        }

        var origin = new UriBuilder(uri.Scheme, uri.Host, uri.IsDefaultPort ? -1 : uri.Port).Uri.AbsoluteUri.TrimEnd('/');
        try
        {
            var cookies = await core.CookieManager.GetCookiesAsync(origin);
            foreach (var cookie in cookies) core.CookieManager.DeleteCookie(cookie);
            await core.CallDevToolsProtocolMethodAsync("Storage.clearDataForOrigin", JsonSerializer.Serialize(new
            {
                origin,
                storageTypes = "cache_storage"
            }));
            _progressCheckCoordinator?.RequestStop("site_data_cleared");
            ShowStatus("已清除当前源的 Cookie 和站点缓存；为保留其他网站状态，没有清除整个浏览器的共享 HTTP 缓存。", isError: false);
        }
        catch (Exception)
        {
            ShowStatus("未能清除当前源数据。其他网站的登录状态保持不变。", isError: true);
        }
    }

    private void OpenDevTools()
    {
        if (_tabs.ActiveTab is not { } tab || !_webViews.TryGetValue(tab.Id, out var webView) || webView.CoreWebView2 is not { } core)
        {
            ShowStatus("请先打开网页，再启动开发者工具。", isError: true);
            return;
        }

        try
        {
            core.Settings.AreDevToolsEnabled = true;
            core.OpenDevToolsWindow();
        }
        catch (Exception)
        {
            ShowStatus("未能打开开发者工具。", isError: true);
        }
        finally
        {
            core.Settings.AreDevToolsEnabled = false;
        }
    }

    private void ChangeZoom(double delta)
    {
        var url = _tabs.ActiveTab?.Url;
        SetZoom(_settings.GetZoomFactor(url) + delta, saveDomain: true);
    }

    private void SetZoom(double zoom, bool saveDomain)
    {
        if (_applyingZoom || _closed)
            return;

        var normalized = SidebarBrowserZoomState.NormalizeZoom(
            Math.Clamp(zoom, SidebarBrowserSettings.MinimumZoomFactor, SidebarBrowserSettings.MaximumZoomFactor));
        var url = _tabs.ActiveTab?.Url;
        if (saveDomain && SidebarBrowserAddress.TryParseWebAddressInput(url ?? string.Empty, out var address) && address is not null)
            _settings.DomainZoomFactors[address.IdnHost] = normalized;
        else if (!saveDomain)
            _settings.DefaultZoomFactor = normalized;

        if (_tabs.ActiveTab is { } tab && _webViews.TryGetValue(tab.Id, out var webView) && webView.CoreWebView2 is { } core)
            ApplyZoom(core, url);
        UpdateZoomResetButton(normalized);
        PersistSettings();
        ShowStatus($"页面缩放：{SidebarBrowserZoomState.FormatZoomPercent(normalized)}", isError: false);
    }

    private void ResetZoom()
    {
        if (_applyingZoom || _closed)
            return;

        if (_tabs.ActiveTab is { } tab &&
            SidebarBrowserAddress.TryParseWebAddressInput(tab.Url, out var address) && address is not null)
            _settings.DomainZoomFactors.Remove(address.IdnHost);
        _settings.DefaultZoomFactor = 1.0;
        if (_tabs.ActiveTab is { } active && _webViews.TryGetValue(active.Id, out var webView) && webView.CoreWebView2 is { } core)
            ApplyZoom(core, active.Url);
        UpdateZoomResetButton(1.0);
        PersistSettings();
        ShowStatus("页面缩放：100%", isError: false);
    }

    private void ApplyZoom(CoreWebView2 core, string? url)
    {
        if (_applyingZoom || _closed)
            return;

        _applyingZoom = true;
        try
        {
            var zoom = SidebarBrowserZoomState.NormalizeZoom(_settings.GetZoomFactor(url));
            var zoomLiteral = zoom.ToString(CultureInfo.InvariantCulture);
            _ = core.ExecuteScriptAsync($"document.documentElement.style.zoom = '{zoomLiteral}';");
        }
        finally
        {
            _applyingZoom = false;
        }
    }

    private void UpdateZoomResetButton(double? overrideZoom = null)
    {
        if (_closed || _zoomResetButton is null)
            return;

        var effectiveZoom = overrideZoom ?? _settings.GetZoomFactor(_tabs.ActiveTab?.Url);
        var label = SidebarBrowserZoomState.FormatZoomPercent(effectiveZoom);
        var accessibleName = SidebarBrowserZoomState.FormatZoomResetAccessibleName(effectiveZoom);

        if (!Equals(_zoomResetButton.Content, label))
            _zoomResetButton.Content = label;
        if (!string.Equals(AutomationProperties.GetName(_zoomResetButton), accessibleName, StringComparison.Ordinal))
            _zoomResetButton.AutomationPropertiesNameFallback(accessibleName);
    }

    private bool TryHandleZoomShortcut(int virtualKeyCode, bool ctrl, bool alt)
    {
        switch (SidebarBrowserZoomState.ResolveShortcut(virtualKeyCode, ctrl, alt))
        {
            case SidebarBrowserZoomShortcutKind.ZoomIn:
                ChangeZoom(0.1);
                return true;
            case SidebarBrowserZoomShortcutKind.ZoomOut:
                ChangeZoom(-0.1);
                return true;
            case SidebarBrowserZoomShortcutKind.Reset:
                ResetZoom();
                return true;
            default:
                return false;
        }
    }

    internal string GetZoomResetButtonLabelForTest()
        => _zoomResetButton?.Content as string ?? string.Empty;

    internal void ApplyZoomForTest(double deltaOrAbsolute, bool isDelta)
    {
        if (isDelta)
            ChangeZoom(deltaOrAbsolute);
        else
            SetZoom(deltaOrAbsolute, saveDomain: true);
    }

    internal void ResetZoomForTest() => ResetZoom();

    private void SetUserAgent(bool mobile)
    {
        if (!SidebarBrowserToolbarState.ShouldApplyUserAgentChange(_settings.UseMobileUserAgent, mobile))
        {
            UpdateViewModeButtons();
            return;
        }

        _progressCheckCoordinator?.RequestStop("user_agent_changed");
        _settings.UseMobileUserAgent = mobile;
        UpdateViewModeButtons();
        foreach (var (tabId, webView) in _webViews)
        {
            if (webView.CoreWebView2 is not { } core) continue;
            var targetUserAgent = SidebarBrowserToolbarState.ResolveUserAgentToApply(
                mobile,
                CreateMobileUserAgent(core.Environment.BrowserVersionString),
                GetCapturedDefaultUserAgent(webView));
            if (targetUserAgent is not null) core.Settings.UserAgent = targetUserAgent;
            if (!string.IsNullOrWhiteSpace(core.Source) && SidebarBrowserAddress.IsWebAddress(core.Source)) core.Reload();
        }
        PersistSettings();
        ShowStatus(mobile ? "已切换到移动版网页视图并刷新页面。" : "已切换到桌面版网页视图并刷新页面。", isError: false);
    }

    private void CaptureDefaultUserAgent(WebView2 webView, CoreWebView2 core)
    {
        var defaultUserAgent = core.Settings.UserAgent;
        if (string.IsNullOrWhiteSpace(defaultUserAgent)) return;
        _webViewDefaultUserAgents[webView] = defaultUserAgent;
        _defaultDesktopUserAgent ??= defaultUserAgent;
    }

    private string? GetCapturedDefaultUserAgent(WebView2 webView)
        => _webViewDefaultUserAgents.TryGetValue(webView, out var captured) && !string.IsNullOrWhiteSpace(captured)
            ? captured
            : _defaultDesktopUserAgent;

    private static string CreateMobileUserAgent(string browserVersion)
    {
        var majorVersion = browserVersion.Split('.', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(majorVersion) || !majorVersion.All(char.IsAsciiDigit)) majorVersion = "120";
        return string.Format(CultureInfo.InvariantCulture, MobileUserAgentFormat, majorVersion);
    }

    private void OpenFindBar()
    {
        if (_tabs.ActiveTab is not { } tab || !_webViews.TryGetValue(tab.Id, out var webView) || webView.CoreWebView2 is not { } core)
        {
            ShowStatus("请先打开网页，再查找页面内容。", isError: true);
            return;
        }

        _toolbarState.ClearManualDismissal();
        FindBar.Visibility = Visibility.Visible;
        FindBox.Text = string.Empty;
        _toolbarTransitionTimer.Stop();
        RebuildBrowserActionsLayout();
        UpdateToolbarState();
        FindBox.Focus(FocusState.Programmatic);
    }

    private void FindBox_KeyDown(object sender, KeyRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            if ((Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0)
                RunBrowserAction(core => core.Find.FindPrevious());
            else RunBrowserAction(core => core.Find.FindNext());
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            CloseFindBar();
        }
        await UpdateFindAsync();
    }, nameof(FindBox_KeyDown), _ => ShowStatus("无法查找页面内容，请重试。", isError: true));

    private void FindPrevious_Click(object sender, RoutedEventArgs e)
        => RunBrowserAction(core => core.Find.FindPrevious());

    private void FindNext_Click(object sender, RoutedEventArgs e)
        => RunBrowserAction(core => core.Find.FindNext());

    private void FindBox_TextChanged(object sender, TextChangedEventArgs e)
        => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await UpdateFindAsync();
    }, nameof(FindBox_TextChanged), _ => ShowStatus("无法查找页面内容，请重试。", isError: true));

    private async Task UpdateFindAsync()
    {
        if (_tabs.ActiveTab is not { } tab || !_webViews.TryGetValue(tab.Id, out var webView) || webView.CoreWebView2 is not { } core)
            return;

        try
        {
            var options = core.Environment.CreateFindOptions();
            options.FindTerm = FindBox.Text;
            options.SuppressDefaultFindDialog = true;
            options.ShouldHighlightAllMatches = true;
            if (string.IsNullOrEmpty(FindBox.Text)) core.Find.Stop();
            else await core.Find.StartAsync(options);
            UpdateFindMatchText(core);
        }
        catch (Exception)
        {
            FindMatchText.Text = "—";
        }
    }

    private void UpdateFindMatchText(CoreWebView2? currentCore = null)
    {
        if (currentCore is null && _tabs.ActiveTab is { } tab &&
            _webViews.TryGetValue(tab.Id, out var webView)) currentCore = webView.CoreWebView2;
        if (currentCore is null) return;
        FindMatchText.Text = currentCore.Find.MatchCount == 0
            ? "0/0"
            : $"{currentCore.Find.ActiveMatchIndex + 1}/{currentCore.Find.MatchCount}";
    }

    private void CloseFind_Click(object sender, RoutedEventArgs e)
        => CloseFindBar();

    private void CloseFindBar()
    {
        RunBrowserAction(core => core.Find.Stop());
        FindBar.Visibility = Visibility.Collapsed;
        FindBox.Text = string.Empty;
        RebuildBrowserActionsLayout();
        RootGrid.Focus(FocusState.Programmatic);
        UpdateToolbarState(collapseImmediately: true);
    }

    private void FocusAddressBox() => RevealToolbarForInput(focusAddressBox: true);

    private void CollapseFromEscape()
    {
        if (FindBar.Visibility == Visibility.Visible)
        {
            CloseFindBar();
            return;
        }

        if (IsToolbarLogicallyOpen)
        {
            _toolbarState.SetManualVisibility(false);
            DismissToolbarInput();
            UpdateToolbarState();
        }
    }

    private void Page_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrlDown = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        var altDown = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        if (e.Key == VirtualKey.Escape)
        {
            if (IsToolbarLogicallyOpen)
            {
                e.Handled = true;
                CollapseFromEscape();
            }
        }
        else if (e.Key == VirtualKey.F && ctrlDown)
        {
            e.Handled = true;
            OpenFindBar();
        }
        else if (e.Key == VirtualKey.L && ctrlDown)
        {
            e.Handled = true;
            FocusAddressBox();
        }
        else if (TryHandleZoomShortcut((int)e.Key, ctrlDown, altDown))
        {
            e.Handled = true;
        }
    }

    private void UpdateHomeButtonForProject() => UpdateHomeButton();

    private Uri? CurrentPageUri()
    {
        if (_tabs.ActiveTab is not { } tab || !_webViews.TryGetValue(tab.Id, out var webView) ||
            webView.CoreWebView2 is not { } core || !Uri.TryCreate(core.Source, UriKind.Absolute, out var uri) ||
            !SidebarBrowserAddress.IsWebAddress(core.Source)) return null;
        return uri;
    }

    private static string NormalizeWebUrl(string? url)
        => SidebarBrowserAddress.TryParseWebAddressInput(url ?? string.Empty, out var address) && address is not null
            ? address.AbsoluteUri
            : string.Empty;

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < count; index++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, index);
            if (child is T result) return result;
            var nested = FindVisualChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }
}

internal static class SidebarBrowserControlExtensions
{
    public static void AutomationPropertiesNameFallback(this FrameworkElement element, string name)
        => AutomationProperties.SetName(element, name);
}
