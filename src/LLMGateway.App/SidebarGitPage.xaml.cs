using System.Diagnostics;
using System.Runtime.InteropServices;
using LLMGateway.Core.Inspirations;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.UI;

namespace LLMGateway.App;

public sealed partial class SidebarGitPage : Page, ISidebarPageNavigation
{
    private readonly SidebarGitCliService _gitService = new();
    private readonly SidebarFilesRootState _rootState = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly SidebarFilesToolbarState _menuState = new();
    private readonly SidebarBrowserHoverTracker _hoverTracker = new();
    private readonly DispatcherQueueTimer _watcherDebounceTimer;
    private readonly DispatcherQueueTimer _menuTransitionTimer;
    private readonly DispatcherQueueTimer _menuExitGuardTimer;
    private readonly DispatcherQueueTimer _inspectorExitGuardTimer;
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();
    private readonly List<FileSystemWatcher> _gitWatchers = [];

    private CancellationTokenSource? _loadCts;
    private FrameworkElement? _menuTrigger;
    private IntPtr _sidebarWindowHandle;
    private bool _isActive;
    private bool _dirtyWhileInactive;
    private bool _includePrunable;
    private bool _updatingRootSelector;
    private bool _rootDropDownOpen;
    private bool _elementSelectionActive;
    private bool _hasAppearanceState;
    private MainWindowBackgroundRenderState _appearanceState;
    private bool _shutdown;
    private Storyboard? _menuAnimation;
    private EventHandler<object>? _menuAnimationCompleted;
    private SidebarBrowserToolbarVisualPhase _menuVisualPhase = SidebarBrowserToolbarVisualPhase.Closed;
    private long _menuAnimationGeneration;
    private Storyboard? _inspectorAnimation;
    private EventHandler<object>? _inspectorAnimationCompleted;
    private SidebarBrowserToolbarVisualPhase _inspectorVisualPhase = SidebarBrowserToolbarVisualPhase.Closed;
    private long _inspectorAnimationGeneration;

    private string? _watchedCommonGitDir;
    private GitDandelionSnapshot? _snapshot;
    private string? _selectedWorktreePath;
    private string? _selectedCommitSha;

    public SidebarGitPage()
    {
        InitializeComponent();
        _menuTransitionTimer = DispatcherQueue.CreateTimer();
        _menuTransitionTimer.Interval = TimeSpan.FromMilliseconds(25);
        _menuTransitionTimer.IsRepeating = true;
        _menuTransitionTimer.Tick += (_, _) => UiAsyncEventGuard.RunSafe(() =>
        {
            if (_shutdown) return;
            SyncMenuPointerExit();
            UpdateMenuHoverState();
        }, "SidebarGitPage.MenuTransitionTimer");
        _menuExitGuardTimer = DispatcherQueue.CreateTimer();
        _menuExitGuardTimer.Interval = SidebarTopSlide.ExitDuration + SidebarBrowserToolbarState.ExitGuardMargin;
        _menuExitGuardTimer.IsRepeating = false;
        _menuExitGuardTimer.Tick += (_, _) => UiAsyncEventGuard.RunSafe(() =>
        {
            _menuExitGuardTimer.Stop();
            if (!_shutdown && _menuVisualPhase == SidebarBrowserToolbarVisualPhase.Closing)
                ApplyMenuCollapsedImmediate();
        }, "SidebarGitPage.MenuExitGuard");
        _inspectorExitGuardTimer = DispatcherQueue.CreateTimer();
        _inspectorExitGuardTimer.Interval = SidebarBottomSlide.ExitDuration + SidebarBrowserToolbarState.ExitGuardMargin;
        _inspectorExitGuardTimer.IsRepeating = false;
        _inspectorExitGuardTimer.Tick += (_, _) => UiAsyncEventGuard.RunSafe(() =>
        {
            _inspectorExitGuardTimer.Stop();
            if (!_shutdown && _inspectorVisualPhase == SidebarBrowserToolbarVisualPhase.Closing)
                ApplyInspectorCollapsedImmediate();
        }, "SidebarGitPage.InspectorExitGuard");
        _watcherDebounceTimer = DispatcherQueue.CreateTimer();
        _watcherDebounceTimer.Interval = TimeSpan.FromMilliseconds(320);
        _watcherDebounceTimer.IsRepeating = false;
        _watcherDebounceTimer.Tick += (_, _) => UiAsyncEventGuard.RunSafe(() =>
        {
            if (_shutdown) return;
            if (_isActive)
                _ = RefreshSnapshotAsync();
            else
                _dirtyWhileInactive = true;
        }, "SidebarGitPage.WatcherDebounce");

        Loaded += (_, _) =>
        {
            if (_hasAppearanceState)
                ApplyMaterialSurfaces(_appearanceState);
        };
        ActualThemeChanged += (_, _) =>
        {
            if (_shutdown) return;
            if (_hasAppearanceState)
            {
                if (!IsMenuSurfaceVisible)
                    MaterialSurface.Apply(GitMenuPanel, _appearanceState, drawCardEdge: false);
                ApplyInspectorMaterial(_appearanceState);
            }
            if (_snapshot is not null)
                RenderDandelion();
        };
    }

    public SidebarPageLevel PageLevel => SidebarPageLevel.Primary;
    event Action<SidebarPageLevel>? ISidebarPageNavigation.PageLevelChanged { add { } remove { } }
    public event Action<string>? OpenTerminalDirectoryRequested;
    internal event Action? GitMenuOpening;
    internal event Action? MenuSurfaceVisibilityChanged;
    internal event Action? SwitchProjectRequested;

    internal bool IsGitMenuOpen =>
        GitMenuPanel.Visibility == Visibility.Visible &&
        SidebarFilesToolbarState.IsLogicallyOpen(_menuVisualPhase);
    internal bool IsMenuSurfaceVisible => GitMenuPanel.Visibility == Visibility.Visible;
    internal bool IsRootSelectorOpen => RootSelectorCombo.IsDropDownOpen;
    internal Border MenuSurface => GitMenuPanel;

    private bool IsInspectorLogicallyOpen =>
        InspectorCard.Visibility == Visibility.Visible &&
        SidebarFilesToolbarState.IsLogicallyOpen(_inspectorVisualPhase);

