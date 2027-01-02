using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.ProjectContext;
using LLMGateway.Core.Inspirations;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using Windows.Graphics;

namespace LLMGateway.App;

public sealed partial class InspirationWindow : Window
{
    private const int SwHide = 0;
    private const int SwShow = 5;
    private const int SwRestore = 9;
    private const int DwmwaExtendedFrameBounds = 9;
    internal const string BoundsSettingKey = "Inspiration.WindowBounds";
    private const string PinSettingKey = "Inspiration.AlwaysOnTop";
    private const string SelectedProjectSettingKey = "Inspiration.SelectedProjectId";
    private const string BrowserSettingsSettingKey = "Inspiration.BrowserSettings";
    private SqliteGatewayConfigurationRepository? _settingsRepository;
    private SqliteInspirationProjectRepository? _projectRepository;
    private ProjectCatalogSynchronizer? _catalogSynchronizer;
    private ISidebarPageNavigation? _navigationPage;
    private readonly IProjectScopeAwarePage _projectScopePage;
    private readonly ObservableCollection<ProjectPickerCard> _projectCards = new();
    private readonly HashSet<Border> _projectCardSurfaces = [];
    private DispatcherQueueTimer? _projectPickerCloseTimer;
    private readonly DispatcherQueueTimer _projectPickerExitGuardTimer;
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();
    private readonly ElementMarker? _elementMarker;
    private SidebarProjectPickerVisualPhase _projectPickerVisualPhase = SidebarProjectPickerVisualPhase.Closed;
    private Storyboard? _pageSlideStoryboard;
    private Storyboard? _projectPickerAnimationStoryboard;
    private EventHandler<object>? _projectPickerAnimationCompletedHandler;
    private long _projectPickerAnimationGeneration;
    private readonly PointerEventHandler _projectPickerOutsidePointerHandler;
    private readonly KeyEventHandler _projectPickerKeyDownHandler;
    private readonly MenuFlyout _browserToolbarContextFlyout;
    private readonly MenuFlyout _filesToolbarContextFlyout;
    private readonly PointerEventHandler _pageNavigationPointerPressedHandler;
    private readonly PointerEventHandler _pageNavigationPointerReleasedHandler;
    private readonly PointerEventHandler _pageNavigationPointerCanceledHandler;
    private readonly KeyEventHandler _pageNavigationKeyDownHandler;
    private SidebarHeaderActivationSource _pendingPageNavigationActivation = SidebarHeaderActivationSource.KeyboardOrAssistive;
    private long _pageNavigationActivationVersion;
    private bool _pointerOverProjectMenuButton;
    private bool _pointerOverProjectMenu;
    private bool _allowClose;
    private SidebarTab _selectedTab = SidebarTab.Inspiration;
    private string? _selectedProjectId;
    private bool _projectChangeInFlight;
    private Task _initializationTask = Task.CompletedTask;
    private long _projectMenuRequestVersion;
    private bool _isSidebarHostVisible = true;
    private bool _windowClosed;
    private readonly WindowThemeBinding? _themeBinding;
    private XamlRoot? _dpiRoot;
    private double _preferredMinimumScale;
    private int _minimumWidthDip = SidebarWindowLayout.MinimumWidthDip;
    private bool _layoutLocked;
    private bool _initialWindowSettingsRestored;
    private bool _restoringWindowSettings;
    private bool _applyingLayoutLock;
    private bool _layoutLockSaveInFlight;
    private SidebarWindowBounds _committedBounds = new()
    {
        X = 100,
        Y = 100,
        Width = 520,
        Height = 760
    };
    private readonly InputNonClientPointerSource? _nonClientPointerSource;
    private readonly SidebarWindowGeometryGuard _geometryGuard;
    private readonly SemaphoreSlim _layoutPersistenceLock = new(1, 1);
    private readonly DispatcherQueueTimer _boundsDebounceTimer;
    private long _boundsPersistenceRevision;
    private long _lastPersistedBoundsRevision;

    public ObservableCollection<ProjectPickerCard> ProjectCards => _projectCards;

    public InspirationWindow()
    {
        InitializeComponent();
        TerminalPageContent = CreateProjectTerminal(InspirationWorkspace.Local, null);
        TabHeaderSurface.ActualThemeChanged += (_, _) =>
            OnBackgroundRenderStateChanged(BackgroundSurface.CurrentRenderState);
        _elementMarker = ElementMarker.Attach(this, ((App)Application.Current).ElementMarkerPreferences, () =>
        {
            var state = BackgroundSurface.CurrentRenderState;
            return (state.EffectiveMaterialStyle.ToString(), state.EffectiveMode.ToString());
        });
        if (_elementMarker is not null)
            _elementMarker.ActiveChanged += OnElementMarkerActiveChanged;
        _projectPickerOutsidePointerHandler = WindowRoot_ProjectPickerPointerPressed;
        _projectPickerKeyDownHandler = WindowRoot_ProjectPickerKeyDown;
        WindowRoot.AddHandler(UIElement.PointerPressedEvent, _projectPickerOutsidePointerHandler, true);
        WindowRoot.AddHandler(UIElement.KeyDownEvent, _projectPickerKeyDownHandler, true);
        WindowRoot.PreviewKeyDown += WindowRoot_GitMenuPreviewKeyDown;
        _pageNavigationPointerPressedHandler = PageNavigationButton_PointerPressed;
        _pageNavigationPointerReleasedHandler = PageNavigationButton_PointerReleased;
        _pageNavigationPointerCanceledHandler = PageNavigationButton_PointerCanceled;
        _pageNavigationKeyDownHandler = PageNavigationButton_KeyDown;
        PageNavigationButton.AddHandler(UIElement.PointerPressedEvent, _pageNavigationPointerPressedHandler, true);
        PageNavigationButton.AddHandler(UIElement.PointerReleasedEvent, _pageNavigationPointerReleasedHandler, true);
        PageNavigationButton.AddHandler(UIElement.PointerCanceledEvent, _pageNavigationPointerCanceledHandler, true);
        PageNavigationButton.AddHandler(UIElement.KeyDownEvent, _pageNavigationKeyDownHandler, true);
        if (Application.Current is App appearanceApp)
        {
            AppTypographyResources.ApplyToWindowRoot(
                appearanceApp.UiTypographyPreferences.StartupApplied,
                WindowTitleBar,
                PageContent,
                FilesPageContent,
                CostPageContent,
                BrowserPageContent,
                GitPageContent);
            _themeBinding = new WindowThemeBinding(WindowRoot, appearanceApp.MainWindowBackgroundPreferences);
            BackgroundSurface.RenderStateChanged += OnBackgroundRenderStateChanged;
            BackgroundSurface.Attach(appearanceApp.MainWindowBackgroundPreferences, appearanceApp.MainWindowBackgroundImageStore, isPreviewMode: false);
            OnBackgroundRenderStateChanged(BackgroundSurface.CurrentRenderState);
        }
        _browserToolbarContextFlyout = CreateBrowserToolbarContextFlyout();
        _filesToolbarContextFlyout = CreateFilesToolbarContextFlyout();
        InitializeTabStrip();
        _navigationPage = PageContent;
        _projectScopePage = PageContent;
        PageContent.PageLevelChanged += level =>
        {
            if (_selectedTab == SidebarTab.Inspiration) OnPageLevelChanged(level);
        };
        PageContent.MergeSelectionStateChanged += _ =>
        {
            // The cancel button only applies to the primary inspiration list;
            // nested views (merge result, archive, editor) keep the back arrow.
            if (_selectedTab == SidebarTab.Inspiration) UpdateNavigationButtonState();
        };
        FilesPageContent.PageLevelChanged += level =>
        {
            if (_selectedTab == SidebarTab.Files) OnPageLevelChanged(level);
        };
        FilesPageContent.OpenMainWindowRequested += OpenMainWindow;
        GitPageContent.GitMenuOpening += HideProjectPickerImmediate;
        GitPageContent.SwitchProjectRequested += () => _ = UiAsyncEventGuard.RunSafeAsync(
            OpenProjectPickerFromPageAsync, nameof(OpenProjectPickerFromPageAsync));
        GitPageContent.OpenTerminalDirectoryRequested += path =>
        {
            if (_hiddenSidebarTabs.Contains(SidebarTab.Terminal)) return;
            SetTerminalProject(_terminalSidebarProject, directSwitch: true);
            SelectTab(SidebarTab.Terminal);
            TerminalPageContent.OpenDirectory(path);
        };
        OnPageLevelChanged(_navigationPage.PageLevel);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(WindowTitleBar);
        UpdateProjectIdentity(null);
        var presenter = OverlappedPresenter.Create();
        presenter.IsResizable = true;
        presenter.IsAlwaysOnTop = false;
        AppWindow.SetPresenter(presenter);
        GatewayWindowIcon.Attach(this);
        _nonClientPointerSource = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        _nonClientPointerSource.WindowRectChanging += NonClientPointerSource_WindowRectChanging;
        _geometryGuard = new SidebarWindowGeometryGuard(
            WinRT.Interop.WindowNative.GetWindowHandle(this));
        ApplyPreferredMinimumSize(presenter);
        PageContent.Loaded += OnPageLoadedForDpi;
        ContentHost.SizeChanged += (_, e) => ContentHost.Clip = new RectangleGeometry
        {
            Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height)
        };
        BrowserPageContent.AlignToolbarWithHeader(TabHeaderSurface.Margin);
        FilesPageContent.AlignToolbarWithHeader(TabHeaderSurface.Margin);
        GitPageContent.AlignMenuWithHeader(TabHeaderSurface.Margin);
        GitPageContent.ConfigureMenuTrigger(PageNavigationButton, WinRT.Interop.WindowNative.GetWindowHandle(this));
        BrowserPageContent.ToolbarSurfaceVisibilityChanged += UpdateHeaderCorners;
        FilesPageContent.ToolbarSurfaceVisibilityChanged += UpdateHeaderCorners;
        GitPageContent.MenuSurfaceVisibilityChanged += UpdateHeaderCorners;
        _projectPickerCloseTimer = DispatcherQueue.CreateTimer();
        _projectPickerCloseTimer.Interval = TimeSpan.FromMilliseconds(300);
        _projectPickerCloseTimer.IsRepeating = false;
        _projectPickerCloseTimer.Tick += (_, _) => UiAsyncEventGuard.RunSafe(() => {
            _projectPickerCloseTimer.Stop();
            if (!IsElementSelectionActive &&
                !_pointerOverProjectMenuButton &&
                !_pointerOverProjectMenu &&
                IsProjectPickerLogicallyOpen)
            {
                HideProjectPicker();
            }

        }, "InspirationWindow.ProjectPickerCloseTimer");
        _projectPickerExitGuardTimer = DispatcherQueue.CreateTimer();
        _projectPickerExitGuardTimer.Interval = SidebarTopSlide.ExitDuration + SidebarProjectPickerState.ExitGuardMargin;
        _projectPickerExitGuardTimer.IsRepeating = false;
        _projectPickerExitGuardTimer.Tick += ProjectPickerExitGuardTimer_Tick;
        AppWindow.Resize(new SizeInt32(520, 760));
        AppWindow.Closing += OnClosing;