    private void GitOverlayHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        GitOverlayHost.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height)
        };
    }

    internal void ConfigureMenuTrigger(FrameworkElement? trigger, IntPtr windowHandle)
    {
        _menuTrigger = trigger ?? _menuTrigger;
        if (windowHandle != IntPtr.Zero)
            _sidebarWindowHandle = windowHandle;
    }

    internal bool TryDismissRootSelector()
    {
        if (!IsGitMenuOpen || !IsRootSelectorOpen) return false;
        RootSelectorCombo.IsDropDownOpen = false;
        RootSelectorCombo.Focus(FocusState.Keyboard);
        return true;
    }

    internal void AlignMenuWithHeader(Thickness insets)
    {
        GitMenuPanel.Margin = insets;
        GitMenuPanel.RegisterPropertyChangedCallback(VisibilityProperty,
            (_, _) => MenuSurfaceVisibilityChanged?.Invoke());
    }

    internal void StartMenuHover()
    {
        if (_shutdown || !_isActive || _elementSelectionActive || _hoverTracker.IsPointerOnTrigger) return;
        _hoverTracker.EnterTrigger();
        _menuState.ClearManualDismissal();
        UpdateMenuHoverState();
    }

    internal void CancelMenuHover()
    {
        if (_shutdown) return;
        if (_hoverTracker.IsPointerOnTrigger || _menuState.IsDwellPending || _menuState.IsExpanded)
        {
            _hoverTracker.ExitTrigger();
            UpdateMenuHoverState();
        }
    }

    internal void SetElementSelectionActive(bool active)
    {
        if (_shutdown) return;
        _elementSelectionActive = active;
        if (active)
        {
            _menuTransitionTimer.Stop();
            UpdateMenuHoverState();
            return;
        }

        if (IsGitMenuOpen)
        {
            SyncMenuPointerExit();
            UpdateMenuHoverState();
        }
    }

    internal void ToggleGitMenu(bool focusOnOpen)
    {
        if (IsGitMenuOpen)
        {
            DismissGitMenu();
            return;
        }

        _menuTransitionTimer.Stop();
        _menuState.SetManualVisibility(true);
        _menuState.Update(
            new SidebarFilesToolbarSignals(false, false, false, _rootDropDownOpen || RootSelectorCombo.IsDropDownOpen, _elementSelectionActive),
            _clock.Elapsed);
        ShowGitMenu(focusOnOpen);
    }

    internal void DismissGitMenu() => DismissGitMenuCore(hideImmediately: false);

    private void DismissGitMenuCore(bool hideImmediately)
    {
        _menuTransitionTimer.Stop();
        _hoverTracker.Reset();
        _rootDropDownOpen = false;
        _menuState.ResetManualVisibility();
        _menuState.Update(
            new SidebarFilesToolbarSignals(false, false, false, false, false),
            _clock.Elapsed,
            collapseImmediately: true);
        if (hideImmediately)
            ApplyMenuCollapsedImmediate();
        else
            StartMenuExit();
    }

    private void ShowGitMenu(bool focusOnOpen)
    {
        if (_shutdown || !_isActive || IsGitMenuOpen) return;
        GitMenuOpening?.Invoke();
        var fromClosed = _menuVisualPhase == SidebarBrowserToolbarVisualPhase.Closed;
        var liveOffset = GitMenuSlide.Y;
        var generation = StopMenuAnimation();

        _menuVisualPhase = SidebarBrowserToolbarVisualPhase.Opening;
        GitMenuPanel.IsHitTestVisible = true;
        GitMenuPanel.Visibility = Visibility.Visible;

        var hostHeight = GitOverlayHost.ActualHeight;
        var hostWidth = Math.Max(0, GitOverlayHost.ActualWidth - GitMenuPanel.Margin.Left - GitMenuPanel.Margin.Right);
        GitMenuPanel.Measure(new Size(hostWidth, hostHeight));
        var motion = SidebarTopSlide.Resolve(GitMenuPanel.DesiredSize.Height, hostHeight, liveOffset, opening: true, fromClosed: fromClosed);
        if (!AreAnimationsEnabled() || motion.From == motion.To)
        {
            GitMenuSlide.Y = 0;
            _menuVisualPhase = SidebarBrowserToolbarVisualPhase.Open;
        }
        else
        {
            GitMenuSlide.Y = motion.From;
            StartPanelSlide(
                GitMenuSlide,
                motion.From,
                motion.To,
                SidebarTopSlide.EntranceDuration,
                EasingMode.EaseOut,
                isClosing: false,
                generation,
                ref _menuAnimation,
                ref _menuAnimationCompleted,
                guardTimer: null,
                onComplete: CompleteMenuAnimation);
        }

        if (focusOnOpen)
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!IsGitMenuOpen || !_isActive || _shutdown) return;
                if (RootSelectorCombo.Visibility == Visibility.Visible && RootSelectorCombo.Focus(FocusState.Keyboard)) return;
                if (!RefreshButton.Focus(FocusState.Keyboard)) SwitchGitProjectButton.Focus(FocusState.Keyboard);
            });
    }

    private void StartMenuExit()
    {
        if (GitMenuPanel.Visibility != Visibility.Visible)
        {
            _menuVisualPhase = SidebarBrowserToolbarVisualPhase.Closed;
            return;
        }
        if (!AreAnimationsEnabled() || _shutdown || !_isActive)
        {
            ApplyMenuCollapsedImmediate();
            return;
        }
        if (_menuVisualPhase == SidebarBrowserToolbarVisualPhase.Closing)
            return;

        RootSelectorCombo.IsDropDownOpen = false;
        var panelHeight = GitMenuPanel.ActualHeight > 0 ? GitMenuPanel.ActualHeight : GitMenuPanel.DesiredSize.Height;
        var motion = SidebarTopSlide.Resolve(panelHeight, GitOverlayHost.ActualHeight, GitMenuSlide.Y, opening: false);
        var generation = StopMenuAnimation();

        _menuVisualPhase = SidebarBrowserToolbarVisualPhase.Closing;
        GitMenuPanel.IsHitTestVisible = false;
        GitMenuSlide.Y = motion.From;
        StartPanelSlide(
            GitMenuSlide,
            motion.From,
            motion.To,
            SidebarTopSlide.ExitDuration,
            EasingMode.EaseIn,
            isClosing: true,
            generation,
            ref _menuAnimation,
            ref _menuAnimationCompleted,
            _menuExitGuardTimer,
            CompleteMenuAnimation);
    }

    private void CompleteMenuAnimation(object? sender, long generation, bool isClosing)
    {
        if (_shutdown || generation != _menuAnimationGeneration || !ReferenceEquals(sender, _menuAnimation))
            return;

        if (isClosing)
        {
            if (_menuVisualPhase == SidebarBrowserToolbarVisualPhase.Closing)
                ApplyMenuCollapsedImmediate();
            return;
        }

        if (_menuVisualPhase != SidebarBrowserToolbarVisualPhase.Opening)
            return;

        StopMenuAnimation();
        GitMenuSlide.Y = 0;
        GitMenuPanel.IsHitTestVisible = true;
        _menuVisualPhase = SidebarBrowserToolbarVisualPhase.Open;
    }

    private void ApplyMenuCollapsedImmediate()
    {
        StopMenuAnimation();
        RootSelectorCombo.IsDropDownOpen = false;
        GitMenuPanel.Visibility = Visibility.Collapsed;
        GitMenuSlide.Y = 0;
        GitMenuPanel.IsHitTestVisible = true;
        _menuVisualPhase = SidebarBrowserToolbarVisualPhase.Closed;
    }

    private long StopMenuAnimation()
    {
        var generation = ++_menuAnimationGeneration;
        _menuExitGuardTimer.Stop();
        if (_menuAnimation is not { } storyboard) return generation;
        _menuAnimation = null;
        if (_menuAnimationCompleted is { } handler)
        {
            storyboard.Completed -= handler;
            _menuAnimationCompleted = null;
        }
        storyboard.Stop();
        return generation;
    }

    private void ShowInspector()
    {
        if (_shutdown || !_isActive) return;
        if (IsInspectorLogicallyOpen) return;

        var fromClosed = _inspectorVisualPhase == SidebarBrowserToolbarVisualPhase.Closed;
        var liveOffset = InspectorSlide.Y;
        var generation = StopInspectorAnimation();

        _inspectorVisualPhase = SidebarBrowserToolbarVisualPhase.Opening;
        InspectorCard.IsHitTestVisible = true;
        InspectorCard.Visibility = Visibility.Visible;

        var hostHeight = GitOverlayHost.ActualHeight;
        var hostWidth = Math.Max(0, GitOverlayHost.ActualWidth - InspectorCard.Margin.Left - InspectorCard.Margin.Right);
        InspectorCard.Measure(new Size(hostWidth, hostHeight));
        var motion = SidebarBottomSlide.Resolve(InspectorCard.DesiredSize.Height, hostHeight, liveOffset, opening: true, fromClosed: fromClosed);
        if (!AreAnimationsEnabled() || motion.From == motion.To)
        {
            InspectorSlide.Y = 0;
            _inspectorVisualPhase = SidebarBrowserToolbarVisualPhase.Open;
            return;
        }

        InspectorSlide.Y = motion.From;
        StartPanelSlide(
            InspectorSlide,
            motion.From,
            motion.To,
            SidebarBottomSlide.EntranceDuration,
            EasingMode.EaseOut,
            isClosing: false,
            generation,
            ref _inspectorAnimation,
            ref _inspectorAnimationCompleted,
            guardTimer: null,
            onComplete: CompleteInspectorAnimation);
    }

    private void HideInspector(bool hideImmediately = false)
    {
        if (InspectorCard.Visibility != Visibility.Visible)
        {
            _inspectorVisualPhase = SidebarBrowserToolbarVisualPhase.Closed;
            return;
        }
        if (hideImmediately || !AreAnimationsEnabled() || _shutdown || !_isActive)
        {
            ApplyInspectorCollapsedImmediate();
            return;
        }
        if (_inspectorVisualPhase == SidebarBrowserToolbarVisualPhase.Closing)
            return;

        var panelHeight = InspectorCard.ActualHeight > 0 ? InspectorCard.ActualHeight : InspectorCard.DesiredSize.Height;
        var motion = SidebarBottomSlide.Resolve(panelHeight, GitOverlayHost.ActualHeight, InspectorSlide.Y, opening: false);
        var generation = StopInspectorAnimation();

        _inspectorVisualPhase = SidebarBrowserToolbarVisualPhase.Closing;
        InspectorCard.IsHitTestVisible = false;
        InspectorSlide.Y = motion.From;
        StartPanelSlide(
            InspectorSlide,
            motion.From,
            motion.To,
            SidebarBottomSlide.ExitDuration,
            EasingMode.EaseIn,
            isClosing: true,
            generation,
            ref _inspectorAnimation,
            ref _inspectorAnimationCompleted,
            _inspectorExitGuardTimer,
            CompleteInspectorAnimation);
    }

    private void CompleteInspectorAnimation(object? sender, long generation, bool isClosing)
    {
        if (_shutdown || generation != _inspectorAnimationGeneration || !ReferenceEquals(sender, _inspectorAnimation))
            return;

        if (isClosing)
        {
            if (_inspectorVisualPhase == SidebarBrowserToolbarVisualPhase.Closing)
                ApplyInspectorCollapsedImmediate();
            return;
        }

        if (_inspectorVisualPhase != SidebarBrowserToolbarVisualPhase.Opening)
            return;

        StopInspectorAnimation();
        InspectorSlide.Y = 0;
        InspectorCard.IsHitTestVisible = true;
        _inspectorVisualPhase = SidebarBrowserToolbarVisualPhase.Open;
    }

    private void ApplyInspectorCollapsedImmediate()
    {
        StopInspectorAnimation();
        InspectorCard.Visibility = Visibility.Collapsed;
        InspectorSlide.Y = 0;
        InspectorCard.IsHitTestVisible = true;
        _inspectorVisualPhase = SidebarBrowserToolbarVisualPhase.Closed;
    }

    private long StopInspectorAnimation()
    {
        var generation = ++_inspectorAnimationGeneration;
        _inspectorExitGuardTimer.Stop();
        if (_inspectorAnimation is not { } storyboard) return generation;
        _inspectorAnimation = null;
        if (_inspectorAnimationCompleted is { } handler)
        {
            storyboard.Completed -= handler;
            _inspectorAnimationCompleted = null;
        }
        storyboard.Stop();
        return generation;
    }

    private void StartPanelSlide(
        TranslateTransform transform,
        double from,
        double to,
        TimeSpan durationSpan,
        EasingMode easingMode,
        bool isClosing,
        long generation,
        ref Storyboard? targetStoryboard,
        ref EventHandler<object>? targetCompleted,
        DispatcherQueueTimer? guardTimer,
        Action<object?, long, bool> onComplete)
    {
        var slide = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(durationSpan),
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = easingMode }
        };
        Storyboard.SetTarget(slide, transform);
        Storyboard.SetTargetProperty(slide, "Y");

        var storyboard = new Storyboard();
        storyboard.Children.Add(slide);
        EventHandler<object> completed = (sender, _) => onComplete(sender, generation, isClosing);
        storyboard.Completed += completed;
        targetStoryboard = storyboard;
        targetCompleted = completed;

        try
        {
            storyboard.Begin();
            guardTimer?.Start();
        }
        catch
        {
            onComplete(storyboard, generation, isClosing);
        }
    }

    private bool AreAnimationsEnabled()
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

    private void GitMenuPanel_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!IsGitMenuOpen) return;
        _hoverTracker.EnterToolbar();
        UpdateMenuHoverState();
    }

    private void GitMenuPanel_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!IsGitMenuOpen) return;
        if (_menuState.IsExpanded && !_hoverTracker.IsPointerInToolbar)
        {
            _hoverTracker.EnterToolbar();
            UpdateMenuHoverState();
        }
    }

    private void GitMenuPanel_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _hoverTracker.ExitToolbar();
        UpdateMenuHoverState();
    }

    private void RootSelectorCombo_DropDownOpened(object sender, object e)
    {
        _rootDropDownOpen = true;
        _menuTransitionTimer.Stop();
        UpdateMenuHoverState();
    }

    private void RootSelectorCombo_DropDownClosed(object sender, object e)
    {
        _rootDropDownOpen = RootSelectorCombo.IsDropDownOpen;
        UpdateMenuHoverState();
    }

    private void UpdateMenuHoverState(bool collapseImmediately = false)
    {
        if (_shutdown) return;
        var signals = new SidebarFilesToolbarSignals(
            IsPointerOnTrigger: _hoverTracker.IsPointerOnTrigger,
            IsPointerInToolbar: _hoverTracker.IsPointerInToolbar,
            IsToolbarFocused: false,
            IsFlyoutOpen: _rootDropDownOpen || RootSelectorCombo.IsDropDownOpen,
            IsElementSelectionActive: _elementSelectionActive);

        var now = _clock.Elapsed;
        var expanded = _menuState.Update(signals, now, collapseImmediately);
        if (expanded && !IsGitMenuOpen)
            ShowGitMenu(focusOnOpen: false);
        else if (!expanded && IsGitMenuOpen)
            StartMenuExit();

        var transitionPending = _hoverTracker.IsPointerOver ||
                                _menuState.GetRemainingDwellDelay(now).HasValue ||
                                _menuState.GetRemainingCollapseDelay(now).HasValue;
        if (transitionPending && !_menuTransitionTimer.IsRunning)
            _menuTransitionTimer.Start();
        else if (!transitionPending && _menuTransitionTimer.IsRunning)
            _menuTransitionTimer.Stop();
    }

    private void SyncMenuPointerExit()
    {
        var canKeepMenuOpen = _menuState.IsExpanded &&
            (_hoverTracker.IsPointerOver || _menuState.GetRemainingCollapseDelay(_clock.Elapsed).HasValue);
        if ((!_hoverTracker.IsPointerOver && !canKeepMenuOpen) ||
            _sidebarWindowHandle == IntPtr.Zero ||
            XamlRoot is not { RasterizationScale: > 0 } root ||
            !GetCursorPos(out var screen))
        {
            return;
        }

        var origin = new MenuNativePoint();
        if (!ClientToScreen(_sidebarWindowHandle, ref origin))
            return;

        var pointer = new Point(
            (screen.X - (double)origin.X) / root.RasterizationScale,
            (screen.Y - (double)origin.Y) / root.RasterizationScale);

        if (_hoverTracker.IsPointerOnTrigger && !ContainsElement(_menuTrigger, pointer))
            _hoverTracker.ExitTrigger();
        if (canKeepMenuOpen && IsGitMenuOpen && ContainsElement(GitMenuPanel, pointer))
            _hoverTracker.EnterToolbar();
        else
            _hoverTracker.ExitToolbar();

        static bool ContainsElement(FrameworkElement? element, Point point)
        {
            if (element is not { Visibility: Visibility.Visible, ActualWidth: > 0, ActualHeight: > 0 })
                return false;
            try
            {
                var bounds = element.TransformToVisual(null).TransformBounds(
                    new Rect(0, 0, element.ActualWidth, element.ActualHeight));
                return bounds.Contains(point);
            }
            catch
            {
                return false;
            }
        }
    }

    private void GitPageRoot_GotFocus(object sender, RoutedEventArgs e)
    {
        if (IsGitMenuOpen)
            DismissGitMenu();
    }

    private void SwitchGitProjectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_shutdown || !_isActive || !IsGitMenuOpen) return;
        DismissGitMenuCore(hideImmediately: true);
        SwitchProjectRequested?.Invoke();
    }

    public Task NavigateToPrimaryPageAsync()
    {
        ClearSelection();
        return Task.CompletedTask;
    }

    internal void SetProject(InspirationProject? project)
    {
        if (_shutdown) return;
        var change = _rootState.ApplyProject(project);
        SyncRootSelectorUi();

        if (!change.RootChanged && _snapshot is not null)
            return;

        ClearSelection();
        if (_isActive)
            _ = RefreshSnapshotAsync();
        else
            _dirtyWhileInactive = true;
    }

    internal void SetActive(bool active)
    {
        if (_shutdown) return;
        var becameActive = active && !_isActive;
        _isActive = active;
        if (!active)
        {
            DismissGitMenuCore(hideImmediately: true);
            HideInspector(hideImmediately: true);
        }

        if (becameActive && (_snapshot is null || _dirtyWhileInactive))
        {
            _dirtyWhileInactive = false;
            _ = RefreshSnapshotAsync();
        }
    }

    internal void ApplyAppearanceState(MainWindowBackgroundRenderState state)
    {
        if (_shutdown) return;
        _appearanceState = state;
        _hasAppearanceState = true;
        ApplyMaterialSurfaces(state);
    }

    private void ApplyMaterialSurfaces(MainWindowBackgroundRenderState state)
    {
        MaterialSurface.Apply(GitMenuPanel, state, drawCardEdge: false);
        ApplyInspectorMaterial(state);
    }

    private void ApplyInspectorMaterial(MainWindowBackgroundRenderState state)
    {
        MaterialSurface.Apply(InspectorCard, state, floating: true, drawCardEdge: false);
        if (state.EffectiveMaterialStyle == WindowMaterialStyle.LiquidGlass)
        {
            InspectorCard.BorderBrush = LiquidGlassLighting.CreateXamlBrush(
                InspectorCard.ActualTheme == ElementTheme.Light,
                LiquidGlassLightLayer.Edge);
        }
    }

    internal void Shutdown()
    {
        _shutdown = true;
        _isActive = false;
        DismissGitMenuCore(hideImmediately: true);
        HideInspector(hideImmediately: true);
        _watcherDebounceTimer.Stop();
        DisposeWatchers();
        CancelInFlightLoad();
    }

    private void SyncRootSelectorUi()
    {
        _updatingRootSelector = true;
        try
        {
            RootSelectorCombo.ItemsSource = _rootState.Roots;
            RootSelectorCombo.SelectedItem = _rootState.SelectedRoot;
            RootSelectorCombo.Visibility = _rootState.Roots.Count > 1
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        finally
        {
            _updatingRootSelector = false;
        }
    }

    private void RootSelectorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingRootSelector || _shutdown) return;
        if (RootSelectorCombo.SelectedItem is SidebarFileRootOption option)
        {
            var change = _rootState.SelectRoot(option.FolderPath);
            if (change.RootChanged)
            {
                ClearSelection();
                _ = RefreshSnapshotAsync();
            }
        }
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
        => _ = UiAsyncEventGuard.RunSafeAsync(RefreshSnapshotAsync, "SidebarGitPage.Refresh");

    private void ShowPrunableToggle_Click(object sender, RoutedEventArgs e)
    {
        _includePrunable = ShowPrunableToggle.IsChecked == true;
        _ = UiAsyncEventGuard.RunSafeAsync(RefreshSnapshotAsync, "SidebarGitPage.TogglePrunable");
    }

    private void DandelionScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_shutdown && _snapshot is not null && Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 2.0)
            RenderDandelion();
    }

    private void CloseInspectorButton_Click(object sender, RoutedEventArgs e) => ClearSelection();

    private void ClearSelection()
    {
        _selectedWorktreePath = null;
        _selectedCommitSha = null;
        HideInspector();
        if (_snapshot is not null)
            RenderDandelion();
    }

    private async Task RefreshSnapshotAsync()
    {
        if (_shutdown) return;
        CancelInFlightLoad();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        var activeFolder = _rootState.SelectedRoot?.FolderPath;
        if (string.IsNullOrWhiteSpace(activeFolder))
        {
            _snapshot = null;
            DisposeWatchers();
            ShowEmptyState("当前项目未绑定本地目录。请在主窗口“项目”页绑定 Git 仓库目录。");
            SetLoading(false);
            return;
        }

        SetLoading(true);
        try
        {
            var snapshot = await _gitService.LoadSnapshotAsync(
                activeFolder,
                includePrunable: _includePrunable,
                maxTrunkCommits: 24,
                cancellationToken: cts.Token);

            if (cts.IsCancellationRequested || _shutdown)
                return;

            _snapshot = snapshot;
            if (!string.IsNullOrWhiteSpace(snapshot.ErrorMessage))
            {
                DisposeWatchers();
                ShowEmptyState(snapshot.ErrorMessage);
                return;
            }

            ConfigureGitWatchers(snapshot.CommonGitDir);
            UpdateHeader(snapshot);
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            RenderDandelion();
            RefreshInspectorIfSelected();
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer refresh.
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested && !_shutdown)
                ShowEmptyState("读取 Git 仓库失败：" + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
                SetLoading(false);
        }
    }

    private void UpdateHeader(GitDandelionSnapshot snapshot)
    {
        var repoName = System.IO.Path.GetFileName(snapshot.RepositoryRoot.TrimEnd('\\', '/'));
        RepoTitleText.Text = string.IsNullOrWhiteSpace(repoName) ? snapshot.MainBranchName : $"{repoName} · {snapshot.MainBranchName}";

        var activeCount = snapshot.Worktrees.Count(wt => !wt.IsBare);
        var dirtyCount = snapshot.Worktrees.Count(wt => wt.IsDirty);
        RepoSummaryText.Text = dirtyCount > 0
            ? $"{activeCount} 个工作树 · {dirtyCount} 个有未提交改动"
            : $"{activeCount} 个工作树 · 主干 {snapshot.TrunkCommits.Count} 条记录";

        if (snapshot.HiddenPrunableCount > 0 || _includePrunable)
        {
            ShowPrunableToggle.Visibility = Visibility.Visible;
            ShowPrunableToggle.IsChecked = _includePrunable;
            ShowPrunableToggle.Content = _includePrunable
                ? "隐藏失效"
                : $"+{snapshot.HiddenPrunableCount} 失效";
        }
        else
        {
            ShowPrunableToggle.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowEmptyState(string message)
    {
        DandelionCanvas.Children.Clear();
        DandelionCanvas.Height = 0;
        HideInspector(hideImmediately: true);
        EmptyStateText.Text = message;
        EmptyStatePanel.Visibility = Visibility.Visible;
        RepoTitleText.Text = "Git 蒲公英视图";
        RepoSummaryText.Text = "未检测到 Git 仓库";
        ShowPrunableToggle.Visibility = Visibility.Collapsed;
    }

    private void SetLoading(bool loading)
    {
        LoadingRing.IsActive = loading;
        LoadingRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        RefreshButton.IsEnabled = !loading;
    }

    private void RenderDandelion()
    {
        if (_snapshot is null || !string.IsNullOrWhiteSpace(_snapshot.ErrorMessage))
            return;

        var viewportWidth = DandelionScrollViewer.ActualWidth > 40
            ? DandelionScrollViewer.ActualWidth - 8
            : 340.0;
        var layout = SidebarGitDandelionLayout.Compute(_snapshot, viewportWidth);

        DandelionCanvas.Children.Clear();
        DandelionCanvas.Width = layout.CanvasWidth;
        DandelionCanvas.Height = layout.CanvasHeight;

        var isLight = ActualTheme == ElementTheme.Light;
        var stemBrush = new SolidColorBrush(isLight ? Color.FromArgb(220, 74, 80, 88) : Color.FromArgb(210, 176, 182, 192));
        var accentColor = isLight ? Color.FromArgb(255, 37, 117, 252) : Color.FromArgb(255, 130, 194, 255);
        var accentBrush = new SolidColorBrush(accentColor);
        var accentSoftBrush = new SolidColorBrush(Color.FromArgb(isLight ? (byte)38 : (byte)55, accentColor.R, accentColor.G, accentColor.B));
        var dirtyBrush = new SolidColorBrush(isLight ? Color.FromArgb(255, 202, 114, 16) : Color.FromArgb(255, 245, 192, 78));
        var conflictBrush = new SolidColorBrush(isLight ? Color.FromArgb(255, 214, 48, 44) : Color.FromArgb(255, 255, 102, 96));
        var staleBrush = new SolidColorBrush(isLight ? Color.FromArgb(210, 128, 134, 144) : Color.FromArgb(200, 148, 154, 166));
        var primaryTextBrush = new SolidColorBrush(isLight ? Color.FromArgb(255, 24, 26, 30) : Color.FromArgb(255, 232, 235, 240));
        var secondaryTextBrush = new SolidColorBrush(isLight ? Color.FromArgb(255, 96, 102, 112) : Color.FromArgb(255, 152, 160, 172));
        var surfaceFillBrush = new SolidColorBrush(isLight ? Color.FromArgb(255, 248, 248, 250) : Color.FromArgb(255, 26, 28, 34));

        // 1. Soft halo around main HEAD receptacle.
        var halo = new Ellipse
        {
            Width = 56,
            Height = 56,
            Fill = accentSoftBrush,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(halo, layout.ReceptacleX - 28);
        Canvas.SetTop(halo, layout.ReceptacleY - 28);
        DandelionCanvas.Children.Add(halo);

        // 2. Vertical historical main stem.
        if (layout.TrunkNodes.Count > 1)
        {
            var first = layout.TrunkNodes[0];
            var last = layout.TrunkNodes[^1];
            var stem = new Line
            {
                X1 = first.X,
                Y1 = first.Y + 11,
                X2 = last.X,
                Y2 = last.Y,
                Stroke = stemBrush,
                StrokeThickness = 2.0,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            };
            DandelionCanvas.Children.Add(stem);
        }

        // 3. Worktree dandelion rays + ahead commit dots + seed heads.
        foreach (var ray in layout.WorktreeRays)
        {
            var wt = ray.Worktree;
            var isSelected = string.Equals(_selectedWorktreePath, wt.Path, StringComparison.OrdinalIgnoreCase);
            var rayBrush = wt.HasConflicts
                ? conflictBrush
                : wt.IsDirty
                    ? dirtyBrush
                    : ray.IsCrown
                        ? accentBrush
                        : staleBrush;

            var figure = new PathFigure { StartPoint = new Point(ray.Start.X, ray.Start.Y), IsClosed = false };
            figure.Segments.Add(new QuadraticBezierSegment
            {
                Point1 = new Point(ray.Control.X, ray.Control.Y),
                Point2 = new Point(ray.End.X, ray.End.Y)
            });
            var geometry = new PathGeometry();
            geometry.Figures.Add(figure);

            var rayPath = new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = geometry,
                Stroke = rayBrush,
                StrokeThickness = isSelected ? 2.4 : 1.5,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Opacity = wt.IsPrunable ? 0.45 : 0.9,
                IsHitTestVisible = false
            };
            if (ray.IsOffWindowBase || wt.IsPrunable)
                rayPath.StrokeDashArray = [3, 3];

            DandelionCanvas.Children.Add(rayPath);

            // Ahead commit beads along the ray.
            foreach (var dot in ray.AheadDots)
            {
                var bead = new Ellipse
                {
                    Width = 5,
                    Height = 5,
                    Fill = rayBrush,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(bead, dot.X - 2.5);
                Canvas.SetTop(bead, dot.Y - 2.5);
                DandelionCanvas.Children.Add(bead);
            }

            // Outer dandelion tuft ring.
            var tuftRadius = isSelected ? 13.0 : 10.5;
            var tuft = new Ellipse
            {
                Width = tuftRadius * 2,
                Height = tuftRadius * 2,
                Fill = isSelected ? accentSoftBrush : new SolidColorBrush(Colors.Transparent),
                Stroke = rayBrush,
                StrokeThickness = isSelected ? 1.5 : 0.9,
                StrokeDashArray = isSelected ? null : [2, 2.5],
                Opacity = wt.IsPrunable ? 0.45 : 0.9,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(tuft, ray.End.X - tuftRadius);
            Canvas.SetTop(tuft, ray.End.Y - tuftRadius);
            DandelionCanvas.Children.Add(tuft);

            // Seed head core.
            var seed = new Ellipse
            {
                Width = 10,
                Height = 10,
                Fill = wt.IsDirty || wt.HasConflicts ? rayBrush : surfaceFillBrush,
                Stroke = rayBrush,
                StrokeThickness = 1.6,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(seed, ray.End.X - 5);
            Canvas.SetTop(seed, ray.End.Y - 5);
            DandelionCanvas.Children.Add(seed);

            // Label cleanly placed ABOVE the seed head so it never overlaps the dot or ray.
            var halfLaneWidth = Math.Max(92.0, (layout.CanvasWidth * 0.5) - 24.0);
            var maxLabelWidth = ray.IsCrown ? 116.0 : halfLaneWidth;
            var shortName = TruncateLabel(wt.Label, ray.IsCrown ? 16 : 20);
            var badge = BuildWorktreeShortBadge(wt);
            var labelPanel = new StackPanel
            {
                Spacing = 0,
                MaxWidth = maxLabelWidth,
                IsHitTestVisible = false
            };
            var textAlign = ray.LabelCentered
                ? HorizontalAlignment.Center
                : ray.LabelAlignRight ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            var nameBlock = new TextBlock
            {
                Text = shortName,
                FontSize = 11.5,
                FontWeight = isSelected || wt.IsMain ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = primaryTextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = textAlign
            };
            labelPanel.Children.Add(nameBlock);

            if (!string.IsNullOrEmpty(badge))
            {
                labelPanel.Children.Add(new TextBlock
                {
                    Text = badge,
                    FontSize = 10,
                    Foreground = wt.HasConflicts ? conflictBrush : wt.IsDirty ? dirtyBrush : secondaryTextBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    HorizontalAlignment = textAlign
                });
            }

            labelPanel.Measure(new Size(maxLabelWidth, 40));
            var labelW = labelPanel.DesiredSize.Width;
            var labelH = labelPanel.DesiredSize.Height;
            double labelLeft;
            if (ray.LabelCentered)
            {
                labelLeft = Math.Clamp(ray.LabelAnchor.X - labelW * 0.5, 8, layout.CanvasWidth - labelW - 8);
            }
            else if (ray.LabelAlignRight)
            {
                labelLeft = Math.Max(layout.ReceptacleX + 16, layout.CanvasWidth - labelW - 10);
            }
            else
            {
                labelLeft = 10;
            }

            var labelTop = Math.Max(4, ray.LabelAnchor.Y - labelH);

            Canvas.SetLeft(labelPanel, labelLeft);
            Canvas.SetTop(labelPanel, labelTop);
            DandelionCanvas.Children.Add(labelPanel);

            // Interactive hit target button over the seed head.
            var hitButton = new Button
            {
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(14)
            };
            ToolTipService.SetToolTip(hitButton, $"{wt.Label}\n{wt.Path}");
            AutomationProperties.SetName(hitButton, $"工作树 {wt.Label}");
            hitButton.Click += (_, _) => SelectWorktree(wt);
            Canvas.SetLeft(hitButton, ray.End.X - 14);
            Canvas.SetTop(hitButton, ray.End.Y - 14);
            DandelionCanvas.Children.Add(hitButton);
        }

        // 4. Historical main trunk nodes + clickable commit rows.
        foreach (var node in layout.TrunkNodes)
        {
            var isSelected = string.Equals(_selectedCommitSha, node.Commit.Sha, StringComparison.OrdinalIgnoreCase);
            var radius = node.IsMainHead ? 11.0 : 5.0;

            if (node.IsMainHead)
            {
                // Opaque base so rays stop cleanly at the receptacle rim.
                var baseMask = new Ellipse
                {
                    Width = radius * 2,
                    Height = radius * 2,
                    Fill = surfaceFillBrush,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(baseMask, node.X - radius);
                Canvas.SetTop(baseMask, node.Y - radius);
                DandelionCanvas.Children.Add(baseMask);
            }

            var dot = new Ellipse
            {
                Width = radius * 2,
                Height = radius * 2,
                Fill = node.IsMainHead ? accentSoftBrush : (isSelected ? accentBrush : surfaceFillBrush),
                Stroke = node.IsMainHead || isSelected ? accentBrush : stemBrush,
                StrokeThickness = node.IsMainHead ? 1.8 : 1.4,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(dot, node.X - radius);
            Canvas.SetTop(dot, node.Y - radius);
            DandelionCanvas.Children.Add(dot);

            if (node.IsMainHead)
            {
                var core = new Ellipse
                {
                    Width = 8,
                    Height = 8,
                    Fill = accentBrush,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(core, node.X - 4);
                Canvas.SetTop(core, node.Y - 4);
                DandelionCanvas.Children.Add(core);
            }

            // Trunk commit label: centered pill below when both sides have worktrees; otherwise on the free side.
            if (node.LabelCenteredBelow)
            {
                var pill = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(7, 2, 7, 2),
                    Background = surfaceFillBrush,
                    BorderBrush = stemBrush,
                    BorderThickness = new Thickness(0.8),
                    Opacity = 0.94,
                    IsHitTestVisible = false,
                    Child = new TextBlock
                    {
                        Text = $"{node.Commit.ShortSha} · {TruncateLabel(node.Commit.Subject, 16)}",
                        FontSize = 10.5,
                        Foreground = secondaryTextBrush,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxWidth = Math.Max(110.0, layout.CanvasWidth - 110.0)
                    }
                };
                pill.Measure(new Size(layout.CanvasWidth - 40, 28));
                Canvas.SetLeft(pill, Math.Clamp(node.X - pill.DesiredSize.Width * 0.5, 8, layout.CanvasWidth - pill.DesiredSize.Width - 8));
                Canvas.SetTop(pill, node.Y + 12);
                DandelionCanvas.Children.Add(pill);
            }
            else
            {
                var maxLabelW = Math.Max(80.0, (layout.CanvasWidth * 0.5) - 24.0);
                var commitText = new StackPanel
                {
                    Spacing = 0,
                    MaxWidth = maxLabelW,
                    IsHitTestVisible = false
                };
                commitText.Children.Add(new TextBlock
                {
                    Text = node.IsMainHead ? $"{_snapshot.MainBranchName} · {node.Commit.ShortSha}" : node.Commit.ShortSha,
                    FontSize = 10.5,
                    FontWeight = node.IsMainHead || isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = node.IsMainHead ? accentBrush : secondaryTextBrush,
                    HorizontalAlignment = node.LabelOnLeft ? HorizontalAlignment.Right : HorizontalAlignment.Left
                });
                commitText.Children.Add(new TextBlock
                {
                    Text = TruncateLabel(node.Commit.Subject, 22),
                    FontSize = 11.5,
                    Foreground = primaryTextBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    HorizontalAlignment = node.LabelOnLeft ? HorizontalAlignment.Right : HorizontalAlignment.Left
                });
                commitText.Measure(new Size(maxLabelW, 38));
                var textLeft = node.LabelOnLeft
                    ? Math.Max(8, node.X - 18 - commitText.DesiredSize.Width)
                    : node.X + 18;
                Canvas.SetLeft(commitText, textLeft);
                Canvas.SetTop(commitText, node.Y - commitText.DesiredSize.Height * 0.5);
                DandelionCanvas.Children.Add(commitText);
            }

            var hit = new Button
            {
                Width = 26,
                Height = 26,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(13)
            };
            ToolTipService.SetToolTip(hit, $"{node.Commit.ShortSha} {node.Commit.Subject}");
            AutomationProperties.SetName(hit, $"提交 {node.Commit.ShortSha}");
            hit.Click += (_, _) => SelectCommit(node.Commit);
            Canvas.SetLeft(hit, node.X - 13);
            Canvas.SetTop(hit, node.Y - 13);
            DandelionCanvas.Children.Add(hit);
        }
    }

    private void SelectWorktree(GitWorktreeEntry wt)
    {
        var shouldOpen = !IsInspectorLogicallyOpen;
        _selectedWorktreePath = wt.Path;
        _selectedCommitSha = null;
        RenderDandelion();
        ShowWorktreeInspector(wt);
        if (shouldOpen) ShowInspector();
    }

    private void SelectCommit(GitCommitNode commit)
    {
        var shouldOpen = !IsInspectorLogicallyOpen;
        _selectedCommitSha = commit.Sha;
        _selectedWorktreePath = null;
        RenderDandelion();
        ShowCommitInspector(commit);
        if (shouldOpen) ShowInspector();
    }

    private void RefreshInspectorIfSelected()
    {
        if (_snapshot is null)
        {
            HideInspector();
            return;
        }

        if (!string.IsNullOrWhiteSpace(_selectedWorktreePath))
        {
            var wt = _snapshot.Worktrees.FirstOrDefault(w =>
                string.Equals(w.Path, _selectedWorktreePath, StringComparison.OrdinalIgnoreCase));
            if (wt is not null)
            {
                ShowWorktreeInspector(wt);
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(_selectedCommitSha))
        {
            var commit = _snapshot.TrunkCommits.FirstOrDefault(c =>
                string.Equals(c.Sha, _selectedCommitSha, StringComparison.OrdinalIgnoreCase));
            if (commit is not null)
            {
                ShowCommitInspector(commit);
                return;
            }
        }

        HideInspector();
    }

    private void ShowWorktreeInspector(GitWorktreeEntry wt)
    {
        InspectorTitleText.Text = wt.IsMain ? $"{wt.Label}（主工作树）" : wt.Label;
        InspectorSubtitleText.Text = wt.Path;

        var metaParts = new List<string> { $"HEAD {wt.ShortSha}" };
        if (wt.AheadCount > 0) metaParts.Add($"领先 {wt.AheadCount}");
        if (wt.BehindCount > 0) metaParts.Add($"落后 {wt.BehindCount}");
        if (wt.HasConflicts) metaParts.Add("存在合并冲突");
        else if (wt.IsDirty) metaParts.Add($"{wt.ChangedFileCount} 处未提交改动");
        else metaParts.Add("工作区干净");
        if (wt.IsPrunable) metaParts.Add("目录已失效");
        InspectorMetaText.Text = string.Join(" · ", metaParts);

        InspectorCommitsPanel.Children.Clear();
        if (wt.AheadCommits.Count > 0)
        {
            foreach (var commit in wt.AheadCommits.Take(3))
            {
                InspectorCommitsPanel.Children.Add(new TextBlock
                {
                    Text = $"• {commit.ShortSha} {commit.Subject}",
                    FontSize = 11,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                });
            }
            InspectorCommitsPanel.Visibility = Visibility.Visible;
        }
        else
        {
            InspectorCommitsPanel.Visibility = Visibility.Collapsed;
        }

        var dirExists = Directory.Exists(wt.Path);
        OpenExplorerButton.Visibility = dirExists ? Visibility.Visible : Visibility.Collapsed;
        OpenTerminalButton.Visibility = dirExists ? Visibility.Visible : Visibility.Collapsed;
        CopyPathOrShaButton.Content = "复制路径";
    }

    private void ShowCommitInspector(GitCommitNode commit)
    {
        InspectorTitleText.Text = commit.ShortSha;
        InspectorSubtitleText.Text = commit.Subject;
        var timeText = commit.UnixTimestamp > 0
            ? DateTimeOffset.FromUnixTimeSeconds(commit.UnixTimestamp).ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            : string.Empty;
        InspectorMetaText.Text = string.IsNullOrWhiteSpace(timeText)
            ? commit.Author
            : $"{commit.Author} · {timeText}";

        InspectorCommitsPanel.Children.Clear();
        InspectorCommitsPanel.Visibility = Visibility.Collapsed;
        OpenExplorerButton.Visibility = Visibility.Collapsed;
        OpenTerminalButton.Visibility = Visibility.Collapsed;
        CopyPathOrShaButton.Content = "复制 SHA";
    }

    private void OpenExplorerButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_selectedWorktreePath) || !Directory.Exists(_selectedWorktreePath))
            return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{_selectedWorktreePath}\"",
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell launch errors.
        }
    }

    private void CopyPathOrShaButton_Click(object sender, RoutedEventArgs e)
    {
        var text = !string.IsNullOrWhiteSpace(_selectedWorktreePath)
            ? _selectedWorktreePath
            : _selectedCommitSha;
        if (string.IsNullOrWhiteSpace(text))
            return;

        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }

    private void OpenTerminalButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_selectedWorktreePath) || !Directory.Exists(_selectedWorktreePath))
            return;
        OpenTerminalDirectoryRequested?.Invoke(_selectedWorktreePath);
    }

    private void ConfigureGitWatchers(string commonGitDir)
    {
        if (string.Equals(_watchedCommonGitDir, commonGitDir, StringComparison.OrdinalIgnoreCase))
            return;

        DisposeWatchers();
        if (string.IsNullOrWhiteSpace(commonGitDir) || !Directory.Exists(commonGitDir))
            return;

        _watchedCommonGitDir = commonGitDir;
        TryAddWatcher(commonGitDir, "HEAD", includeSubdirectories: false);
        TryAddWatcher(System.IO.Path.Combine(commonGitDir, "refs", "heads"), "*", includeSubdirectories: true);
        TryAddWatcher(System.IO.Path.Combine(commonGitDir, "worktrees"), "*", includeSubdirectories: true);
    }

    private void TryAddWatcher(string directory, string filter, bool includeSubdirectories)
    {
        if (!Directory.Exists(directory))
            return;

        try
        {
            var watcher = new FileSystemWatcher(directory, filter)
            {
                IncludeSubdirectories = includeSubdirectories,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
            };
            watcher.Changed += OnGitMetadataChanged;
            watcher.Created += OnGitMetadataChanged;
            watcher.Deleted += OnGitMetadataChanged;
            watcher.Renamed += OnGitMetadataChanged;
            watcher.EnableRaisingEvents = true;
            _gitWatchers.Add(watcher);
        }
        catch
        {
            // Watcher registration is best-effort; manual refresh remains available.
        }
    }

    private void OnGitMetadataChanged(object sender, FileSystemEventArgs e)
    {
        if (_shutdown) return;
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (_shutdown) return;
            _watcherDebounceTimer.Stop();
            _watcherDebounceTimer.Start();
        });
    }

    private void DisposeWatchers()
    {
        _watchedCommonGitDir = null;
        foreach (var watcher in _gitWatchers)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
        _gitWatchers.Clear();
    }

    private void CancelInFlightLoad()
    {
        if (_loadCts is null) return;
        try { _loadCts.Cancel(); } catch { }
        _loadCts.Dispose();
        _loadCts = null;
    }

    private static string BuildWorktreeShortBadge(GitWorktreeEntry wt)
    {
        if (wt.HasConflicts) return "冲突";
        if (wt.IsPrunable) return "已失效";
        var parts = new List<string>(3);
        if (wt.AheadCount > 0) parts.Add($"+{wt.AheadCount}");
        if (wt.BehindCount > 0) parts.Add($"-{wt.BehindCount}");
        if (wt.IsDirty) parts.Add($"*{wt.ChangedFileCount}");
        return string.Join(" ", parts);
    }

    private static string TruncateLabel(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
            return text;
        return text[..(maxLength - 1)] + "…";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MenuNativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out MenuNativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr window, ref MenuNativePoint point);
}