        var directories = GatewayDataDirectories.Default;
        _settingsRepository = new SqliteGatewayConfigurationRepository(directories);
        BrowserPageContent.Initialize(
            directories.GetFilePath("sidebar-browser"),
            LoadBrowserSettingsAsync,
            SaveBrowserSettingsAsync,
            PageNavigationButton,
            WinRT.Interop.WindowNative.GetWindowHandle(this));
        BrowserPageContent.ConfigureProgressChecks(
            ((App)Application.Current).ProgressChecks,
            CaptureBrowserWindowProgressState);
        var inspirationRepository = new SqliteInspirationRepository(directories);
        _projectRepository = new SqliteInspirationProjectRepository(directories);
        _catalogSynchronizer = new ProjectCatalogSynchronizer(directories, _settingsRepository);
        PageContent.Initialize(inspirationRepository, _projectRepository, directories);
        FilesPageContent.Initialize(
            new LocalProjectFileSource(),
            new ProjectFileShellService(),
            PageNavigationButton,
            WinRT.Interop.WindowNative.GetWindowHandle(this));
        if (Application.Current is App gatewayApp)
            CostPageContent.Initialize(gatewayApp.QuotaSource, ownsSource: false);
        else
            CostPageContent.Initialize(new SidebarCostDataSource(directories, static () => (false, 8317)));
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
            {
                CancelTabDrag();
                BrowserPageContent.NotifyHamburgerPointerExited();
                FilesPageContent.NotifyHamburgerPointerExited();
                GitPageContent.DismissGitMenu();
                if (!IsElementSelectionActive)
                    HideProjectPickerImmediate();
            }
            UpdatePageActivation();
        };
        _boundsDebounceTimer = DispatcherQueue.CreateTimer();
        _boundsDebounceTimer.Interval = TimeSpan.FromMilliseconds(500);
        _boundsDebounceTimer.IsRepeating = false;
        _boundsDebounceTimer.Tick += (_, _) => UiAsyncEventGuard.RunSafe(() => {
            _boundsDebounceTimer.Stop();
            if (_initialWindowSettingsRestored && !_layoutLocked)
                _ = PersistWindowSettingsAsync();

        }, "InspirationWindow.BoundsDebounceTimer");
        AppWindow.Changed += OnAppWindowChanged;
        VisibilityChanged += OnSidebarVisibilityChanged;
        Closed += (_, _) =>
        {
            _windowClosed = true;
            CloseAgentProgress();
            _themeBinding?.Dispose();
            ClearPopupJoin();
            _boundsDebounceTimer.Stop();
            _projectPickerCloseTimer?.Stop();
            _projectPickerExitGuardTimer.Stop();
            _projectPickerExitGuardTimer.Tick -= ProjectPickerExitGuardTimer_Tick;
            HideProjectPickerImmediate();
            if (_elementMarker is not null)
                _elementMarker.ActiveChanged -= OnElementMarkerActiveChanged;
            WindowRoot.RemoveHandler(UIElement.PointerPressedEvent, _projectPickerOutsidePointerHandler);
            WindowRoot.RemoveHandler(UIElement.KeyDownEvent, _projectPickerKeyDownHandler);
            WindowRoot.PreviewKeyDown -= WindowRoot_GitMenuPreviewKeyDown;
            PageNavigationButton.RemoveHandler(UIElement.PointerPressedEvent, _pageNavigationPointerPressedHandler);
            PageNavigationButton.RemoveHandler(UIElement.PointerReleasedEvent, _pageNavigationPointerReleasedHandler);
            PageNavigationButton.RemoveHandler(UIElement.PointerCanceledEvent, _pageNavigationPointerCanceledHandler);
            PageNavigationButton.RemoveHandler(UIElement.KeyDownEvent, _pageNavigationKeyDownHandler);
            _browserToolbarContextFlyout.Hide();
            _filesToolbarContextFlyout.Hide();
            AppWindow.Changed -= OnAppWindowChanged;
            VisibilityChanged -= OnSidebarVisibilityChanged;
            AppWindow.Closing -= OnClosing;
            BackgroundSurface.RenderStateChanged -= OnBackgroundRenderStateChanged;
            BackgroundSurface.Detach();
            PageContent.Loaded -= OnPageLoadedForDpi;
            if (_dpiRoot is not null) _dpiRoot.Changed -= OnSidebarXamlRootChanged;
            _dpiRoot = null;
            _pageSlideStoryboard?.Stop();
            BrowserPageContent.ToolbarSurfaceVisibilityChanged -= UpdateHeaderCorners;
            FilesPageContent.ToolbarSurfaceVisibilityChanged -= UpdateHeaderCorners;
            GitPageContent.MenuSurfaceVisibilityChanged -= UpdateHeaderCorners;
            ShutdownTabStrip();
            PageContent.Shutdown();
            if (_nonClientPointerSource is not null)
                _nonClientPointerSource.WindowRectChanging -= NonClientPointerSource_WindowRectChanging;
            _geometryGuard.Dispose();
            CostPageContent.Shutdown();
            FilesPageContent.Shutdown();
            BrowserPageContent.Shutdown();
            ShutDownProjectTerminals();
            GitPageContent.Shutdown();
            FilesPageContent.SetActive(false);
            GitPageContent.SetActive(false);
        };
        PageContent.AlwaysOnTopChanged += value =>
        {
            if (AppWindow.Presenter is OverlappedPresenter currentPresenter)
                currentPresenter.IsAlwaysOnTop = value;
            _ = _settingsRepository.SetAppSettingAsync(PinSettingKey, value ? "true" : "false");
        };
        InitializeAgentProgress();
        UpdateBackgroundHostState();
        _initializationTask = InitializeWindowAsync();
    }

    public InspirationPage Page => PageContent;

    public async Task RevealAsync()
    {
        try
        {
            await _initializationTask;
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
        }

        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var wasMinimized = IsIconic(handle);
        _boundsDebounceTimer.Stop();
        _restoringWindowSettings = true;
        var bounds = _committedBounds;
        try
        {
            var locked = bounds.Locked;
            if (_layoutLocked) SetLayoutLocked(false);
            else _geometryGuard.IsLocked = false;
            if (locked && AppWindow.Presenter is OverlappedPresenter restoringPresenter)
                restoringPresenter.PreferredMinimumWidth = null;

            try
            {
                await RestoreWindowBoundsAsync(bounds);
            }
            catch (Exception exception)
            {
                App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
            }

            ShowWindow(handle, wasMinimized ? SwRestore : SwShow);
            _isSidebarHostVisible = true;
            UpdateBackgroundHostState();
            Activate();
            try
            {
                ApplyVisibleFrameClamp(locked);
            }
            catch (Exception exception)
            {
                App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
            }

            var maximized = false;
            if (bounds.IsMaximized && AppWindow.Presenter is OverlappedPresenter presenter)
            {
                try
                {
                    presenter.Maximize();
                    maximized = true;
                }
                catch (Exception exception)
                {
                    App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
                }
            }

            _committedBounds = _committedBounds with
            {
                IsMaximized = maximized,
                Locked = locked
            };
            SetLayoutLocked(locked);
            await PersistWindowSettingsAsync(CaptureCurrentBoundsSnapshot());
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
            ShowWindow(handle, wasMinimized ? SwRestore : SwShow);
            _isSidebarHostVisible = true;
            UpdateBackgroundHostState();
            Activate();
        }
        finally
        {
            _restoringWindowSettings = false;
        }

        if (!_layoutLocked) TryEnforceMinimumWidth();
        UpdatePageActivation();
        if (_selectedTab == SidebarTab.Inspiration) PageContent.Refresh();
        if (_selectedTab == SidebarTab.Terminal) TerminalPageContent.OnActivated();
    }

    private async Task InitializeWindowAsync()
    {
        await RestoreWindowSettingsAsync();
        await RestoreQuotaVisibilityAsync();
        await ((App)Application.Current).RefreshSidebarCodexQuickControlsAsync();
    }

    internal async Task ApplyQuotaVisibilityAsync(SidebarQuotaVisibilitySettings visibility)
    {
        await _initializationTask;
        await CostPageContent.SetQuotaVisibilityAsync(visibility);
    }

    internal void ApplyCodexQuickControlState(
        SidebarCodexConnectionQuickState connectionState,
        bool quotaProtectionEnabled,
        bool quotaProtectionSmartEnabled)
        => CostPageContent.SetCodexQuickControlState(connectionState, quotaProtectionEnabled, quotaProtectionSmartEnabled);

    internal void ApplyCodexConnectionQuickState(SidebarCodexConnectionQuickState connectionState)
        => CostPageContent.SetCodexConnectionQuickState(connectionState);

    internal void ApplyCodexQuotaProtectionState(bool enabled, bool smartEnabled, bool busy)
        => CostPageContent.SetCodexQuotaProtectionState(enabled, smartEnabled, busy);

    public async Task CloseForApplicationExitAsync()
    {
        try
        {
            await _initializationTask;
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
        }

        _boundsDebounceTimer.Stop();
        BrowserPageContent.NotifySidebarHidden("app_exiting");
        CostPageContent.Shutdown();
        FilesPageContent.Shutdown();
        BrowserPageContent.Shutdown();
        ShutDownProjectTerminals();
        GitPageContent.Shutdown();
        await PersistWindowSettingsAsync(CaptureCurrentBoundsSnapshot());
        _allowClose = true;
        Close();
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        BrowserPageContent.NotifyHamburgerPointerExited();
        BrowserPageContent.NotifySidebarHidden("sidebar_closing");
        CostPageContent.SetActive(false);
        FilesPageContent.SetActive(false);
        GitPageContent.SetActive(false);
        _boundsDebounceTimer.Stop();
        if (_allowClose) return;
        args.Cancel = true;
        var snapshot = CaptureCurrentBoundsSnapshot();
        _ = PersistWindowSettingsAsync(snapshot);
        _isSidebarHostVisible = false;
        UpdateBackgroundHostState();
        ShowWindow(WinRT.Interop.WindowNative.GetWindowHandle(this), SwHide);
    }

    private void OnSidebarVisibilityChanged(object sender, WindowVisibilityChangedEventArgs args)
    {
        UpdateBackgroundHostState();
    }

    private void OnBackgroundRenderStateChanged(MainWindowBackgroundRenderState state)
    {
        if (_windowClosed)
            return;

        ClearPopupJoin();
        WindowBackdropCoordinator.Apply(this, state.EffectiveBackdrop);
        BrowserPageContent.ApplyAppearanceState(state);
        FilesPageContent.ApplyAppearanceState(state);
        ApplyProjectTerminalAppearance(state);
        PageContent.ApplyAppearanceState(state);
        CostPageContent.ApplyAppearanceState(state);
        GitPageContent.ApplyAppearanceState(state);
        ApplyAgentProgressCardMaterials(state);
        MaterialSurface.Apply(TabHeaderSurface, state, topLeftEdgeOnly: true);
        MaterialSurface.Apply(ProjectPickerBorder, state, drawCardEdge: false);
        UpdateHeaderCorners();
        foreach (var card in _projectCardSurfaces)
            MaterialSurface.Apply(card, state, floating: false);
    }

    private void ProjectCardSurface_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_windowClosed && sender is Border card && _projectCardSurfaces.Add(card))
            MaterialSurface.Apply(card, BackgroundSurface.CurrentRenderState, floating: false);
    }

    private void ProjectCardSurface_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border card && _projectCardSurfaces.Remove(card))
            MaterialSurface.Restore(card);
    }

    private void UpdateBackgroundHostState()
    {
        if (_windowClosed)
            return;

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var isMinimized =
            (AppWindow.Presenter is OverlappedPresenter presenter &&
             presenter.State == OverlappedPresenterState.Minimized) ||
            (hwnd != IntPtr.Zero && IsIconic(hwnd));
        var isOffscreen = hwnd != IntPtr.Zero && MonitorFromWindow(hwnd, 0) == IntPtr.Zero;
        var isVisible = _isSidebarHostVisible && Visible && AppWindow.IsVisible;

        BackgroundSurface.SetHostState(isVisible, isMinimized, isOffscreen);
        UpdateAgentProgressHost(isVisible && !isMinimized && !isOffscreen);
    }

    private void InspirationTabButton_Click(object sender, RoutedEventArgs e) => HandleTabButtonClick(SidebarTab.Inspiration);
    private void FilesTabButton_Click(object sender, RoutedEventArgs e) => HandleTabButtonClick(SidebarTab.Files);
    private void CostTabButton_Click(object sender, RoutedEventArgs e) => HandleTabButtonClick(SidebarTab.Cost);
    private void BrowserTabButton_Click(object sender, RoutedEventArgs e) => HandleTabButtonClick(SidebarTab.Browser);
    private void TerminalTabButton_Click(object sender, RoutedEventArgs e) => HandleTabButtonClick(SidebarTab.Terminal);
    private void AgentProgressTabButton_Click(object sender, RoutedEventArgs e) => HandleTabButtonClick(SidebarTab.Tasks);
    private void GitTabButton_Click(object sender, RoutedEventArgs e) => HandleTabButtonClick(SidebarTab.Git);

    private void SelectTab(SidebarTab tab)
    {
        if (_hiddenSidebarTabs.Contains(tab)) return;
        HideProjectPickerImmediate();
        if (tab != SidebarTab.Browser)
            BrowserPageContent.ClearHoverState();
        if (tab != SidebarTab.Files)
            FilesPageContent.ClearHoverState();
        var previousTab = _selectedTab;
        _selectedTab = tab;
        SyncTabCheckedStates();
        GetTabButton(tab).StartBringIntoView();
        PageContent.Visibility = tab == SidebarTab.Inspiration ? Visibility.Visible : Visibility.Collapsed;
        FilesPageContent.Visibility = tab == SidebarTab.Files ? Visibility.Visible : Visibility.Collapsed;
        CostPageContent.Visibility = tab == SidebarTab.Cost ? Visibility.Visible : Visibility.Collapsed;
        BrowserPageContent.Visibility = tab == SidebarTab.Browser ? Visibility.Visible : Visibility.Collapsed;
        TerminalPageHost.Visibility = tab == SidebarTab.Terminal ? Visibility.Visible : Visibility.Collapsed;
        GitPageContent.Visibility = tab == SidebarTab.Git ? Visibility.Visible : Visibility.Collapsed;
        UpdateAgentProgressPage(tab == SidebarTab.Tasks);
        if (previousTab != tab) SlideToPage(previousTab, tab);
        _navigationPage = tab switch
        {
            SidebarTab.Files => FilesPageContent,
            SidebarTab.Cost => CostPageContent,
            SidebarTab.Inspiration => PageContent,
            SidebarTab.Git => GitPageContent,
            _ => null
        };
        OnPageLevelChanged(_navigationPage?.PageLevel ?? SidebarPageLevel.Primary);
        UpdatePageActivation();
        if (tab == SidebarTab.Browser) _ = ActivateBrowserPageWhenReadyAsync();
        if (tab == SidebarTab.Terminal) _ = ActivateTerminalPageWhenReadyAsync();
        if (tab == SidebarTab.Inspiration) PageContent.Refresh();
    }

    private void SlideToPage(SidebarTab previous, SidebarTab next)
    {
        // The outgoing page is already collapsed. Never retain a second WebView,
        // focus target or clickable overlay while the new page slides into place.
        _pageSlideStoryboard?.Stop();
        _pageSlideStoryboard = null;
        var offset = SidebarTabStripLogic.PageSlideOffset(
            _tabOrder, previous, next, ContentHost.ActualWidth, AreSidebarAnimationsEnabled());
        if (offset == 0) return;

        var slide = new DoubleAnimation
        {
            From = offset,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(215)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(slide, PageSlideTransform);
        Storyboard.SetTargetProperty(slide, "X");
        var storyboard = new Storyboard { FillBehavior = FillBehavior.Stop };
        storyboard.Children.Add(slide);
        try
        {
            storyboard.Begin();
            _pageSlideStoryboard = storyboard;
        }
        catch (Exception)
        {
            // The selected page remains at its resting position without animation.
        }
    }

    private async Task ActivateBrowserPageWhenReadyAsync()
    {
        try
        {
            await _initializationTask;
        }
        catch
        {
            // A failed sidebar restore still permits the explicitly selected browser page.
        }

        if (!_windowClosed && _selectedTab == SidebarTab.Browser)
            BrowserPageContent.OnActivated(_selectedProjectId);
    }

    private async Task ActivateTerminalPageWhenReadyAsync()
    {
        try
        {
            await _initializationTask;
        }
        catch
        {
            // A failed sidebar restore still permits the explicitly selected terminal page.
        }

        if (!_windowClosed && _selectedTab == SidebarTab.Terminal)
            TerminalPageContent.OnActivated();
    }

    private void UpdatePageActivation()
    {
        var visible = !_windowClosed && !_allowClose && AppWindow.IsVisible &&
                      !IsIconic(WinRT.Interop.WindowNative.GetWindowHandle(this));
        if (_selectedTab == SidebarTab.Git && !visible)
            ++_projectMenuRequestVersion;
        CostPageContent.SetActive(_selectedTab == SidebarTab.Cost && visible);
        FilesPageContent.SetActive(_selectedTab == SidebarTab.Files && visible);
        GitPageContent.SetActive(_selectedTab == SidebarTab.Git && visible);
        BrowserPageContent.NotifyPaneActiveChanged(_selectedTab == SidebarTab.Browser && visible);
        MarkForegroundTerminalViewed();
    }

    internal void NotifyProgressChecksStopped()
        => BrowserPageContent.NotifyExternalProgressChecksStopped();

    private SidebarWindowProgressState CaptureBrowserWindowProgressState()
    {
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var isVisible = !_windowClosed && !_allowClose && AppWindow.IsVisible && IsWindowVisible(handle);
        var isMinimized = IsIconic(handle) ||
                          (AppWindow.Presenter is OverlappedPresenter presenter &&
                           presenter.State == OverlappedPresenterState.Minimized);
        var foreground = GetForegroundWindow();
        var isForeground = foreground != IntPtr.Zero &&
                           (foreground == handle || GetAncestor(foreground, GaRoot) == handle);
        var (isGatewayRunning, isMcpEnabled, hasEnabledLocalApiKey) = Application.Current is App app
            ? app.GetLiveGatewayMcpState()
            : (false, false, false);
        var hasModalDialog = GatewayDialog.HasActiveDialog(PageContent.XamlRoot);
        return new SidebarWindowProgressState(
            IsOpen: !_windowClosed && !_allowClose,
            IsVisible: isVisible,
            IsMinimized: isMinimized,
            IsForeground: isForeground,
            IsBrowserPaneActive: _selectedTab == SidebarTab.Browser && isVisible && !isMinimized,
            IsProjectPickerOpen: ProjectPickerPopup.Visibility == Visibility.Visible,
            IsGatewayRunning: isGatewayRunning,
            IsMcpEnabled: isMcpEnabled,
            HasEnabledLocalApiKey: hasEnabledLocalApiKey,
            IsModalDialogOpen: hasModalDialog);
    }

    private async Task RestoreWindowSettingsAsync()
    {
        try
        {
            _restoringWindowSettings = true;
            await _settingsRepository!.InitializeAsync();
            await _projectRepository!.InitializeAsync();
            if (_catalogSynchronizer is not null)
                await _catalogSynchronizer.SynchronizeAllAsync(Environment.MachineName);
            var projects = await _projectRepository.ListAsync();
            var selectedProjectId = await _settingsRepository.GetAppSettingAsync(SelectedProjectSettingKey);
            var selectedProject = projects.FirstOrDefault(project =>
                string.Equals(project.Id, selectedProjectId, StringComparison.Ordinal));
            await TrySelectProjectAsync(selectedProject, persistSelection: false, waitForInitialization: false);

            var saved = await _settingsRepository.GetAppSettingAsync(BoundsSettingKey);
            _minimumWidthDip = SidebarWindowLayout.ParseMinimumWidth(
                await _settingsRepository.GetAppSettingAsync(SidebarWindowLayout.MinimumWidthSettingKey));
            var pin = await _settingsRepository.GetAppSettingAsync(PinSettingKey);
            var savedTabOrder = await _settingsRepository.GetAppSettingAsync(SidebarTabStripLogic.OrderSettingKey);
            var savedTabVisibility = await _settingsRepository.GetAppSettingAsync(SidebarTabStripLogic.HiddenSettingKey);
            var savedTerminalProfile = await _settingsRepository.GetAppSettingAsync(SidebarTerminalSettings.SettingKey);
            if (!_windowClosed)
                ApplySidebarTerminalSettings(SidebarTerminalSettings.FromJson(savedTerminalProfile));
            var resolvedTabOrder = SidebarTabStripLogic.ParseOrder(savedTabOrder);
            if (!_userReorderedTabs && !_windowClosed)
            {
                ApplyTabOrder(resolvedTabOrder, persist: false);
                var canonicalOrder = SidebarTabStripLogic.SerializeOrder(resolvedTabOrder);
                if (!string.IsNullOrWhiteSpace(savedTabOrder) &&
                    !string.Equals(savedTabOrder, canonicalOrder, StringComparison.Ordinal))
                {
                    _ = PersistTabOrderAsync(resolvedTabOrder);
                }
            }
            if (!_userChangedSidebarTabs) ApplySidebarTabVisibility(savedTabVisibility, fromSettings: false);
            var pinEnabled = bool.TryParse(pin, out var configuredPin) && configuredPin;
            if (AppWindow.Presenter is OverlappedPresenter presenter)
                presenter.IsAlwaysOnTop = pinEnabled;
            PageContent.SetAlwaysOnTop(pinEnabled);
            var bounds = SidebarWindowLayout.ParseBounds(saved);
            if (bounds is not null) _committedBounds = bounds;
            SetLayoutLocked(bounds?.Locked == true);
        }
        catch
        {
            // Bad or stale window preferences must never prevent the sidebar from opening.
        }
        finally
        {
            _initialWindowSettingsRestored = true;
            _restoringWindowSettings = false;
        }
    }

    private async Task<string?> LoadBrowserSettingsAsync()
    {
        if (_settingsRepository is null) return null;
        await _settingsRepository.InitializeAsync();
        return await _settingsRepository.GetAppSettingAsync(BrowserSettingsSettingKey);
    }

    private async Task SaveBrowserSettingsAsync(string json)
    {
        if (_settingsRepository is null) throw new InvalidOperationException("侧栏设置仓库尚未初始化。");
        await _settingsRepository.InitializeAsync();
        await _settingsRepository.SetAppSettingAsync(BrowserSettingsSettingKey, json);
    }

    private async Task RestoreQuotaVisibilityAsync()
    {
        if (_settingsRepository is null) return;
        try
        {
            var values = await _settingsRepository.GetAppSettingsAsync(
                [
                    SidebarQuotaVisibilitySettings.OpenAiOAuthSettingKey,
                    SidebarQuotaVisibilitySettings.GoogleOAuthSettingKey
                ]);
            var visibility = SidebarQuotaVisibilitySettings.FromStoredValues(
                values[SidebarQuotaVisibilitySettings.OpenAiOAuthSettingKey],
                values[SidebarQuotaVisibilitySettings.GoogleOAuthSettingKey]);
            await CostPageContent.SetQuotaVisibilityAsync(visibility);
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
        }
    }

    private async Task RestoreWindowBoundsAsync(SidebarWindowBounds bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _geometryGuard.IsLocked = false;
        if (AppWindow.Presenter is OverlappedPresenter presenter &&
            presenter.State != OverlappedPresenterState.Restored)
        {
            presenter.Restore();
        }

        var requestedRect = new RectInt32(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        var area = DisplayArea.GetFromRect(requestedRect, DisplayAreaFallback.Nearest);
        if (area is null) return;

        var initialScale = GetWindowDpiScale(handle) ??
                           (IsValidDpiScale(bounds.DpiScale) ? bounds.DpiScale!.Value : 1.0);
        var initialInset = EstimateFrameInset(initialScale);
        var minimumWidthDip = bounds.Locked ? SidebarWindowLayout.MinimumWidthDip : _minimumWidthDip;
        var work = area.WorkArea;
        var provisional = SidebarWindowLayout.ClampBounds(
            bounds.X,
            bounds.Y,
            bounds.Width,
            bounds.Height,
            work.X,
            work.Y,
            work.Width,
            work.Height,
            initialScale,
            initialInset,
            initialInset,
            minimumWidthDip);
        AppWindow.MoveAndResize(new RectInt32(provisional.X, provisional.Y, provisional.Width, provisional.Height));

        // Let the HWND process WM_DPICHANGED after moving to the saved display.
        await Task.Yield();

        var targetScale = GetWindowDpiScale(handle) ??
                          PageContent.XamlRoot?.RasterizationScale ??
                          (IsValidDpiScale(bounds.DpiScale) ? bounds.DpiScale!.Value : initialScale);
        var sourceScale = IsValidDpiScale(bounds.DpiScale) ? bounds.DpiScale!.Value : targetScale;
        var (targetWidth, targetHeight) = SidebarWindowLayout.ScaleAndClampSize(
            bounds.Width / sourceScale,
            bounds.Height / sourceScale,
            targetScale,
            minimumWidthDip);
        var hasFrameInsets = TryGetFrameInsets(handle, out var horizontalInset, out var bottomInset);
        if (!hasFrameInsets)
        {
            horizontalInset = EstimateFrameInset(targetScale);
            bottomInset = horizontalInset;
        }

        area = DisplayArea.GetFromRect(
                   new RectInt32(provisional.X, provisional.Y, provisional.Width, provisional.Height),
                   DisplayAreaFallback.Nearest) ?? area;
        work = area.WorkArea;
        var target = SidebarWindowLayout.ClampBounds(
            bounds.X,
            bounds.Y,
            targetWidth,
            targetHeight,
            work.X,
            work.Y,
            work.Width,
            work.Height,
            targetScale,
            horizontalInset,
            bottomInset,
            minimumWidthDip);

        var currentPosition = AppWindow.Position;
        var currentSize = AppWindow.Size;
        if (currentPosition.X != target.X || currentPosition.Y != target.Y ||
            currentSize.Width != target.Width || currentSize.Height != target.Height)
        {
            AppWindow.MoveAndResize(new RectInt32(target.X, target.Y, target.Width, target.Height));
        }

        _committedBounds = bounds with
        {
            X = target.X,
            Y = target.Y,
            Width = target.Width,
            Height = target.Height,
            DpiScale = targetScale,
            IsMaximized = false
        };
    }

    private void ApplyVisibleFrameClamp(bool locked = false, (int Width, int Height)? requestedSize = null)
    {
        if (AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Restored }) return;

        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var dpiScale = GetWindowDpiScale(handle) ??
                       (IsValidDpiScale(_committedBounds.DpiScale) ? _committedBounds.DpiScale!.Value : 1.0);
        var hasFrameInsets = TryGetFrameInsets(handle, out var horizontalInset, out var bottomInset);
        if (!hasFrameInsets)
        {
            horizontalInset = EstimateFrameInset(dpiScale);
            bottomInset = horizontalInset;
        }

        var current = _committedBounds;
        var area = GetCurrentDisplayArea();
        if (area is null) return;

        var work = area.WorkArea;
        var target = SidebarWindowLayout.ClampBounds(
            current.X,
            current.Y,
            requestedSize?.Width ?? current.Width,
            requestedSize?.Height ?? current.Height,
            work.X,
            work.Y,
            work.Width,
            work.Height,
            dpiScale,
            horizontalInset,
            bottomInset,
            locked ? SidebarWindowLayout.MinimumWidthDip : _minimumWidthDip);
        var position = AppWindow.Position;
        var size = AppWindow.Size;
        if (position.X == target.X && position.Y == target.Y &&
            size.Width == target.Width && size.Height == target.Height)
            return;

        AppWindow.MoveAndResize(new RectInt32(target.X, target.Y, target.Width, target.Height));
        _committedBounds = current with
        {
            X = target.X,
            Y = target.Y,
            Width = target.Width,
            Height = target.Height,
            DpiScale = dpiScale
        };
    }

    private static int EstimateFrameInset(double dpiScale)
        => Math.Max(0, (int)Math.Round(7 * dpiScale, MidpointRounding.AwayFromZero));

    private static bool IsValidDpiScale(double? dpiScale)
        => dpiScale.HasValue && double.IsFinite(dpiScale.Value) && dpiScale.Value > 0;

    private static double? GetWindowDpiScale(IntPtr handle)
    {
        var dpi = GetDpiForWindow(handle);
        return dpi == 0 ? null : dpi / 96.0;
    }

    private bool TryGetFrameInsets(IntPtr handle, out int horizontalInset, out int bottomInset)
    {
        horizontalInset = 0;
        bottomInset = 0;
        if (!GetWindowRect(handle, out var windowRect) ||
            DwmGetWindowAttribute(
                handle,
                DwmwaExtendedFrameBounds,
                out var visibleRect,
                Marshal.SizeOf<NativeRect>()) != 0)
            return false;

        horizontalInset = Math.Max(
            0,
            Math.Max(visibleRect.Left - windowRect.Left, windowRect.Right - visibleRect.Right));
        bottomInset = Math.Max(0, windowRect.Bottom - visibleRect.Bottom);
        return visibleRect.Right > visibleRect.Left && visibleRect.Bottom > visibleRect.Top;
    }

    private static (int X, int Y, int Width, int Height)? TryGetWindowNormalBounds(IntPtr handle)
    {
        var placement = new NativeWindowPlacement { Length = (uint)Marshal.SizeOf<NativeWindowPlacement>() };
        if (!GetWindowPlacement(handle, ref placement)) return null;

        var normal = placement.NormalPosition;
        var width = normal.Right - normal.Left;
        var height = normal.Bottom - normal.Top;
        if (width <= 0 || height <= 0) return null;

        var monitor = MonitorFromWindow(handle, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero) return null;

        var monitorInfo = new NativeMonitorInfo { Size = (uint)Marshal.SizeOf<NativeMonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo)) return null;
        return (
            ClampCoordinate((long)monitorInfo.Work.Left + normal.Left),
            ClampCoordinate((long)monitorInfo.Work.Top + normal.Top),
            width,
            height);
    }

    private const uint MonitorDefaultToNearest = 2;

    private static int ClampCoordinate(long coordinate)
        => (int)Math.Clamp(coordinate, int.MinValue, int.MaxValue);

    private async Task<bool> PersistWindowSettingsAsync()
        => await PersistWindowSettingsAsync(CaptureCurrentBoundsSnapshot());

    private SidebarWindowBounds CaptureCurrentBoundsSnapshot()
    {
        try
        {
            var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var presenterState = AppWindow.Presenter is OverlappedPresenter presenter
                ? presenter.State
                : OverlappedPresenterState.Restored;
            var visible = AppWindow.IsVisible;
            var minimized = IsIconic(handle) || presenterState == OverlappedPresenterState.Minimized;
            var maximized = presenterState == OverlappedPresenterState.Maximized;
            var captureLiveBounds = SidebarWindowLayout.ShouldCaptureLiveBounds(visible, minimized, maximized);
            if (visible && !minimized)
            {
                var position = captureLiveBounds ? AppWindow.Position : default;
                var size = captureLiveBounds ? AppWindow.Size : default;
                var dpiScale = GetWindowDpiScale(handle) ?? PageContent.XamlRoot?.RasterizationScale;
                _committedBounds = SidebarWindowLayout.ResolveSnapshotForPersistence(
                    _committedBounds,
                    visible,
                    minimized,
                    maximized,
                    position.X,
                    position.Y,
                    size.Width,
                    size.Height,
                    dpiScale,
                    _layoutLocked,
                    maximized ? TryGetWindowNormalBounds(handle) : null);
            }
            else
            {
                _committedBounds = SidebarWindowLayout.ResolveSnapshotForPersistence(
                    _committedBounds,
                    visible,
                    minimized,
                    maximized,
                    0,
                    0,
                    0,
                    0,
                    null,
                    _layoutLocked);
            }
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
            _committedBounds = _committedBounds with { Locked = _layoutLocked };
        }

        return _committedBounds;
    }

    private async Task<bool> PersistWindowSettingsAsync(SidebarWindowBounds snapshot)
    {
        var revision = Interlocked.Increment(ref _boundsPersistenceRevision);
        try
        {
            if (_settingsRepository is null) return false;
            await _layoutPersistenceLock.WaitAsync();
            try
            {
                if (revision < _lastPersistedBoundsRevision ||
                    revision < Interlocked.Read(ref _boundsPersistenceRevision))
                    return true;
                await _settingsRepository.InitializeAsync();
                if (revision < _lastPersistedBoundsRevision ||
                    revision < Interlocked.Read(ref _boundsPersistenceRevision))
                    return true;
                await _settingsRepository.SetAppSettingAsync(
                    BoundsSettingKey,
                    SidebarWindowLayout.SerializeBounds(snapshot));
                _lastPersistedBoundsRevision = revision;
                return true;
            }
            finally
            {
                _layoutPersistenceLock.Release();
            }
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
            return false;
        }
    }

    private void NonClientPointerSource_WindowRectChanging(
        InputNonClientPointerSource sender,
        WindowRectChangingEventArgs args)
    {
        if (!SidebarWindowLayout.ShouldBlockGeometryMessage(
                _layoutLocked && !_restoringWindowSettings && !_applyingLayoutLock,
                SidebarWindowGeometryGuard.WindowPosChanging))
            return;
        args.AllowRectChange = false;
    }

    private void OnPageLoadedForDpi(object sender, RoutedEventArgs args)
    {
        if (_windowClosed || PageContent.XamlRoot is not { } root) return;
        if (!ReferenceEquals(root, _dpiRoot))
        {
            if (_dpiRoot is not null) _dpiRoot.Changed -= OnSidebarXamlRootChanged;
            _dpiRoot = root;
            _dpiRoot.Changed += OnSidebarXamlRootChanged;
        }
        OnSidebarXamlRootChanged(root, null);
    }

    private void OnSidebarXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs? args)
    {
        if (_windowClosed || _layoutLocked || _restoringWindowSettings ||
            Math.Abs(sender.RasterizationScale - _preferredMinimumScale) < 0.001)
            return;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
            ApplyPreferredMinimumSize(presenter);
    }

    private void ApplyPreferredMinimumSize(OverlappedPresenter presenter)
    {
        var scale = GetWindowDpiScale(WinRT.Interop.WindowNative.GetWindowHandle(this)) ??
                    PageContent.XamlRoot?.RasterizationScale ??
                    1.0;
        if (_layoutLocked) return;
        var minimumWidth = GetEffectiveMinimumWidthPixels(scale);
        if (presenter.PreferredMinimumWidth != minimumWidth)
            presenter.PreferredMinimumWidth = minimumWidth;
        presenter.PreferredMinimumHeight = (int)Math.Ceiling(SidebarWindowLayout.MinimumHeightDip * scale);
        _preferredMinimumScale = scale;
    }

    private int GetEffectiveMinimumWidthPixels(double scale)
        => SidebarWindowLayout.GetMinimumWidthPixels(_minimumWidthDip, scale, GetCurrentWorkAreaWidth());

    private int GetCurrentWorkAreaWidth()
        => GetCurrentDisplayArea()?.WorkArea.Width ?? int.MaxValue;

    private DisplayArea? GetCurrentDisplayArea()
    {
        var position = AppWindow.Position;
        var size = AppWindow.Size;
        return DisplayArea.GetFromRect(
            new RectInt32(position.X, position.Y, size.Width, size.Height), DisplayAreaFallback.Nearest);
    }

    internal async Task ApplyMinimumWidthAsync(int minimumWidthDip)
    {
        await _initializationTask;
        if (_windowClosed) return;

        _minimumWidthDip = minimumWidthDip;
        if (!_layoutLocked && !_restoringWindowSettings) EnforceMinimumWidth();
    }

    private void TryEnforceMinimumWidth()
    {
        try { EnforceMinimumWidth(); }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
        }
    }

    private void EnforceMinimumWidth()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;

        ApplyPreferredMinimumSize(presenter);
        if (presenter.State == OverlappedPresenterState.Restored && AppWindow.IsVisible &&
            presenter.PreferredMinimumWidth is { } minimumWidth && AppWindow.Size.Width < minimumWidth)
        {
            _committedBounds = CaptureCurrentBoundsSnapshot();
            ApplyVisibleFrameClamp();
        }
    }

    private void LayoutLockButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (!_initialWindowSettingsRestored || _restoringWindowSettings || _layoutLockSaveInFlight) return;
        _layoutLockSaveInFlight = true;
        LayoutLockButton.IsEnabled = false;
        var previousLocked = _layoutLocked;
        var requestedLocked = LayoutLockButton.IsChecked == true;
        try
        {
            SetLayoutLocked(requestedLocked);
            _boundsDebounceTimer.Stop();
            if (await PersistWindowSettingsAsync())
            {
                if (!requestedLocked) TryEnforceMinimumWidth();
                return;
            }

            SetLayoutLocked(previousLocked);
            await ShowLayoutLockFailureAsync();
        }
        catch (Exception exception)
        {
            SetLayoutLocked(previousLocked);
            await ShowLayoutLockFailureAsync(exception);
        }
        finally
        {
            LayoutLockButton.IsEnabled = true;
            _layoutLockSaveInFlight = false;
        }
    }, nameof(LayoutLockButton_Click));

    private void SetLayoutLocked(bool locked)
    {
        if (_applyingLayoutLock) return;
        _applyingLayoutLock = true;
        try
        {
            if (AppWindow.Presenter is not OverlappedPresenter presenter) return;

            presenter.IsResizable = !locked;
            presenter.IsMaximizable = !locked;
            _geometryGuard.IsLocked = locked;
            _layoutLocked = locked;
            if (locked)
            {
                presenter.PreferredMinimumWidth = null;
                presenter.PreferredMinimumHeight = null;
                presenter.PreferredMaximumWidth = null;
                presenter.PreferredMaximumHeight = null;
            }
            else
            {
                ApplyPreferredMinimumSize(presenter);
            }

            _committedBounds = CaptureCurrentBoundsSnapshot();
            LayoutLockButton.IsChecked = locked;
            ToolTipService.SetToolTip(LayoutLockButton, SidebarWindowLayout.GetLockToolTip(locked));
            AutomationProperties.SetName(LayoutLockButton, SidebarWindowLayout.GetLockAutomationName(locked));
        }
        finally
        {
            _applyingLayoutLock = false;
        }
    }

    private MenuFlyout CreateBrowserToolbarContextFlyout()
    {
        var flyout = new MenuFlyout();
        var item = new MenuFlyoutItem { Text = "显示浏览器工具栏" };
        AutomationProperties.SetAutomationId(item, "SidebarBrowserRevealToolbarMenuItem");
        item.Click += (_, _) => UiAsyncEventGuard.RunSafe(() =>
        {
            if (flyout.IsOpen)
            {
                void OnClosed(object? _, object __)
                {
                    flyout.Closed -= OnClosed;
                    DispatcherQueue.TryEnqueue(RevealBrowserToolbarFromFallback);
                }

                flyout.Closed += OnClosed;
                flyout.Hide();
            }
            else
            {
                DispatcherQueue.TryEnqueue(RevealBrowserToolbarFromFallback);
            }
        }, "InspirationWindow.HamburgerRevealBrowserToolbar");
        flyout.Items.Add(item);
        return flyout;
    }

    private void RevealBrowserToolbarFromFallback()
    {
        if (_windowClosed || _selectedTab != SidebarTab.Browser) return;
        HideProjectPicker();
        BrowserPageContent.RevealToolbarForInput();
    }

    private MenuFlyout CreateFilesToolbarContextFlyout()
    {
        var flyout = new MenuFlyout();
        var item = new MenuFlyoutItem { Text = "显示文件工具栏" };
        AutomationProperties.SetAutomationId(item, "SidebarFilesRevealToolbarMenuItem");
        item.Click += (_, _) => UiAsyncEventGuard.RunSafe(() =>
        {
            if (flyout.IsOpen)
            {
                void OnClosed(object? _, object __)
                {
                    flyout.Closed -= OnClosed;
                    DispatcherQueue.TryEnqueue(RevealFilesToolbarFromFallback);
                }

                flyout.Closed += OnClosed;
                flyout.Hide();
            }
            else
            {
                DispatcherQueue.TryEnqueue(RevealFilesToolbarFromFallback);
            }
        }, "InspirationWindow.HamburgerRevealFilesToolbar");
        flyout.Items.Add(item);
        return flyout;
    }

    private void RevealFilesToolbarFromFallback()
    {
        if (_windowClosed || _selectedTab != SidebarTab.Files) return;
        HideProjectPicker();
        FilesPageContent.RevealToolbarForInput();
    }

    private void PageNavigationButton_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
        {
            if (e.GetCurrentPoint(PageNavigationButton).Properties.IsLeftButtonPressed)
            {
                if (_selectedTab == SidebarTab.Git && !GitPageContent.IsGitMenuOpen) GitPageContent.CancelMenuHover();
                _pageNavigationActivationVersion++;
                _pendingPageNavigationActivation = SidebarHeaderActivationSource.Mouse;
            }
            return;
        }

        _pageNavigationActivationVersion++;
        _pendingPageNavigationActivation = SidebarHeaderActivationSource.TouchOrPen;
    }

    private void PageNavigationButton_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var version = _pageNavigationActivationVersion;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () =>
        {
            if (_pageNavigationActivationVersion == version)
                _pendingPageNavigationActivation = SidebarHeaderActivationSource.KeyboardOrAssistive;
        });
    }

    private void PageNavigationButton_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        _pageNavigationActivationVersion++;
        _pendingPageNavigationActivation = SidebarHeaderActivationSource.KeyboardOrAssistive;
    }

    private void PageNavigationButton_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is Windows.System.VirtualKey.Space or Windows.System.VirtualKey.Enter)
        {
            _pageNavigationActivationVersion++;
            _pendingPageNavigationActivation = SidebarHeaderActivationSource.KeyboardOrAssistive;
        }
    }

    private SidebarHeaderActivationSource ConsumePageNavigationActivationSource()
    {
        var source = _pendingPageNavigationActivation;
        _pageNavigationActivationVersion++;
        _pendingPageNavigationActivation = SidebarHeaderActivationSource.KeyboardOrAssistive;
        return source;
    }

    private void PageNavigationButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var activationSource = ConsumePageNavigationActivationSource();
        if (_selectedTab == SidebarTab.Browser)
        {
            HideProjectPicker();
            BrowserPageContent.ToggleToolbarFromHeader();
            return;
        }

        if (_selectedTab == SidebarTab.Files)
        {
            HideProjectPicker();
            switch (SidebarHeaderState.ResolveFilesHeaderClickAction(HeaderAction, activationSource))
            {
                case SidebarFilesHeaderClickAction.NavigateBack:
                    FilesPageContent.DismissToolbarImmediate();
                    await FilesPageContent.NavigateToPrimaryPageAsync();
                    break;
                case SidebarFilesHeaderClickAction.ToggleToolbar:
                    FilesPageContent.ToggleToolbarFromHeader(
                        focusOnOpen: activationSource == SidebarHeaderActivationSource.KeyboardOrAssistive);
                    break;
            }
            return;
        }

        if (HeaderAction == SidebarHeaderAction.Back)
        {
            HideProjectPicker();
            if (_navigationPage is { } page) await page.NavigateToPrimaryPageAsync();
            return;
        }

        if (HeaderAction == SidebarHeaderAction.CancelSelection)
        {
            HideProjectPicker();
            PageContent.CancelMergeSelection();
            return;
        }

        if (_selectedTab == SidebarTab.Git)
        {
            GitPageContent.ToggleGitMenu(focusOnOpen: activationSource == SidebarHeaderActivationSource.KeyboardOrAssistive);
            return;
        }

        if (IsProjectPickerLogicallyOpen)
        {
            HideProjectPicker();
            return;
        }

        var requestVersion = ++_projectMenuRequestVersion;
        if (await RefreshProjectCardsAsync())
        {
            // Entering merge-selection mode while the list loads must not re-open the menu.
            if (SidebarHeaderState.CanOpenProjectMenu(HeaderAction, requestVersion, _projectMenuRequestVersion))
                ShowProjectPicker();
        }
    }, nameof(PageNavigationButton_Click));

    private async Task OpenProjectPickerFromPageAsync()
    {
        if (_selectedTab == SidebarTab.Files)
            return;
        var requestVersion = ++_projectMenuRequestVersion;
        bool IsCurrent() => !_windowClosed && !_allowClose && _selectedTab == SidebarTab.Git &&
            !GitPageContent.IsGitMenuOpen &&
            AppWindow.IsVisible && !IsIconic(WinRT.Interop.WindowNative.GetWindowHandle(this)) &&
            SidebarHeaderState.CanOpenProjectMenu(HeaderAction, requestVersion, _projectMenuRequestVersion);

        if (IsCurrent() && await RefreshProjectCardsAsync(IsCurrent) && IsCurrent())
        {
            ShowProjectPicker();
            if (IsProjectPickerLogicallyOpen &&
                !ProjectListView.Focus(FocusState.Programmatic) &&
                FocusManager.FindFirstFocusableElement(ProjectPickerBorder) is Control firstControl)
                firstControl.Focus(FocusState.Programmatic);
        }
    }

    private void ProjectMenuButton_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var behavior = SidebarHeaderState.ResolveHamburgerHoverBehavior(
            HeaderAction,
            _selectedTab,
            IsProjectPickerLogicallyOpen,
            e.Pointer.PointerDeviceType == PointerDeviceType.Mouse);

        if (behavior == SidebarHamburgerHoverBehavior.BrowserToolbarDwell)
        {
            _pointerOverProjectMenuButton = false;
            FilesPageContent.NotifyHamburgerPointerExited();
            BrowserPageContent.NotifyHamburgerPointerEntered();
            return;
        }

        if (behavior == SidebarHamburgerHoverBehavior.FilesToolbarDwell)
        {
            _pointerOverProjectMenuButton = false;
            BrowserPageContent.NotifyHamburgerPointerExited();
            FilesPageContent.NotifyHamburgerPointerEntered();
            return;
        }

        if (behavior == SidebarHamburgerHoverBehavior.GitMenuDwell)
        {
            _pointerOverProjectMenuButton = false;
            if (!IsElementSelectionActive)
                GitPageContent.StartMenuHover();
            return;
        }

        BrowserPageContent.NotifyHamburgerPointerExited();
        FilesPageContent.NotifyHamburgerPointerExited();
        if (behavior != SidebarHamburgerHoverBehavior.ProjectMenu)
        {
            _pointerOverProjectMenuButton = false;
            return;
        }

        _pointerOverProjectMenuButton = true;
        _projectPickerCloseTimer?.Stop();
        if (_projectPickerVisualPhase == SidebarProjectPickerVisualPhase.Closing)
        {
            ShowProjectPicker();
            return;
        }
        if (IsProjectPickerLogicallyOpen) return;
        var requestVersion = ++_projectMenuRequestVersion;
        if (await RefreshProjectCardsAsync())
        {
            if (_pointerOverProjectMenuButton && SidebarHeaderState.CanOpenProjectMenu(HeaderAction, requestVersion, _projectMenuRequestVersion))
                ShowProjectPicker();
        }
    }, nameof(ProjectMenuButton_PointerEntered));

    private void PageNavigationButton_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        // A pointer moving across the WebView boundary can reach the button
        // without a fresh enter event. Start dwell on an actual mouse move too.
        if (_selectedTab == SidebarTab.Browser &&
            HeaderAction == SidebarHeaderAction.ProjectMenu &&
            !IsProjectPickerLogicallyOpen &&
            e.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
        {
            BrowserPageContent.NotifyHamburgerPointerEntered();
        }
        else if (_selectedTab == SidebarTab.Files &&
                 e.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
        {
            FilesPageContent.NotifyHamburgerPointerEntered();
        }
    }

    private void ProjectMenuButton_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _pointerOverProjectMenuButton = false;
        BrowserPageContent.NotifyHamburgerPointerExited();
        FilesPageContent.NotifyHamburgerPointerExited();
        GitPageContent.CancelMenuHover();
        ScheduleProjectPickerClose();
    }

    private void ProjectPickerBorder_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _pointerOverProjectMenu = true;
        _projectPickerCloseTimer?.Stop();
        if (_projectPickerVisualPhase == SidebarProjectPickerVisualPhase.Closing)
            ShowProjectPicker();
    }

    private void ProjectPickerBorder_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _pointerOverProjectMenu = false;
        ScheduleProjectPickerClose();
    }

    private bool IsElementSelectionActive => _elementMarker?.IsMarking == true;

    private bool IsProjectPickerLogicallyOpen =>
        ProjectPickerPopup.Visibility == Visibility.Visible &&
        SidebarProjectPickerState.IsLogicallyOpen(_projectPickerVisualPhase);

    private void OnElementMarkerActiveChanged(bool isActive)
    {
        if (_windowClosed)
            return;

        BrowserPageContent.SetElementSelectionActive(isActive);
        FilesPageContent.SetElementSelectionActive(isActive);
        GitPageContent.SetElementSelectionActive(isActive);
        if (isActive)
        {
            _projectPickerCloseTimer?.Stop();
            if (ProjectPickerPopup.Visibility == Visibility.Visible &&
                _projectPickerVisualPhase == SidebarProjectPickerVisualPhase.Closing)
            {
                ShowProjectPickerImmediate();
            }
            return;
        }

        if (IsProjectPickerLogicallyOpen)
        {
            SyncProjectPickerPointerStateAfterElementSelection();
            if (!_pointerOverProjectMenuButton && !_pointerOverProjectMenu)
                ScheduleProjectPickerClose();
        }
    }

    private void SyncProjectPickerPointerStateAfterElementSelection()
    {
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (handle == IntPtr.Zero ||
            ContentHost.XamlRoot is not { RasterizationScale: > 0 } root ||
            !GetCursorPos(out var screen))
        {
            return;
        }

        var origin = new NativePoint();
        if (!ClientToScreen(handle, ref origin))
            return;

        var pointer = new Windows.Foundation.Point(
            (screen.X - (double)origin.X) / root.RasterizationScale,
            (screen.Y - (double)origin.Y) / root.RasterizationScale);

        _pointerOverProjectMenuButton = ContainsVisualBounds(PageNavigationButton, pointer);
        _pointerOverProjectMenu = ContainsVisualBounds(ProjectPickerBorder, pointer);

        static bool ContainsVisualBounds(FrameworkElement? element, Windows.Foundation.Point point)
        {
            if (element is not { Visibility: Visibility.Visible, ActualWidth: > 0, ActualHeight: > 0 })
                return false;
            try
            {
                var bounds = element.TransformToVisual(null).TransformBounds(
                    new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
                return bounds.Contains(point);
            }
            catch
            {
                return false;
            }
        }
    }

    private void WindowRoot_ProjectPickerPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_windowClosed || IsElementSelectionActive)
            return;

        if (_selectedTab == SidebarTab.Git && GitPageContent.IsGitMenuOpen &&
            e.OriginalSource is DependencyObject gitSource &&
            !IsVisualDescendantOf(gitSource, GitPageContent.MenuSurface) &&
            !IsVisualDescendantOf(gitSource, PageNavigationButton))
        {
            GitPageContent.DismissGitMenu();
        }

        if (!IsProjectPickerLogicallyOpen)
            return;

        if (e.OriginalSource is DependencyObject source &&
            (IsVisualDescendantOf(source, ProjectPickerBorder) || IsVisualDescendantOf(source, PageNavigationButton)))
        {
            return;
        }

        HideProjectPicker();
    }

    private void WindowRoot_GitMenuPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_windowClosed && !IsElementSelectionActive && _selectedTab == SidebarTab.Git &&
            e.Key == Windows.System.VirtualKey.Escape && GitPageContent.TryDismissRootSelector())
            e.Handled = true;
    }

    private void WindowRoot_ProjectPickerKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_windowClosed || e.Handled || e.Key != Windows.System.VirtualKey.Escape || IsElementSelectionActive)
            return;

        if (_selectedTab == SidebarTab.Git && GitPageContent.IsGitMenuOpen && !GitPageContent.IsRootSelectorOpen)
        {
            e.Handled = true;
            GitPageContent.DismissGitMenu();
            PageNavigationButton.Focus(FocusState.Keyboard);
            return;
        }

        if (_selectedTab == SidebarTab.Files && FilesPageContent.IsToolbarLogicallyOpen)
        {
            e.Handled = true;
            FilesPageContent.DismissToolbarFromKeyboard();
            PageNavigationButton.Focus(FocusState.Programmatic);
            return;
        }

        if (!IsProjectPickerLogicallyOpen)
            return;

        e.Handled = true;
        HideProjectPicker();
        PageNavigationButton.Focus(FocusState.Programmatic);
    }

    private static bool IsVisualDescendantOf(DependencyObject element, DependencyObject ancestor)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor))
                return true;
        }
        return false;
    }

    private void ScheduleProjectPickerClose()
    {
        if (SidebarProjectPickerState.ShouldSuppressDismissal(IsElementSelectionActive) ||
            _pointerOverProjectMenuButton ||
            _pointerOverProjectMenu ||
            !IsProjectPickerLogicallyOpen)
        {
            return;
        }

        _projectPickerCloseTimer?.Stop();
        _projectPickerCloseTimer?.Start();
    }

    private void ShowProjectPicker()
    {
        if (_selectedTab == SidebarTab.Files || HeaderAction != SidebarHeaderAction.ProjectMenu) return;
        ConfigureProjectMenuForTab();

        switch (SidebarProjectPickerState.ResolveShowAction(
                    _projectPickerVisualPhase,
                    AreSidebarAnimationsEnabled()))
        {
            case SidebarProjectPickerTransitionAction.AnimateOpen:
                StartProjectPickerEntranceAnimation();
                break;
            case SidebarProjectPickerTransitionAction.ShowImmediate:
                ShowProjectPickerImmediate();
                break;
        }
    }

    private void HideProjectPicker() => HideProjectPickerCore(hideImmediately: false);

    private void HideProjectPickerImmediate() => HideProjectPickerCore(hideImmediately: true);

    private void HideProjectPickerCore(bool hideImmediately)
    {
        ++_projectMenuRequestVersion;
        if (hideImmediately || !IsElementSelectionActive)
        {
            _projectPickerCloseTimer?.Stop();
            _pointerOverProjectMenuButton = false;
            _pointerOverProjectMenu = false;
        }

        switch (SidebarProjectPickerState.ResolveHideAction(
                    _projectPickerVisualPhase,
                    hideImmediately,
                    AreSidebarAnimationsEnabled(),
                    IsElementSelectionActive))
        {
            case SidebarProjectPickerTransitionAction.AnimateClose:
                StartProjectPickerExitAnimation();
                break;
            case SidebarProjectPickerTransitionAction.HideImmediate:
                ApplyProjectPickerCollapsedImmediate();
                break;
        }
    }

    private bool AreSidebarAnimationsEnabled()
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

    private void ShowProjectPickerImmediate()
    {
        StopProjectPickerAnimation();
        ResetProjectPickerVisuals();
        _projectPickerVisualPhase = SidebarProjectPickerVisualPhase.Open;
        ProjectPickerPopup.Visibility = Visibility.Visible;
        UpdateHeaderCorners();
    }

    private void ApplyProjectPickerCollapsedImmediate()
    {
        ProjectPickerPopup.Visibility = Visibility.Collapsed;
        DispatcherQueue.TryEnqueue(MarkForegroundTerminalViewed);
        UpdateHeaderCorners();
        ResetProjectPickerVisuals();
        StopProjectPickerAnimation();
        _projectPickerVisualPhase = SidebarProjectPickerVisualPhase.Closed;
    }

    private void StartProjectPickerEntranceAnimation()
    {
        var fromClosed = _projectPickerVisualPhase == SidebarProjectPickerVisualPhase.Closed;
        var liveOffset = ProjectPickerTransform.Y;
        var generation = StopProjectPickerAnimation();

        _projectPickerVisualPhase = SidebarProjectPickerVisualPhase.Opening;
        ProjectPickerPopup.IsHitTestVisible = true;
        ProjectPickerPopup.Visibility = Visibility.Visible;
        UpdateHeaderCorners();
        ProjectPickerBorder.Measure(new Windows.Foundation.Size(ContentHost.ActualWidth, ContentHost.ActualHeight));
        var motion = SidebarTopSlide.Resolve(ProjectPickerBorder.DesiredSize.Height, ContentHost.ActualHeight,
            liveOffset, opening: true, fromClosed: fromClosed);
        ProjectPickerTransform.Y = motion.From;

        StartProjectPickerStoryboard(
            motion,
            SidebarTopSlide.EntranceDuration,
            EasingMode.EaseOut,
            generation,
            isClosing: false);
    }

    private void StartProjectPickerExitAnimation()
    {
        var motion = SidebarTopSlide.Resolve(ProjectPickerBorder.ActualHeight, ContentHost.ActualHeight,
            ProjectPickerTransform.Y, opening: false);
        var generation = StopProjectPickerAnimation();

        _projectPickerVisualPhase = SidebarProjectPickerVisualPhase.Closing;
        ProjectPickerPopup.IsHitTestVisible = false;
        ProjectPickerTransform.Y = motion.From;

        StartProjectPickerStoryboard(
            motion,
            SidebarTopSlide.ExitDuration,
            EasingMode.EaseIn,
            generation,
            isClosing: true);
    }

    private void StartProjectPickerStoryboard(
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
        Storyboard.SetTarget(slide, ProjectPickerTransform);
        Storyboard.SetTargetProperty(slide, "Y");

        var storyboard = new Storyboard();
        storyboard.Children.Add(slide);

        EventHandler<object> completed = (sender, _) => CompleteProjectPickerAnimation(sender, generation, isClosing);
        storyboard.Completed += completed;
        _projectPickerAnimationStoryboard = storyboard;
        _projectPickerAnimationCompletedHandler = completed;

        try
        {
            storyboard.Begin();
            if (isClosing) _projectPickerExitGuardTimer.Start();
        }
        catch (Exception)
        {
            if (isClosing) ApplyProjectPickerCollapsedImmediate();
            else ShowProjectPickerImmediate();
        }
    }

    private void CompleteProjectPickerAnimation(object? sender, long generation, bool isClosing)
    {
        if (_windowClosed ||
            generation != _projectPickerAnimationGeneration ||
            !ReferenceEquals(sender, _projectPickerAnimationStoryboard))
        {
            return;
        }

        if (isClosing)
        {
            if (_projectPickerVisualPhase == SidebarProjectPickerVisualPhase.Closing)
                ApplyProjectPickerCollapsedImmediate();
            return;
        }

        if (_projectPickerVisualPhase != SidebarProjectPickerVisualPhase.Opening)
            return;

        ResetProjectPickerVisuals();
        StopProjectPickerAnimation();
        _projectPickerVisualPhase = SidebarProjectPickerVisualPhase.Open;
    }

    private void ProjectPickerExitGuardTimer_Tick(DispatcherQueueTimer sender, object args) => UiAsyncEventGuard.RunSafe(() =>
    {
        sender.Stop();
        if (!_windowClosed && _projectPickerVisualPhase == SidebarProjectPickerVisualPhase.Closing)
            ApplyProjectPickerCollapsedImmediate();
    }, nameof(ProjectPickerExitGuardTimer_Tick));

    private void ResetProjectPickerVisuals()
    {
        ProjectPickerTransform.Y = 0.0;
        ProjectPickerPopup.IsHitTestVisible = true;
    }

    private long StopProjectPickerAnimation()
    {
        var generation = ++_projectPickerAnimationGeneration;
        _projectPickerExitGuardTimer.Stop();
        if (_projectPickerAnimationStoryboard is not { } storyboard) return generation;
        _projectPickerAnimationStoryboard = null;
        if (_projectPickerAnimationCompletedHandler is { } handler)
        {
            storyboard.Completed -= handler;
            _projectPickerAnimationCompletedHandler = null;
        }
        storyboard.Stop();
        return generation;
    }

    private SidebarPopupJoin? _popupJoin;

    private void ClearPopupJoin()
    {
        _popupJoin?.Dispose();
        _popupJoin = null;
    }

    private void UpdateHeaderCorners()
    {
        ClearPopupJoin();
        if (_windowClosed) return;

        var panel = ProjectPickerPopup.Visibility == Visibility.Visible ? ProjectPickerBorder
            : BrowserPageContent.IsToolbarSurfaceVisible ? BrowserPageContent.ToolbarSurface
            : FilesPageContent.IsToolbarSurfaceVisible ? FilesPageContent.ToolbarSurface
            : GitPageContent.IsMenuSurfaceVisible ? GitPageContent.MenuSurface
            : null;
        if (panel is not null)
            _popupJoin = new SidebarPopupJoin(TabHeaderSurface, panel, BackgroundSurface.CurrentRenderState,
                translucentBrowserPanel: ReferenceEquals(panel, BrowserPageContent.ToolbarSurface));
    }

    private void OnPageLevelChanged(SidebarPageLevel pageLevel)
    {
        var isPrimary = pageLevel == SidebarPageLevel.Primary;
        if (!isPrimary)
            HideProjectPicker();
        UpdateNavigationButtonState();
    }

    private SidebarHeaderAction HeaderAction => SidebarHeaderState.Resolve(
        _navigationPage?.PageLevel ?? SidebarPageLevel.Primary,
        _selectedTab == SidebarTab.Inspiration, PageContent.IsMergeSelectionActive);

    private void UpdateNavigationButtonState()
    {
        if (PageNavigationIcon is null || PageNavigationButton is null) return;
        string label;
        var isBrowserToolbar = false;
        if (HeaderAction == SidebarHeaderAction.Back)
        {
            label = "返回";
            PageNavigationIcon.Glyph = "\uE72B";
        }
        else if (HeaderAction == SidebarHeaderAction.CancelSelection)
        {
            label = "取消选择";
            PageNavigationIcon.Glyph = "\uE711";
            HideProjectPicker();
        }
        else
        {
            label = "打开项目菜单";
            PageNavigationIcon.Glyph = "\uE700";
            isBrowserToolbar = _selectedTab == SidebarTab.Browser;
            if (isBrowserToolbar) label = "显示或隐藏浏览器工具栏";
            if (_selectedTab == SidebarTab.Git) label = "打开 Git 菜单";
            if (_selectedTab == SidebarTab.Terminal) label = "打开终端菜单";
        }

        AutomationProperties.SetName(PageNavigationButton, label);
        if (isBrowserToolbar)
        {
            ToolTipService.SetToolTip(PageNavigationButton, label);
            AutomationProperties.SetHelpText(
                PageNavigationButton,
                "悬停或点击显示浏览器工具栏。");
            PageNavigationButton.ContextFlyout = _browserToolbarContextFlyout;
        }
        else if (_selectedTab == SidebarTab.Files)
        {
            var isPreviewBack = HeaderAction == SidebarHeaderAction.Back;
            if (!isPreviewBack)
            {
                label = "显示或隐藏文件工具栏";
                AutomationProperties.SetName(PageNavigationButton, label);
                ToolTipService.SetToolTip(PageNavigationButton, "悬停显示文件工具栏");
                AutomationProperties.SetHelpText(
                    PageNavigationButton,
                    "鼠标悬停显示文件工具栏；键盘、触控或右键可打开。");
            }
            else
            {
                ToolTipService.SetToolTip(PageNavigationButton, label);
                AutomationProperties.SetHelpText(
                    PageNavigationButton,
                    "点击返回文件列表；悬停、F6/Alt+M 或右键显示文件工具栏。");
            }
            PageNavigationButton.ContextFlyout = _filesToolbarContextFlyout;
        }
        else
        {
            ToolTipService.SetToolTip(PageNavigationButton, label);
            AutomationProperties.SetHelpText(PageNavigationButton,
                _selectedTab == SidebarTab.Git ? "悬停或点击打开 Git 菜单。" : string.Empty);
            PageNavigationButton.ContextFlyout = null;
        }
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        UpdatePageActivation();
        if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange || args.DidVisibilityChange)
            UpdateBackgroundHostState();
        if (_windowClosed || _allowClose || _restoringWindowSettings) return;

        var state = AppWindow.Presenter is OverlappedPresenter presenter
            ? presenter.State
            : OverlappedPresenterState.Restored;
        var visible = AppWindow.IsVisible;
        var minimized = IsIconic(WinRT.Interop.WindowNative.GetWindowHandle(this)) ||
                        state == OverlappedPresenterState.Minimized;
        if (!visible || minimized)
        {
            BrowserPageContent.NotifyHamburgerPointerExited();
            FilesPageContent.NotifyHamburgerPointerExited();
            BrowserPageContent.NotifySidebarHidden(minimized ? "sidebar_minimized" : "sidebar_hidden");
            _boundsDebounceTimer.Stop();
            return;
        }

        var geometryChanged = args.DidPositionChange || args.DidSizeChange;
        if (args.DidPositionChange && !_layoutLocked && AppWindow.Presenter is OverlappedPresenter movedPresenter)
            ApplyPreferredMinimumSize(movedPresenter);
        if (state == OverlappedPresenterState.Restored && geometryChanged)
        {
            _committedBounds = CaptureCurrentBoundsSnapshot();
            _boundsDebounceTimer.Stop();
            if (!_layoutLocked) _boundsDebounceTimer.Start();
            return;
        }

        if (state == OverlappedPresenterState.Maximized)
        {
            var wasMaximized = _committedBounds.IsMaximized;
            _committedBounds = CaptureCurrentBoundsSnapshot();
            if (geometryChanged || !wasMaximized)
            {
                _boundsDebounceTimer.Stop();
                if (!_layoutLocked) _boundsDebounceTimer.Start();
            }
        }
    }

    public async Task ApplyCustomDimensionsAsync(int widthDip, int heightDip)
    {
        await _initializationTask;
        if (_layoutLocked)
            throw new SidebarLayoutLockedException();
        if (_restoringWindowSettings)
            throw new InvalidOperationException("侧边栏正在恢复布局，请稍后重试。");
        if (AppWindow.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Restored } presenter)
            presenter.Restore();

        var scale = GetWindowDpiScale(WinRT.Interop.WindowNative.GetWindowHandle(this)) ??
                    PageContent.XamlRoot?.RasterizationScale ?? 1.0;
        _committedBounds = CaptureCurrentBoundsSnapshot();
        ApplyVisibleFrameClamp(requestedSize: SidebarWindowLayout.ScaleAndClampSize(widthDip, heightDip, scale, _minimumWidthDip));
        await PersistWindowSettingsAsync();
    }

    private async Task ShowLayoutLockFailureAsync(Exception? exception = null)
    {
        var message = exception is null
            ? "无法保存布局锁定状态，当前仍可调整窗口。请检查数据目录权限后重试。"
            : "无法保存布局锁定状态，当前仍可调整窗口。请检查数据目录权限后重试。\n\n" + exception.Message;
        await ShowProjectErrorAsync("无法保存布局锁定", message);
    }

    private void OpenMainWindow()
    {
        HideProjectPickerImmediate();
        if (Application.Current is App app)
            app.ShowMainWindow();
    }

    private void OpenMainWindowButton_Click(object sender, RoutedEventArgs e)
        => OpenMainWindow();

    private async Task<bool> RefreshProjectCardsAsync(Func<bool>? isCurrent = null)
    {
        try
        {
            if (_projectRepository is null) return false;
            var projects = await _projectRepository.ListAsync();
            if (isCurrent?.Invoke() == false) return false;
            _projectCards.Clear();
            foreach (var project in projects)
                _projectCards.Add(CreateProjectPickerCard(project));
            EmptyProjectListHint.Visibility = _projectCards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            return true;
        }
        catch (Exception exception)
        {
            // A Git handoff must not queue an error behind a newer modal interaction.
            if (isCurrent is null || (isCurrent() && !GatewayDialog.HasActiveDialog(PageContent.XamlRoot)))
                await ShowProjectErrorAsync("读取项目列表失败", exception.Message);
            return false;
        }
    }

    internal async Task RefreshProjectsFromCatalogAsync(
        string? archivedProjectId = null,
        IReadOnlyList<string>? archivedItemIds = null)
    {
        if (_windowClosed || _projectRepository is null) return;
        try
        {
            if (archivedItemIds is { Count: > 0 })
                PageContent.ClearAutoReviewTracking(archivedItemIds);

            var projects = await _projectRepository.ListAsync();
            _projectCards.Clear();
            foreach (var project in projects)
                _projectCards.Add(CreateProjectPickerCard(project));
            foreach (var project in projects)
                if (_projectTerminals.TryGetValue(InspirationWorkspace.ForProject(project.Id), out var terminal))
                    terminal.SetProject(project);
            EmptyProjectListHint.Visibility = _projectCards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (!string.IsNullOrWhiteSpace(_selectedProjectId))
            {
                var updated = projects.FirstOrDefault(project =>
                    string.Equals(project.Id, _selectedProjectId, StringComparison.Ordinal));
                if (updated is not null)
                {
                    UpdateProjectIdentity(updated.Name);
                    FilesPageContent.SetProject(updated);
                    SetTerminalProject(updated, directSwitch: false);
                    GitPageContent.SetProject(updated);
                    PageContent.Refresh();
                }
                else
                {
                    await TrySelectProjectAsync(null, persistSelection: true);
                    if (string.Equals(archivedProjectId, _selectedProjectId, StringComparison.Ordinal) || _selectedProjectId is null)
                        PageContent.Refresh();
                }
            }
            else
            {
                PageContent.Refresh();
            }
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
        }
    }

    private void SelectProjectButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if ((sender as FrameworkElement)?.Tag is not InspirationProject project || _projectRepository is null) return;
        var directTerminalSwitch = _selectedTab == SidebarTab.Terminal;
        HideProjectPickerImmediate();
        var latest = (await _projectRepository.ListAsync()).FirstOrDefault(item =>
            string.Equals(item.Id, project.Id, StringComparison.Ordinal));
        if (latest is null)
        {
            await RefreshProjectCardsAsync();
            await ShowProjectErrorAsync("找不到该项目", "该项目可能已在主窗口归档，已刷新项目列表。");
            return;
        }
        await TrySelectProjectAsync(latest, persistSelection: true, directTerminalSwitch: directTerminalSwitch);
    }, nameof(SelectProjectButton_Click));

    private void SelectUnboundProjectButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var directTerminalSwitch = _selectedTab == SidebarTab.Terminal;
        HideProjectPickerImmediate();
        await TrySelectProjectAsync(null, persistSelection: true, directTerminalSwitch: directTerminalSwitch);
    }, nameof(SelectUnboundProjectButton_Click));

    private async Task<bool> TrySelectProjectAsync(
        InspirationProject? project,
        bool persistSelection,
        bool waitForInitialization = true,
        bool directTerminalSwitch = false)
    {
        if (waitForInitialization)
        {
            try
            {
                await _initializationTask;
            }
            catch
            {
                // Initialization failures must not block later explicit project choices.
            }
        }

        if (_projectChangeInFlight) return false;
        _projectChangeInFlight = true;
        try
        {
            var scopeId = project is null ? InspirationWorkspace.Local : InspirationWorkspace.ForProject(project.Id);
            var switchResult = await PageContent.SwitchProjectScopeTrackedAsync(scopeId);
            if (!switchResult.Succeeded)
            {
                if (switchResult.RevealInspirationPage) SelectTab(SidebarTab.Inspiration);
                if (!string.IsNullOrWhiteSpace(switchResult.Message))
                    ShowSidebarMessage(switchResult.Message!, InfoBarSeverity.Warning);
                return false;
            }

            FilesPageContent.SetProject(project);
            SetTerminalProject(project, directTerminalSwitch);
            GitPageContent.SetProject(project);
            _selectedProjectId = project?.Id;
            BrowserPageContent.SetProjectContext(_selectedProjectId);
            if (_selectedTab == SidebarTab.Browser)
                BrowserPageContent.OnActivated(_selectedProjectId);
            UpdateProjectIdentity(project?.Name);
            HideProjectPicker();

            if (!persistSelection) return true;
            return await PersistSelectedProjectAsync(project?.Id ?? InspirationWorkspace.Local);
        }
        catch (Exception exception)
        {
            ShowSidebarMessage("切换项目失败：" + exception.Message, InfoBarSeverity.Error);
            return false;
        }
        finally
        {
            _projectChangeInFlight = false;
        }
    }

    private async Task<bool> PersistSelectedProjectAsync(string selectionId)
    {
        try
        {
            await _settingsRepository!.SetAppSettingAsync(SelectedProjectSettingKey, selectionId);
            return true;
        }
        catch (Exception exception)
        {
            ShowSidebarMessage("项目已切换，但未能记住本次选择：" + exception.Message, InfoBarSeverity.Warning);
            return false;
        }
    }

    private void ShowSidebarMessage(string message, InfoBarSeverity severity)
    {
        // The window owns no separate banner; reuse the visible page status surface
        // and fall back to the shared project dialog on the other tabs.
        if (_selectedTab == SidebarTab.Files) FilesPageContent.ShowTransientStatus(message, severity);
        else if (severity == InfoBarSeverity.Error || severity == InfoBarSeverity.Warning)
            _ = ShowProjectErrorAsync("项目", message);
    }

    private void UpdateProjectIdentity(string? projectName)
    {
        var titleProjectName = string.IsNullOrWhiteSpace(projectName) ? "未绑定" : projectName.Trim();
        var title = $"侧边栏-{titleProjectName}";
        AppWindow.Title = title;
        WindowTitleBar.Title = title;
    }

    private async Task ShowProjectErrorAsync(string title, string message)
    {
        try
        {
            HideProjectPicker();
            var dialog = new ContentDialog
            {
                Title = title,
                Content = message,
                CloseButtonText = "关闭",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = PageContent.XamlRoot
            };
            await GatewayDialog.ShowAsync(dialog);
        }
        catch
        {
            // Project picker failures must not tear down the inspiration window.
        }
    }

    private const uint GaRoot = 2;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr window, ref NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int command);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmGetWindowAttribute(
        IntPtr hWnd,
        int attribute,
        out NativeRect value,
        int valueSize);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowPlacement(IntPtr hWnd, ref NativeWindowPlacement placement);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref NativeMonitorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeWindowPlacement
    {
        public uint Length;
        public uint Flags;
        public uint ShowCommand;
        public NativePoint MinPosition;
        public NativePoint MaxPosition;
        public NativeRect NormalPosition;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMonitorInfo
    {
        public uint Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}

public sealed class SidebarLayoutLockedException : InvalidOperationException
{
    public SidebarLayoutLockedException()
        : base("侧边栏布局已锁定，请先解除锁定再调整尺寸。")
    {
    }
}

public sealed class ProjectPickerCard : System.ComponentModel.INotifyPropertyChanged
{
    private SidebarTerminalAttention _attention;
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    public InspirationProject Project { get; set; } = null!;
    public string Name => Project.Name;
    public string PathSummary => ProjectCatalogEditorState.FormatProjectFolderSummary(Project);
    public Visibility RunningDot => _attention == SidebarTerminalAttention.Running ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SuccessDot => _attention == SidebarTerminalAttention.Succeeded ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FailureDot => _attention == SidebarTerminalAttention.Failed ? Visibility.Visible : Visibility.Collapsed;
    public string TerminalStatusText => _attention switch
    {
        SidebarTerminalAttention.Running => "终端命令运行中",
        SidebarTerminalAttention.Succeeded => "终端命令成功，结果未读",
        SidebarTerminalAttention.Failed => "终端命令失败，结果未读",
        _ => string.Empty
    };

    internal void UpdateTerminalAttention(SidebarTerminalAttention attention)
    {
        if (_attention == attention) return;
        _attention = attention;
        foreach (var name in new[] { nameof(RunningDot), nameof(SuccessDot), nameof(FailureDot), nameof(TerminalStatusText) })
            PropertyChanged?.Invoke(this, new(name));
    }

    public ProjectPickerCard() { }

    public ProjectPickerCard(InspirationProject project) => Project = project;
}
