using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.System;
using LLMGateway.Core.Inspirations;
using LLMGateway.App.Markdown;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Collections.ObjectModel;
using System.Globalization;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.DragDrop;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace LLMGateway.App;

public sealed partial class SidebarFilesPage : Page, ISidebarPageNavigation
{
    private sealed record InternalFileDrag(string RootPath, string RelativePath, ProjectFileEntryKind Kind);
    private sealed record InternalClipboardItem(string RootPath, string RelativePath, ProjectFileEntryKind Kind, bool IsCut);

    private static readonly TimeSpan InfoToastDuration = TimeSpan.FromSeconds(3.5);
    private static readonly TimeSpan WarningToastDuration = TimeSpan.FromSeconds(5.5);
    private static readonly TimeSpan WatcherDebounceDelay = TimeSpan.FromMilliseconds(220);

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly SidebarFilesSession _session = new();
    private readonly SidebarFilesRootState _rootState = new();
    private readonly FileRows _rows = new();
    private readonly HashSet<ProjectFileNode> _loadingDirectories = new();
    private readonly SidebarFilesToolbarState _toolbarState = new();
    private readonly SidebarBrowserHoverTracker _hoverTracker = new();
    private readonly UISettings _uiSettings = new();
    private readonly DispatcherQueueTimer _toolbarTransitionTimer;
    private readonly DispatcherQueueTimer _toolbarExitGuardTimer;
    private readonly DispatcherQueueTimer _statusToastTimer;
    private readonly DispatcherQueueTimer _watcherDebounceTimer;
    private readonly object _watcherLock = new();
    private readonly HashSet<string> _watcherDirtyDirectories = new(StringComparer.OrdinalIgnoreCase);
    private readonly PointerEventHandler _outsidePointerPressedHandler;
    private FileSystemWatcher? _directoryWatcher;
    private string? _watchedRootPath;
    private bool _watcherFullRefresh;
    private bool _watcherNeedsRestart;
    private int _treeRevision;
    private IProjectFileSource? _source;
    private ProjectFileShellService? _shell;
    private FrameworkElement? _toolbarTrigger;
    private IntPtr _sidebarWindowHandle;
    private bool _initialized;
    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _previewCancellation;
    private InspirationProject? _project;
    private ProjectFileEntry? _previewEntry;
    private bool _active;
    private bool _previewVisible;
    private bool _projectInitialized;
    private bool _updatingRootSelector;
    private bool _mutating;
    private InternalFileDrag? _activeInternalDrag;
    private InternalClipboardItem? _clipboard;
    private int _previewGeneration;
    private ProjectFilePreview? _lastPreview;
    private ProjectTextWindow? _textWindow;
    private CancellationTokenSource? _textWindowLoad;
    private bool _syncingTextPosition;
    private bool _toolbarFocused;
    private bool _flyoutOpen;
    private bool _elementSelectionActive;
    private bool _closed;
    private MainWindowBackgroundRenderState _appearanceState;
    private bool _hasAppearanceState;
    private Storyboard? _toolbarAnimationStoryboard;
    private EventHandler<object>? _toolbarAnimationCompletedHandler;
    private SidebarBrowserToolbarVisualPhase _toolbarVisualPhase = SidebarBrowserToolbarVisualPhase.Closed;
    private long _toolbarAnimationGeneration;

    internal Func<bool>? AnimationsEnabledOverride { get; set; }

    private string? ActiveRootPath => _rootState.SelectedRoot?.FolderPath;

    internal bool IsToolbarLogicallyOpen =>
        FilesToolbarContainer.Visibility == Visibility.Visible &&
        SidebarFilesToolbarState.IsLogicallyOpen(_toolbarVisualPhase);

    public SidebarFilesPage()
    {
        InitializeComponent();
        FileTree.ItemsSource = _rows;
        TextScrollViewer.AddHandler(PointerWheelChangedEvent,
            new PointerEventHandler(TextScrollViewer_PointerWheelChanged), true);
        _outsidePointerPressedHandler = FilesRootGrid_PointerPressed;
        FilesRootGrid.AddHandler(UIElement.PointerPressedEvent, _outsidePointerPressedHandler, true);

        _toolbarTransitionTimer = DispatcherQueue.CreateTimer();
        _toolbarTransitionTimer.Interval = TimeSpan.FromMilliseconds(25);
        _toolbarTransitionTimer.IsRepeating = true;
        _toolbarTransitionTimer.Tick += ToolbarTransitionTimer_Tick;

        _toolbarExitGuardTimer = DispatcherQueue.CreateTimer();
        _toolbarExitGuardTimer.Interval = SidebarTopSlide.ExitDuration + SidebarFilesToolbarState.ExitGuardMargin;
        _toolbarExitGuardTimer.IsRepeating = false;
        _toolbarExitGuardTimer.Tick += ToolbarExitGuardTimer_Tick;

        _statusToastTimer = DispatcherQueue.CreateTimer();
        _statusToastTimer.Interval = InfoToastDuration;
        _statusToastTimer.IsRepeating = false;
        _statusToastTimer.Tick += StatusToastTimer_Tick;

        _watcherDebounceTimer = DispatcherQueue.CreateTimer();
        _watcherDebounceTimer.Interval = WatcherDebounceDelay;
        _watcherDebounceTimer.IsRepeating = false;
        _watcherDebounceTimer.Tick += WatcherDebounceTimer_Tick;

        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => UpdateActivation());

        Loaded += (_, _) =>
        {
            if (_hasAppearanceState)
            {
                MaterialSurface.Apply(FilesToolbarOverlay, _appearanceState, drawCardEdge: false);
                MaterialSurface.Apply(FilesStatusToastSurface, _appearanceState, floating: true);
            }
            UpdateActivation();
        };
        Unloaded += (_, _) => StopLifetime();
        UpdateHeaderPresentation();
    }

    internal event Action? ToolbarSurfaceVisibilityChanged;
    internal Border ToolbarSurface => FilesToolbarOverlay;
    internal bool IsToolbarSurfaceVisible => FilesToolbarContainer.Visibility == Visibility.Visible;

    internal void AlignToolbarWithHeader(Thickness insets)
    {
        FilesToolbarContainer.Margin = insets;
        FilesToolbarContainer.RegisterPropertyChangedCallback(VisibilityProperty,
            (_, _) => ToolbarSurfaceVisibilityChanged?.Invoke());
    }

    public SidebarPageLevel PageLevel => _previewVisible ? SidebarPageLevel.Secondary : SidebarPageLevel.Primary;

    public event Action<SidebarPageLevel>? PageLevelChanged;
    internal event Action? OpenMainWindowRequested;

    internal void ApplyAppearanceState(MainWindowBackgroundRenderState state)
    {
        _appearanceState = state;
        _hasAppearanceState = true;
        if (FilesToolbarOverlay is not null)
            MaterialSurface.Apply(FilesToolbarOverlay, state, drawCardEdge: false);
        if (FilesStatusToastSurface is not null)
            MaterialSurface.Apply(FilesStatusToastSurface, state, floating: true);
    }

    public Task NavigateToPrimaryPageAsync()
    {
        _previewCancellation?.Cancel();
        ResetTextWindow();
        _previewVisible = false;
        _previewEntry = null;
        _lastPreview = null;
        PreviewHost.Visibility = Visibility.Collapsed;
        TreeHost.Visibility = Visibility.Visible;
        UpdateHeaderPresentation();
        PageLevelChanged?.Invoke(PageLevel);
        return Task.CompletedTask;
    }

    internal void Initialize(
        IProjectFileSource source,
        ProjectFileShellService shell,
        FrameworkElement? toolbarTrigger = null,
        IntPtr sidebarWindowHandle = default)
    {
        _toolbarTrigger = toolbarTrigger ?? _toolbarTrigger;
        if (sidebarWindowHandle != IntPtr.Zero)
            _sidebarWindowHandle = sidebarWindowHandle;
        if (_initialized) return;
        _initialized = true;
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
    }

    internal void SetProject(InspirationProject? project)
    {
        _project = project;
        var change = _rootState.ApplyProject(project);
        _updatingRootSelector = true;
        try
        {
            RootFolderCombo.ItemsSource = _rootState.Roots;
            RootFolderCombo.SelectedItem = _rootState.SelectedRoot;
        }
        finally
        {
            _updatingRootSelector = false;
        }

        if (project is null)
        {
            StopDirectoryWatcher();
            _ = NavigateToPrimaryPageAsync();
            _projectInitialized = false;
            _loadingDirectories.Clear();
            _session.Clear();
            ClearClipboardAndDrag();
            SetTreeActionButtonsEnabled(false);
            UpdateHeaderPresentation();
            ResetTree();
            ShowEmptyState("尚未绑定项目。请在主窗口“项目”页绑定项目与本地文件夹。", showButton: true);
            return;
        }

        if (ActiveRootPath is not { Length: > 0 } activeRoot)
        {
            StopDirectoryWatcher();
            _ = NavigateToPrimaryPageAsync();
            _projectInitialized = false;
            _loadingDirectories.Clear();
            _session.Clear();
            ClearClipboardAndDrag();
            SetTreeActionButtonsEnabled(false);
            UpdateHeaderPresentation();
            ResetTree();
            ShowEmptyState("当前项目未绑定文件夹。请在主窗口“项目”页绑定文件夹。", showButton: false);
            return;
        }

        var hadInitialized = _projectInitialized;
        _projectInitialized = true;
        SetTreeActionButtonsEnabled(true);
        UpdateHeaderPresentation();
        if (hadInitialized && !change.ShouldResetNavigation)
        {
            if (_rows.Count == 0 && !_loadingRoot && _active && Visibility == Visibility.Visible)
                _ = UiAsyncEventGuard.RunSafeAsync(ReloadRootAsync, nameof(ReloadRootAsync),
                    _ => ShowStatus("加载文件列表失败，请重试。", InfoBarSeverity.Warning));
            return;
        }
        ResetNavigationForRoot(activeRoot);
    }

    private void SetTreeActionButtonsEnabled(bool enabled)
    {
        NewFileButton.IsEnabled = enabled;
        NewFolderButton.IsEnabled = enabled;
        RefreshButton.IsEnabled = enabled;
        OpenRootButton.IsEnabled = enabled;
    }

    private void ClearClipboardAndDrag()
    {
        _clipboard = null;
        _activeInternalDrag = null;
        ClearDropHighlight();
        SyncCutIndicators();
    }

    private void ResetNavigationForRoot(string rootPath)
    {
        StopDirectoryWatcher();
        _ = NavigateToPrimaryPageAsync();
        _loadingDirectories.Clear();
        ClearClipboardAndDrag();
        _session.BeginProject(rootPath);
        ResetTree();
        if (_active && Visibility == Visibility.Visible)
        {
            EnsureLifetime();
            EnsureDirectoryWatcher(rootPath);
            _ = UiAsyncEventGuard.RunSafeAsync(ReloadRootAsync, nameof(ReloadRootAsync),
                _ => ShowStatus("加载文件列表失败，请重试。", InfoBarSeverity.Warning));
        }
    }

    private void RootFolderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingRootSelector || RootFolderCombo.SelectedItem is not SidebarFileRootOption option)
            return;

        var change = _rootState.SelectRoot(option.FolderPath);
        if (!change.ShouldResetNavigation || change.ActiveRoot is not { } active)
            return;

        UpdateHeaderPresentation();
        ResetNavigationForRoot(active.FolderPath);
    }

    internal void SetActive(bool active)
    {
        _active = active;
        if (!active)
            ClearHoverState();
        UpdateActivation();
    }

    internal void Shutdown()
    {
        _closed = true;
        StopDirectoryWatcher();
        HideStatusToast();
        ClearClipboardAndDrag();
        FilesRootGrid.RemoveHandler(UIElement.PointerPressedEvent, _outsidePointerPressedHandler);
        _toolbarTransitionTimer.Stop();
        _toolbarExitGuardTimer.Stop();
        HideToolbarImmediate();
        StopLifetime();
        var preview = _previewCancellation;
        _previewCancellation = null;
        preview?.Cancel();
        preview?.Dispose();
    }

    private CancellationToken EnsureLifetime()
    {
        if (_lifetime is null || _lifetime.IsCancellationRequested)
        {
            _lifetime?.Dispose();
            _lifetime = new CancellationTokenSource();
        }
        return _lifetime.Token;
    }

    private void UpdateActivation()
    {
        if (_active && Visibility == Visibility.Visible && _project is not null && ActiveRootPath is { Length: > 0 } activeRoot)
        {
            var wasInactive = _lifetime is null || _lifetime.IsCancellationRequested;
            EnsureLifetime();
            EnsureDirectoryWatcher(activeRoot);
            if (wasInactive && _previewVisible && _previewEntry is { } entry &&
                (_lastPreview is null || (_lastPreview.Truncated && _textWindow is null)))
                _ = ShowPreviewAsync(entry);
            if (_rows.Count == 0 && !_loadingRoot)
            {
                _ = UiAsyncEventGuard.RunSafeAsync(ReloadRootAsync, nameof(ReloadRootAsync),
                    _ => ShowStatus("加载文件列表失败，请重试。", InfoBarSeverity.Warning));
            }
            else if (wasInactive && _rows.Count > 0 && !_loadingRoot)
            {
                _ = UiAsyncEventGuard.RunSafeAsync(
                    () => RefreshRootPreservingExpansionAsync(quiet: true),
                    "SidebarFilesPage.ReactivateRefresh");
            }
        }
        else if (!_active || Visibility != Visibility.Visible)
        {
            StopDirectoryWatcher();
            StopLifetime();
        }
    }

    private void EnsureDirectoryWatcher(string rootPath)
    {
        if (_closed) return;
        string normalizedRoot;
        try
        {
            var check = ProjectFileAccessPolicy.ResolveForEnumeration(rootPath, string.Empty);
            if (!check.Allowed || check.FullPath is not { Length: > 0 } resolved)
            {
                StopDirectoryWatcher();
                return;
            }
            normalizedRoot = Path.TrimEndingDirectorySeparator(resolved);
        }
        catch
        {
            StopDirectoryWatcher();
            return;
        }

        if (_directoryWatcher is not null &&
            string.Equals(_watchedRootPath, normalizedRoot, StringComparison.OrdinalIgnoreCase) &&
            !_watcherNeedsRestart)
        {
            return;
        }

        StopDirectoryWatcher();
        try
        {
            var watcher = new FileSystemWatcher(normalizedRoot)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                InternalBufferSize = 32 * 1024
            };
            watcher.Created += OnDirectoryWatcherChanged;
            watcher.Deleted += OnDirectoryWatcherChanged;
            watcher.Renamed += OnDirectoryWatcherRenamed;
            watcher.Error += OnDirectoryWatcherError;
            watcher.EnableRaisingEvents = true;
            _directoryWatcher = watcher;
            _watchedRootPath = normalizedRoot;
            _watcherNeedsRestart = false;
        }
        catch
        {
            _watchedRootPath = null;
            _directoryWatcher = null;
        }
    }

    private void StopDirectoryWatcher()
    {
        _watcherDebounceTimer.Stop();
        lock (_watcherLock)
        {
            _watcherDirtyDirectories.Clear();
            _watcherFullRefresh = false;
            _watcherNeedsRestart = false;
        }

        if (_directoryWatcher is not { } watcher)
        {
            _watchedRootPath = null;
            return;
        }

        _directoryWatcher = null;
        _watchedRootPath = null;
        try
        {
            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnDirectoryWatcherChanged;
            watcher.Deleted -= OnDirectoryWatcherChanged;
            watcher.Renamed -= OnDirectoryWatcherRenamed;
            watcher.Error -= OnDirectoryWatcherError;
            watcher.Dispose();
        }
        catch
        {
            // Ignore disposal errors when the watched root was removed or unmounted.
        }
    }

    private void OnDirectoryWatcherChanged(object sender, FileSystemEventArgs e)
    {
        if (!ReferenceEquals(sender, _directoryWatcher) || _watchedRootPath is not { Length: > 0 } root)
            return;
        QueueWatcherParentPath(root, e.FullPath);
    }

    private void OnDirectoryWatcherRenamed(object sender, RenamedEventArgs e)
    {
        if (!ReferenceEquals(sender, _directoryWatcher) || _watchedRootPath is not { Length: > 0 } root)
            return;
        QueueWatcherParentPath(root, e.OldFullPath);
        QueueWatcherParentPath(root, e.FullPath);
    }

    private void OnDirectoryWatcherError(object sender, ErrorEventArgs e)
    {
        if (!ReferenceEquals(sender, _directoryWatcher)) return;
        lock (_watcherLock)
        {
            _watcherFullRefresh = true;
            _watcherNeedsRestart = true;
        }
        ScheduleWatcherDebounce();
    }

    private void QueueWatcherParentPath(string rootPath, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        string relative;
        try
        {
            relative = ProjectFileAccessPolicy.NormalizeRelativePath(Path.GetRelativePath(rootPath, fullPath));
        }
        catch
        {
            return;
        }

        if (relative.StartsWith("..", StringComparison.Ordinal)) return;
        var parentDir = relative is "." or "" ? string.Empty : ProjectFileOperations.GetParentRelativePath(relative);
        lock (_watcherLock)
        {
            if (_watcherDirtyDirectories.Count > 256)
            {
                _watcherFullRefresh = true;
            }
            else
            {
                _watcherDirtyDirectories.Add(parentDir);
            }
        }
        ScheduleWatcherDebounce();
    }

    private void ScheduleWatcherDebounce()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || !_active || Visibility != Visibility.Visible) return;
            _watcherDebounceTimer.Stop();
            _watcherDebounceTimer.Start();
        });
    }

    private void WatcherDebounceTimer_Tick(DispatcherQueueTimer sender, object args) =>
        _ = UiAsyncEventGuard.RunSafeAsync(FlushPendingWatcherChangesAsync, nameof(WatcherDebounceTimer_Tick));

    private async Task FlushPendingWatcherChangesAsync()
    {
        if (_closed || !_active || Visibility != Visibility.Visible || _project is null || ActiveRootPath is not { Length: > 0 } rootPath)
            return;

        if (_loadingRoot || _mutating)
        {
            _watcherDebounceTimer.Start();
            return;
        }

        bool fullRefresh;
        bool needsRestart;
        string[] dirtyParents;
        lock (_watcherLock)
        {
            fullRefresh = _watcherFullRefresh;
            needsRestart = _watcherNeedsRestart;
            dirtyParents = _watcherDirtyDirectories.ToArray();
            _watcherDirtyDirectories.Clear();
            _watcherFullRefresh = false;
        }

        if (needsRestart)
            EnsureDirectoryWatcher(rootPath);

        if (!fullRefresh && dirtyParents.Length == 0)
            return;

        if (!fullRefresh)
        {
            var expandedSet = new HashSet<string>(
                _rows.Where(r => r.Entry.Kind == ProjectFileEntryKind.Directory && r.IsExpanded)
                    .Select(r => ProjectFileAccessPolicy.NormalizeRelativePath(r.Entry.RelativePath)),
                StringComparer.OrdinalIgnoreCase);

            // Ignore changes inside collapsed subdirectories (e.g. .git, node_modules, bin/obj).
            var hasVisibleChange = dirtyParents.Any(parent =>
                parent.Length == 0 || expandedSet.Contains(parent));
            if (!hasVisibleChange)
                return;
        }

        await RefreshRootPreservingExpansionAsync(quiet: true);
    }

    private void StopLifetime()
    {
        var preview = _previewCancellation;
        _previewCancellation = null;
        preview?.Cancel();
        preview?.Dispose();
        var lifetime = _lifetime;
        _lifetime = null;
        lifetime?.Cancel();
        lifetime?.Dispose();
    }

    private bool _loadingRoot;

    private void ResetTree()
    {
        _treeRevision++;
        _loadingRoot = false;
        _rows.ReplaceRange(0, _rows.Count, []);
    }

    private void SetTreeLoading(bool loading)
    {
        if (TreeLoadingRing is null) return;
        var showSpinner = loading && _rows.Count == 0;
        TreeLoadingRing.IsActive = showSpinner;
        TreeLoadingRing.Visibility = showSpinner ? Visibility.Visible : Visibility.Collapsed;
        if (showSpinner)
            EmptyStatePanel.Visibility = Visibility.Collapsed;
    }

    private async Task ReloadRootAsync()
    {
        if (_project is null || ActiveRootPath is not { Length: > 0 } rootPath || _source is null || _loadingRoot) return;
        var revision = _treeRevision;
        var token = EnsureLifetime();
        _loadingRoot = true;
        SetTreeLoading(true);
        try
        {
            var snapshot = await _source.ReadDirectoryAsync(rootPath, string.Empty, token);
            if (revision != _treeRevision || token.IsCancellationRequested) return;
            _rows.ReplaceRange(0, _rows.Count, snapshot.Entries.Select(entry => new ProjectFileNode(entry, 0)));
            UpdateEmptyState(snapshot);
            if (snapshot.Warning is not null) ShowStatus(snapshot.Warning, InfoBarSeverity.Warning);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or PathTooLongException or ArgumentException)
        {
            if (revision == _treeRevision && !token.IsCancellationRequested)
            {
                ShowEmptyState("无法读取项目目录：" + ex.Message, showButton: false);
                ShowStatus("无法读取项目目录：" + ex.Message, InfoBarSeverity.Warning);
            }
        }
        finally
        {
            if (revision == _treeRevision)
            {
                _loadingRoot = false;
                SetTreeLoading(false);
                if (token.IsCancellationRequested && _active && Visibility == Visibility.Visible &&
                    !LifetimeToken.IsCancellationRequested && _lifetime is not null)
                    _ = UiAsyncEventGuard.RunSafeAsync(ReloadRootAsync, nameof(ReloadRootAsync));
            }
        }
    }

    private void UpdateEmptyState(ProjectDirectorySnapshot snapshot)
    {
        if (_project is null)
        {
            ShowEmptyState("选择一个项目后即可浏览其中的文件。", showButton: true);
            return;
        }
        if (snapshot.Entries.Count == 0)
        {
            var canCreate = ActiveRootPath is { Length: > 0 } && string.IsNullOrWhiteSpace(snapshot.Warning);
            ShowEmptyState(
                string.IsNullOrWhiteSpace(snapshot.Warning) ? "该项目目录为空，可新建文件或拖入文件。" : snapshot.Warning!,
                showButton: false,
                showCreateActions: canCreate);
            return;
        }
        EmptyStatePanel.Visibility = Visibility.Collapsed;
        FileTree.Visibility = Visibility.Visible;
    }

    private void ShowEmptyState(string text, bool showButton, bool showCreateActions = false)
    {
        FileTree.Visibility = Visibility.Collapsed;
        EmptyStateText.Text = text;
        EmptyStateButton.Visibility = showButton ? Visibility.Visible : Visibility.Collapsed;
        EmptyStateActionsPanel.Visibility = showCreateActions ? Visibility.Visible : Visibility.Collapsed;
        EmptyStatePanel.Visibility = Visibility.Visible;
    }

    private async Task SetExpandedAsync(ProjectFileNode row, bool expanded, bool refresh = false)
    {
        if (row.Entry.Kind != ProjectFileEntryKind.Directory || !_rows.Contains(row)) return;
        if (!expanded)
        {
            if (row.IsExpanded) ReplaceChildren(row, [], false);
            return;
        }
        if ((row.IsExpanded && !refresh) || !_loadingDirectories.Add(row)) return;
        var revision = _treeRevision;
        var wasExpanded = row.IsExpanded;
        var token = LifetimeToken;
        try
        {
            var path = row.Entry.RelativePath;
            var snapshot = refresh ? await ReReadDirectoryAsync(path) : await LoadDirectoryAsync(path);
            if (snapshot is null || revision != _treeRevision || token.IsCancellationRequested || !_rows.Contains(row) ||
                (wasExpanded && !row.IsExpanded)) return;
            ReplaceChildren(row, snapshot.Entries.Select(entry => new ProjectFileNode(entry, row.Depth + 1)), true);
            if (snapshot.Warning is not null) ShowStatus(snapshot.Warning, InfoBarSeverity.Warning);
        }
        finally { _loadingDirectories.Remove(row); }
    }

    private void ReplaceChildren(ProjectFileNode row, IEnumerable<ProjectFileNode> children, bool expanded)
    {
        var savedOffset = CaptureScrollOffset();
        var index = _rows.IndexOf(row) + 1;
        var end = index;
        while (end < _rows.Count && _rows[end].Depth > row.Depth) end++;
        var selected = FileTree.SelectedItem as ProjectFileNode;
        var selectionIndex = selected is null ? -1 : _rows.IndexOf(selected);
        var focused = XamlRoot is not null &&
            FindAncestor<ListViewItem>(FocusManager.GetFocusedElement(XamlRoot) as DependencyObject) is not null;
        var childList = children as IReadOnlyList<ProjectFileNode> ?? children.ToArray();
        row.SetExpanded(expanded);
        var didReset = _rows.ReplaceRangeIncremental(index, end - index, childList);
        if (selected is not null || focused)
        {
            var selectionRemoved = selectionIndex >= index && selectionIndex < end;
            var target = selectionRemoved ? row : (selected ?? row);
            if (!ReferenceEquals(FileTree.SelectedItem, target))
                FileTree.SelectedItem = target;
            if (focused && selectionRemoved)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(FileTree.SelectedItem, target) && FileTree.ContainerFromItem(target) is Control container)
                        container.Focus(FocusState.Keyboard);
                });
            }
        }

        if (didReset)
            RestoreScrollOffset(savedOffset);
    }

    private static T? FindDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) return null;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private double CaptureScrollOffset() =>
        FindDescendant<ScrollViewer>(FileTree)?.VerticalOffset ?? 0;

    private void RestoreScrollOffset(double offset)
    {
        if (_closed || offset <= 0) return;
        FileTree.UpdateLayout();
        if (FindDescendant<ScrollViewer>(FileTree) is { } viewer)
            viewer.ChangeView(null, Math.Min(offset, viewer.ScrollableHeight), null, disableAnimation: true);

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
            if (_closed) return;
            FileTree.UpdateLayout();
            if (FindDescendant<ScrollViewer>(FileTree) is { } deferred)
                deferred.ChangeView(null, Math.Min(offset, deferred.ScrollableHeight), null, disableAnimation: true);
        });
    }

    private void FileTree_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (_project is null || ActiveRootPath is not { Length: > 0 }) return;
        var item = FindAncestor<ListViewItem>(args.OriginalSource as DependencyObject);
        args.TryGetPosition(FileTree, out var position);
        if (item is null || FileTree.ItemFromContainer(item) is not ProjectFileNode row)
        {
            var rootContext = new ProjectFileMenuContext(false, false, CanPasteIntoCurrentRoot());
            ShowContextMenu(ProjectFileContextMenu.BuildRootMenu(rootContext), row: null, position, FileTree);
            args.Handled = true;
            return;
        }

        var directory = row.Entry.Kind == ProjectFileEntryKind.Directory;
        var context = new ProjectFileMenuContext(
            directory && !row.IsExpanded,
            directory && row.IsExpanded,
            CanPasteIntoCurrentRoot());
        ShowContextMenu(ProjectFileContextMenu.Build(row.Entry, context), row, position, FileTree);
        args.Handled = true;
    }

    private void TreeHost_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (args.Handled || _project is null || ActiveRootPath is not { Length: > 0 }) return;
        if (args.OriginalSource is DependencyObject source && FindAncestor<Button>(source) is not null) return;
        args.TryGetPosition(TreeHost, out var position);
        var rootContext = new ProjectFileMenuContext(false, false, CanPasteIntoCurrentRoot());
        ShowContextMenu(ProjectFileContextMenu.BuildRootMenu(rootContext), row: null, position, TreeHost);
        args.Handled = true;
    }

    /// <summary>Walks up the visual tree; returns null when nothing matches.</summary>
    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is T match) return match;
        }

        return null;
    }

    private void ShowContextMenu(
        IReadOnlyList<ProjectFileMenuItem> items,
        ProjectFileNode? row,
        Point position,
        FrameworkElement anchor)
    {
        var revision = _treeRevision;
        var menu = new MenuFlyout();
        foreach (var item in items)
        {
            if (item.IsSeparator)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                continue;
            }

            var menuItem = new MenuFlyoutItem
            {
                Text = item.Text,
                IsEnabled = item.IsEnabled,
                Icon = string.IsNullOrEmpty(item.Glyph) ? null : new FontIcon { Glyph = item.Glyph }
            };
            if (item.DisabledReason is not null)
                ToolTipService.SetToolTip(menuItem, item.DisabledReason);
            if (item.Command is { } command)
                menuItem.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
                {
                    await ExecuteMenuCommandAsync(command, row, revision);
                }, "SidebarFilesPage.ContextMenuCommand", _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Warning));
            menu.Items.Add(menuItem);
        }

        menu.ShowAt(anchor, new FlyoutShowOptions { Position = position, ShowMode = FlyoutShowMode.Standard });
    }

    private async Task ExecuteMenuCommandAsync(
        ProjectFileMenuCommand command,
        ProjectFileNode? row,
        int revision)
    {
        if (revision != _treeRevision) return;
        if (row is not null && !_rows.Contains(row)) return;

        if (row is null)
        {
            switch (command)
            {
                case ProjectFileMenuCommand.NewFile:
                    await CreateEntryInteractiveAsync(string.Empty, isDirectory: false);
                    break;
                case ProjectFileMenuCommand.NewFolder:
                    await CreateEntryInteractiveAsync(string.Empty, isDirectory: true);
                    break;
                case ProjectFileMenuCommand.Paste:
                    await PasteIntoDirectoryAsync(string.Empty);
                    break;
                case ProjectFileMenuCommand.OpenContainingFolder:
                    if (ActiveRootPath is { Length: > 0 } rootPath && _shell is not null)
                    {
                        var error = await _shell.OpenFolderAsync(rootPath);
                        if (error is not null) ShowStatus(error, InfoBarSeverity.Warning);
                    }
                    break;
                case ProjectFileMenuCommand.RefreshDirectory:
                    await RefreshRootPreservingExpansionAsync();
                    break;
            }
            return;
        }

        var entry = row.Entry;
        switch (command)
        {
            case ProjectFileMenuCommand.Expand:
                await SetExpandedAsync(row, true);
                break;
            case ProjectFileMenuCommand.Collapse:
                await SetExpandedAsync(row, false);
                break;
            case ProjectFileMenuCommand.NewFile:
                await CreateEntryInteractiveAsync(
                    entry.Kind == ProjectFileEntryKind.Directory
                        ? entry.RelativePath
                        : ProjectFileOperations.GetParentRelativePath(entry.RelativePath),
                    isDirectory: false);
                break;
            case ProjectFileMenuCommand.NewFolder:
                await CreateEntryInteractiveAsync(
                    entry.Kind == ProjectFileEntryKind.Directory
                        ? entry.RelativePath
                        : ProjectFileOperations.GetParentRelativePath(entry.RelativePath),
                    isDirectory: true);
                break;
            case ProjectFileMenuCommand.Rename:
                await RenameEntryInteractiveAsync(entry);
                break;
            case ProjectFileMenuCommand.Cut:
                SetInternalClipboard(entry, isCut: true);
                break;
            case ProjectFileMenuCommand.Copy:
                SetInternalClipboard(entry, isCut: false);
                break;
            case ProjectFileMenuCommand.Paste:
                await PasteIntoDirectoryAsync(
                    entry.Kind == ProjectFileEntryKind.Directory
                        ? entry.RelativePath
                        : ProjectFileOperations.GetParentRelativePath(entry.RelativePath));
                break;
            case ProjectFileMenuCommand.Duplicate:
                await DuplicateEntryAsync(entry);
                break;
            case ProjectFileMenuCommand.Delete:
                await DeleteEntryInteractiveAsync(entry);
                break;
            case ProjectFileMenuCommand.Preview:
                await ShowPreviewAsync(entry);
                break;
            case ProjectFileMenuCommand.Open:
                if (ProjectFileAccessPolicy.IsExecutableFile(entry.Name))
                    await RunExecutableEntryAsync(entry);
                else
                    await OpenEntryExternallyAsync(entry, openContainingFolder: false);
                break;
            case ProjectFileMenuCommand.Reveal:
                await RevealEntryAsync(entry);
                break;
            case ProjectFileMenuCommand.OpenContainingFolder:
                await OpenEntryExternallyAsync(entry, openContainingFolder: true);
                break;
            case ProjectFileMenuCommand.CopyFullPath:
                CopyFullPath(entry);
                break;
            case ProjectFileMenuCommand.CopyRelativePath:
                CopyRelativePath(entry);
                break;
            case ProjectFileMenuCommand.RefreshDirectory:
                if (row.IsExpanded) await SetExpandedAsync(row, true, refresh: true);
                else
                {
                    _session.InvalidateDirectory(entry.RelativePath);
                    await ReReadDirectoryAsync(entry.RelativePath);
                }
                break;
            case ProjectFileMenuCommand.FileInfo:
                await ShowFileInfoAsync(entry);
                break;
        }
    }

    private void FileTree_ItemInvoked(object sender, ItemClickEventArgs args) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (args.ClickedItem is not ProjectFileNode row) return;
        await Task.Yield();
        if (_rows.Contains(row)) await InvokeRowAsync(row);
    }, nameof(FileTree_ItemInvoked), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Warning));

    private Task InvokeRowAsync(ProjectFileNode row)
    {
        if (row.Entry.Kind == ProjectFileEntryKind.Directory)
            return SetExpandedAsync(row, !row.IsExpanded);
        if (row.Entry.Kind == ProjectFileEntryKind.Link)
            ShowStatus(row.Entry.Status ?? "暂不支持打开链接或快捷方式。", InfoBarSeverity.Warning);
        else if (!ProjectFileAccessPolicy.IsExecutableFile(row.Entry.Name))
            return ShowPreviewAsync(row.Entry);
        return Task.CompletedTask;
    }

    private void FileTree_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var item = FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
        if (item is null || FileTree.ItemFromContainer(item) is not ProjectFileNode row ||
            row.Entry.Kind != ProjectFileEntryKind.File || !ProjectFileAccessPolicy.IsExecutableFile(row.Entry.Name)) return;
        e.Handled = true;
        await RunExecutableEntryAsync(row.Entry);
    }, nameof(FileTree_DoubleTapped), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Warning));

    private void FileTree_KeyDown(object sender, KeyRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var ctrlDown = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0;
        var shiftDown = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != 0;
        var container = FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
        var row = (container is null ? FileTree.SelectedItem : FileTree.ItemFromContainer(container)) as ProjectFileNode;

        if (ctrlDown && e.Key == VirtualKey.N)
        {
            e.Handled = true;
            await CreateEntryInteractiveAsync(ResolveSelectedTargetDirectory(row), isDirectory: shiftDown);
            return;
        }
        if (ctrlDown && e.Key == VirtualKey.V)
        {
            e.Handled = true;
            await PasteIntoDirectoryAsync(ResolveSelectedTargetDirectory(row));
            return;
        }
        if (e.Key == VirtualKey.F5)
        {
            e.Handled = true;
            await RefreshRootPreservingExpansionAsync();
            return;
        }

        if (row is null) return;
        if (ctrlDown && e.Key == VirtualKey.X)
        {
            if (row.Entry.Kind is ProjectFileEntryKind.File or ProjectFileEntryKind.Directory)
            {
                e.Handled = true;
                SetInternalClipboard(row.Entry, isCut: true);
            }
            return;
        }
        if (ctrlDown && e.Key == VirtualKey.C)
        {
            if (row.Entry.Kind is ProjectFileEntryKind.File or ProjectFileEntryKind.Directory)
            {
                e.Handled = true;
                SetInternalClipboard(row.Entry, isCut: false);
            }
            return;
        }
        if (e.Key == VirtualKey.F2)
        {
            if (row.Entry.Kind is ProjectFileEntryKind.File or ProjectFileEntryKind.Directory)
            {
                e.Handled = true;
                await RenameEntryInteractiveAsync(row.Entry);
            }
            return;
        }
        if (e.Key == VirtualKey.Delete)
        {
            if (row.Entry.Kind is ProjectFileEntryKind.File or ProjectFileEntryKind.Directory)
            {
                e.Handled = true;
                await DeleteEntryInteractiveAsync(row.Entry);
            }
            return;
        }

        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            if (row.Entry.Kind == ProjectFileEntryKind.File && ProjectFileAccessPolicy.IsExecutableFile(row.Entry.Name))
                await RunExecutableEntryAsync(row.Entry);
            else
                await InvokeRowAsync(row);
        }
        else if (e.Key is VirtualKey.Left or VirtualKey.Right)
        {
            var index = _rows.IndexOf(row);
            if (e.Key == VirtualKey.Right && row.Entry.Kind == ProjectFileEntryKind.Directory)
            {
                e.Handled = true;
                if (!row.IsExpanded) await SetExpandedAsync(row, true);
                else if (index + 1 < _rows.Count && _rows[index + 1].Depth > row.Depth) FocusRow(_rows[index + 1]);
            }
            else if (e.Key == VirtualKey.Left && (row.IsExpanded || row.Depth > 0))
            {
                e.Handled = true;
                if (row.IsExpanded) await SetExpandedAsync(row, false);
                else
                    for (var i = index - 1; i >= 0; i--)
                        if (_rows[i].Depth < row.Depth) { FocusRow(_rows[i]); break; }
            }
        }
    }, nameof(FileTree_KeyDown), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Warning));

    private void FocusRow(ProjectFileNode row)
    {
        FileTree.SelectedItem = row;
        FileTree.ScrollIntoView(row);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(FileTree.SelectedItem, row) && FileTree.ContainerFromItem(row) is Control item)
                item.Focus(FocusState.Keyboard);
        });
    }

    private async Task RunExecutableEntryAsync(ProjectFileEntry entry)
    {
        if (_shell is null) return;
        var fullPath = TryResolveFullPath(entry);
        if (fullPath is null) return;

        var error = await _shell.RunExecutableAsync(fullPath, entry.Name);
        if (error is not null)
        {
            ShowStatus(error, InfoBarSeverity.Warning);
        }
    }


    private async Task<ProjectDirectorySnapshot?> LoadDirectoryAsync(string relativeDirectory)
    {
        if (_project is null || ActiveRootPath is not { Length: > 0 } rootPath || _source is null) return null;
        var generation = _session.ProjectGeneration;
        var cached = _session.TryGetSnapshot(relativeDirectory);
        if (cached is not null) return cached;
        try
        {
            var snapshot = await _source.ReadDirectoryAsync(rootPath, relativeDirectory, LifetimeToken);
            if (!IsCurrent(generation)) return null;
            _session.StoreSnapshot(relativeDirectory, snapshot);
            return snapshot;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<ProjectDirectorySnapshot?> ReReadDirectoryAsync(string relativeDirectory)
    {
        if (_project is null || ActiveRootPath is not { Length: > 0 } rootPath || _source is null) return null;
        var generation = _session.ProjectGeneration;
        try
        {
            var snapshot = await _source.ReadDirectoryAsync(rootPath, relativeDirectory, LifetimeToken);
            if (!IsCurrent(generation)) return null;
            _session.StoreSnapshot(relativeDirectory, snapshot);
            return snapshot;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    private async Task ShowPreviewAsync(ProjectFileEntry entry)
    {
        if (_project is null || ActiveRootPath is not { Length: > 0 } rootPath || _source is null) return;
        _previewCancellation?.Cancel();
        _previewCancellation?.Dispose();
        _previewCancellation = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken);
        var token = _previewCancellation.Token;
        var generation = ++_previewGeneration;
        _previewEntry = entry;
        _lastPreview = null;
        _session.RememberSelection(entry.RelativePath);
        _previewVisible = true;
        TreeHost.Visibility = Visibility.Collapsed;
        PreviewHost.Visibility = Visibility.Visible;
        PageLevelChanged?.Invoke(PageLevel);
        PreviewProgress.IsActive = true;
        PreviewProgress.Visibility = Visibility.Visible;
        HidePreviewContent();
        var isExe = ProjectFileAccessPolicy.IsExecutableFile(entry.Name);
        PreviewOpenButton.IsEnabled = isExe || ProjectFileAccessPolicy.CanOpenExternally(entry.Name);
        PreviewOpenButtonText.Text = isExe ? "运行" : "打开";
        ToolTipService.SetToolTip(PreviewOpenButton, isExe ? "运行程序" : "系统打开");
        AutomationProperties.SetName(PreviewOpenButton, isExe ? "运行程序" : "系统打开");
        UpdateHeaderPresentation();

        try
        {
            var preview = await _source.ReadPreviewAsync(rootPath, entry.RelativePath, token);
            if (generation != _previewGeneration || token.IsCancellationRequested) return;
            await RenderPreviewAsync(preview);
        }
        catch (OperationCanceledException)
        {
            // A newer selection already claimed the preview surface.
        }
        finally
        {
            if (generation == _previewGeneration)
            {
                PreviewProgress.IsActive = false;
                PreviewProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async Task RenderPreviewAsync(ProjectFilePreview preview)
    {
        if (!_previewVisible) return;
        _lastPreview = preview;
        if (preview.Kind == ProjectFilePreviewKind.Image && preview.ImageBytes is { Length: > 0 })
        {
            var bitmap = new BitmapImage { DecodePixelWidth = 1920 };
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(preview.ImageBytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            try
            {
                await bitmap.SetSourceAsync(stream);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                MetadataText.Text = "图片无法预览，可用系统默认应用打开。";
                MetadataPanel.Visibility = Visibility.Visible;
                ShowStatus("无法显示图片：" + exception.Message, InfoBarSeverity.Warning);
                return;
            }
            PreviewImage.Source = bitmap;
            ImageScrollViewer.Visibility = Visibility.Visible;
            if (preview.Warning is not null) ShowStatus(preview.Warning, InfoBarSeverity.Warning);
            return;
        }

        if (preview.Truncated && preview.Kind is ProjectFilePreviewKind.Text or ProjectFilePreviewKind.Markdown)
        {
            await LoadTextWindowAsync(0, backwards: false);
            return;
        }

        if (preview.Kind == ProjectFilePreviewKind.Markdown && preview.Text is not null)
        {
            ReviewMarkdownRenderer.Render(PreviewMarkdownBox, preview.Text);
            MarkdownScrollViewer.Visibility = Visibility.Visible;
        }
        else if (preview.Kind == ProjectFilePreviewKind.Text && preview.Text is not null)
        {
            PreviewTextBox.Text = preview.Text;
            TextScrollViewer.Visibility = Visibility.Visible;
            TextScrollViewer.ChangeView(0, 0, null, true);
        }
        else
        {
            MetadataText.Text = preview.Warning ?? "暂不支持预览此文件。";
            MetadataPanel.Visibility = Visibility.Visible;
        }

        UpdateHeaderPresentation();

        if (preview.Warning is not null)
            ShowStatus(preview.Warning, preview.Kind == ProjectFilePreviewKind.Metadata
                ? InfoBarSeverity.Informational
                : InfoBarSeverity.Warning);
    }

    private void HidePreviewContent()
    {
        ResetTextWindow();
        PreviewTextBox.Text = string.Empty;
        PreviewMarkdownBox.Blocks.Clear();
        TextScrollViewer.Visibility = Visibility.Collapsed;
        MarkdownScrollViewer.Visibility = Visibility.Collapsed;
        ImageScrollViewer.Visibility = Visibility.Collapsed;
        MetadataPanel.Visibility = Visibility.Collapsed;
        PreviewImage.Source = null;
        UpdateHeaderPresentation();
    }

    private void ResetTextWindow()
    {
        _textWindowLoad?.Cancel();
        _textWindowLoad = null;
        _textWindow = null;
        TextPosition.Visibility = Visibility.Collapsed;
        PreviewTextBox.TextWrapping = TextWrapping.NoWrap;
        TextScrollViewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
    }

    private async Task LoadTextWindowAsync(long position, bool backwards, bool debounce = false)
    {
        if (_project is null || ActiveRootPath is not { Length: > 0 } rootPath || _source is null || _lastPreview is not { Truncated: true } preview ||
            _lifetime is not { IsCancellationRequested: false } lifetime) return;
        _textWindowLoad?.Cancel();
        using var load = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        _textWindowLoad = load;
        try
        {
            if (debounce) await Task.Delay(120, load.Token);
            var window = await _source.ReadTextWindowAsync(rootPath, preview, position, backwards, load.Token);
            if (load.IsCancellationRequested || !_previewVisible || !ReferenceEquals(_textWindowLoad, load)) return;
            _textWindow = window;
            PreviewTextBox.TextWrapping = TextWrapping.Wrap;
            PreviewTextBox.Text = window.Text;
            TextScrollViewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            TextScrollViewer.Visibility = Visibility.Visible;
            TextPosition.Visibility = Visibility.Visible;
            UpdateHeaderPresentation();
            _syncingTextPosition = true;
            try
            {
                TextPosition.Value = window.End == window.Length ? 100 : window.Start * 100d / window.Length;
                TextScrollViewer.UpdateLayout();
                TextScrollViewer.ChangeView(0, backwards ? TextScrollViewer.ScrollableHeight : 0, null, true);
            }
            finally { _syncingTextPosition = false; }
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
        {
            if (!load.IsCancellationRequested && ReferenceEquals(_textWindowLoad, load))
            {
                var message = ex is System.Text.DecoderFallbackException ? "此处文字编码不支持，无法预览。" : ex.Message;
                if (_textWindow is null)
                {
                    MetadataText.Text = message;
                    MetadataPanel.Visibility = Visibility.Visible;
                }
                ShowStatus(message, InfoBarSeverity.Warning);
            }
        }
        finally { if (ReferenceEquals(_textWindowLoad, load)) _textWindowLoad = null; }
    }

    private void TextPosition_ValueChanged(object sender, RangeBaseValueChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_syncingTextPosition || _textWindow is not { } window) return;
        var end = e.NewValue >= 100;
        var position = (long)((decimal)e.NewValue * window.Length / 100m);
        await LoadTextWindowAsync(position, backwards: end, debounce: true);
    }, nameof(TextPosition_ValueChanged), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Warning));

    private void TextScrollViewer_PointerWheelChanged(object sender, PointerRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_textWindow is not { } window || _textWindowLoad is not null) return;
        var pointer = e.GetCurrentPoint(TextScrollViewer).Properties;
        if (pointer.IsHorizontalMouseWheel) return;
        var backwards = pointer.MouseWheelDelta > 0;
        if (!CanScrollTextWindow(window, backwards)) return;
        e.Handled = true;
        await LoadTextWindowAsync(backwards ? window.Start : window.End, backwards);
    }, nameof(TextScrollViewer_PointerWheelChanged), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Warning));

    private void TextScrollViewer_KeyDown(object sender, KeyRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_textWindow is not { } window || _textWindowLoad is not null) return;
        if (e.Key is VirtualKey.Home or VirtualKey.End)
        {
            e.Handled = true;
            var end = e.Key == VirtualKey.End;
            await LoadTextWindowAsync(end ? window.Length : 0, end);
        }
        else if (e.Key is VirtualKey.PageUp or VirtualKey.PageDown or VirtualKey.Up or VirtualKey.Down)
        {
            var backwards = e.Key is VirtualKey.PageUp or VirtualKey.Up;
            if (!CanScrollTextWindow(window, backwards)) return;
            e.Handled = true;
            await LoadTextWindowAsync(backwards ? window.Start : window.End, backwards);
        }
    }, nameof(TextScrollViewer_KeyDown), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Warning));

    private bool CanScrollTextWindow(ProjectTextWindow window, bool backwards) => backwards
        ? window.Start > window.ContentStart && TextScrollViewer.VerticalOffset < 1
        : window.End < window.Length && TextScrollViewer.VerticalOffset >= TextScrollViewer.ScrollableHeight - 1;

    private void NewFileButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await CreateEntryInteractiveAsync(ResolveSelectedTargetDirectory(FileTree.SelectedItem as ProjectFileNode), isDirectory: false);
    }, nameof(NewFileButton_Click), _ => ShowStatus("创建文件失败，请重试。", InfoBarSeverity.Warning));

    private void NewFolderButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await CreateEntryInteractiveAsync(ResolveSelectedTargetDirectory(FileTree.SelectedItem as ProjectFileNode), isDirectory: true);
    }, nameof(NewFolderButton_Click), _ => ShowStatus("创建文件夹失败，请重试。", InfoBarSeverity.Warning));

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_project is null || ActiveRootPath is not { Length: > 0 }) return;
        await RefreshRootPreservingExpansionAsync();
    }, nameof(RefreshButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Warning));

    private void OpenRootButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_project is null || ActiveRootPath is not { Length: > 0 } rootPath || _shell is null) return;
        var error = await _shell.OpenFolderAsync(rootPath);
        if (error is not null) ShowStatus(error, InfoBarSeverity.Warning);
    }, nameof(OpenRootButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Warning));

    private void EmptyStateButton_Click(object sender, RoutedEventArgs e) =>
        OpenMainWindowRequested?.Invoke();

    private void PreviewBackButton_Click(object sender, RoutedEventArgs e)
    {
        DismissToolbarImmediate();
        _ = NavigateToPrimaryPageAsync();
    }

    private void FilesRootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateHeaderPresentation();

    private void FilesRootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_closed || !IsToolbarLogicallyOpen || _elementSelectionActive || _flyoutOpen)
            return;
        if (e.OriginalSource is DependencyObject source && IsDescendantOf(source, FilesToolbarContainer))
            return;

        _toolbarState.ResetManualVisibility();
        _hoverTracker.ExitToolbar();
        _toolbarFocused = false;
        UpdateToolbarState(collapseImmediately: true);
    }

    private void FilesRootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        var altDown = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) & CoreVirtualKeyStates.Down) != 0;
        var ctrlDown = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0;
        var shiftDown = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != 0;
        if (e.Key == VirtualKey.F6 || (altDown && e.Key == VirtualKey.M))
        {
            e.Handled = true;
            RevealToolbarForInput();
            return;
        }

        if (altDown && e.Key == VirtualKey.Left && _previewVisible)
        {
            e.Handled = true;
            DismissToolbarImmediate();
            _ = NavigateToPrimaryPageAsync();
            return;
        }

        if (!_previewVisible && _project is not null && ActiveRootPath is { Length: > 0 })
        {
            if (e.Key == VirtualKey.F5)
            {
                e.Handled = true;
                _ = UiAsyncEventGuard.RunSafeAsync(() => RefreshRootPreservingExpansionAsync(), "SidebarFilesPage.F5Refresh");
                return;
            }
            if (ctrlDown && e.Key == VirtualKey.N)
            {
                e.Handled = true;
                _ = UiAsyncEventGuard.RunSafeAsync(
                    () => CreateEntryInteractiveAsync(ResolveSelectedTargetDirectory(FileTree.SelectedItem as ProjectFileNode), isDirectory: shiftDown),
                    "SidebarFilesPage.CtrlNCreate");
                return;
            }
        }

        if (e.Key == VirtualKey.Escape)
        {
            if (IsToolbarLogicallyOpen)
            {
                e.Handled = true;
                DismissToolbarFromEscape();
            }
            else if (_previewVisible)
            {
                e.Handled = true;
                _ = NavigateToPrimaryPageAsync();
            }
        }
    }

    private void UpdateHeaderPresentation()
    {
        if (_closed || ToolbarTitleText is null || ToolbarSubtitleText is null)
            return;

        var header = SidebarFilesHeaderState.ResolveHeader(
            _previewVisible,
            _project?.Name,
            ActiveRootPath,
            _previewEntry?.Name,
            _previewEntry?.RelativePath);

        ToolbarTitleText.Text = header.Title;
        ToolTipService.SetToolTip(ToolbarTitleText, header.Title);
        ToolbarSubtitleText.Text = header.Subtitle;
        ToolbarSubtitleText.Visibility = header.ShowSubtitle ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(ToolbarSubtitleText, header.ShowSubtitle ? header.Subtitle : null);

        PreviewBackButton.Visibility = header.ShowBackButton ? Visibility.Visible : Visibility.Collapsed;
        TreeActionsPanel.Visibility = _previewVisible ? Visibility.Collapsed : Visibility.Visible;
        PreviewActionsPanel.Visibility = _previewVisible ? Visibility.Visible : Visibility.Collapsed;
        RootFolderCombo.Visibility = !_previewVisible && _rootState.Roots.Count > 1
            ? Visibility.Visible
            : Visibility.Collapsed;

        var canCopyContent = _previewVisible &&
            (MarkdownScrollViewer.Visibility == Visibility.Visible || TextScrollViewer.Visibility == Visibility.Visible);
        var widthDip = FilesRootGrid.ActualWidth > 0 ? FilesRootGrid.ActualWidth : ActualWidth;
        var insets = FilesToolbarContainer.Margin;
        var actionLayout = SidebarFilesHeaderState.ResolvePreviewActionLayout(
            Math.Max(0, widthDip - insets.Left - insets.Right), canCopyContent);

        PreviewCopyPathButton.Visibility = actionLayout.InlineCopyPath ? Visibility.Visible : Visibility.Collapsed;
        PreviewCopyContentButton.Visibility = actionLayout.InlineCopyContent ? Visibility.Visible : Visibility.Collapsed;
        PreviewOverflowButton.Visibility = actionLayout.ShowOverflowButton ? Visibility.Visible : Visibility.Collapsed;
        PreviewOverflowCopyPathItem.Visibility = Visibility.Visible;
        PreviewOverflowCopyContentItem.Visibility = canCopyContent ? Visibility.Visible : Visibility.Collapsed;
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
        if (_hoverTracker.IsPointerOnTrigger || _toolbarState.IsDwellPending || _toolbarState.IsExpanded)
        {
            _hoverTracker.ExitTrigger();
            UpdateToolbarState();
        }
    }

    internal void ToggleToolbarFromHeader(bool focusOnOpen = false)
    {
        if (_closed) return;
        var expanded = !IsToolbarLogicallyOpen;
        _toolbarState.SetManualVisibility(expanded);
        if (!expanded) DismissToolbarInput();
        UpdateToolbarState();
        if (expanded && focusOnOpen) FocusPrimaryToolbarControl();
    }

    internal void DismissToolbarFromKeyboard()
    {
        if (!_closed)
            DismissToolbarFromEscape();
    }

    internal void DismissToolbarImmediate()
    {
        if (_closed) return;
        _toolbarTransitionTimer.Stop();
        _hoverTracker.Reset();
        _flyoutOpen = false;
        _toolbarFocused = false;
        PreviewOverflowFlyout.Hide();
        RootFolderCombo.IsDropDownOpen = false;
        _toolbarState.ResetManualVisibility();
        _toolbarState.Update(
            new SidebarFilesToolbarSignals(false, false, false, false, false),
            _clock.Elapsed,
            collapseImmediately: true);
        HideToolbarImmediate();
    }

    internal void RevealToolbarForInput()
    {
        if (_closed) return;
        _toolbarState.SetManualVisibility(true);
        _toolbarTransitionTimer.Stop();
        UpdateToolbarState();
        FocusPrimaryToolbarControl();
    }

    internal void ClearHoverState()
    {
        if (_closed) return;
        _hoverTracker.Reset();
        _flyoutOpen = false;
        _toolbarFocused = false;
        PreviewOverflowFlyout.Hide();
        RootFolderCombo.IsDropDownOpen = false;
        _toolbarState.ResetManualVisibility();
        UpdateToolbarState(collapseImmediately: true);
    }

    internal void SetElementSelectionActive(bool active)
    {
        if (_closed) return;
        _elementSelectionActive = active;
        if (active)
        {
            _toolbarTransitionTimer.Stop();
            if (FilesToolbarContainer.Visibility == Visibility.Visible &&
                _toolbarVisualPhase == SidebarBrowserToolbarVisualPhase.Closing)
            {
                ShowToolbarImmediate();
            }
            UpdateToolbarState();
            return;
        }

        if (IsToolbarLogicallyOpen)
        {
            SyncToolbarPointerExit();
            UpdateToolbarState();
        }
    }

    private void FocusPrimaryToolbarControl()
    {
        if (_previewVisible && PreviewBackButton.Visibility == Visibility.Visible)
        {
            PreviewBackButton.Focus(FocusState.Programmatic);
            return;
        }

        if (RefreshButton.IsEnabled)
        {
            RefreshButton.Focus(FocusState.Programmatic);
            return;
        }

        FilesToolbarContainer.Focus(FocusState.Programmatic);
    }

    private void DismissToolbarFromEscape()
    {
        _toolbarState.SetManualVisibility(false);
        DismissToolbarInput();
        UpdateToolbarState();
    }

    private void DismissToolbarInput()
    {
        PreviewOverflowFlyout.Hide();
        RootFolderCombo.IsDropDownOpen = false;
        _flyoutOpen = false;
        _toolbarFocused = false;
        _hoverTracker.ExitToolbar();
        MoveFocusOutOfToolbar();
    }

    private void MoveFocusOutOfToolbar()
    {
        if (_previewVisible)
        {
            if (TextScrollViewer.Visibility == Visibility.Visible)
            {
                TextScrollViewer.Focus(FocusState.Programmatic);
                return;
            }
        }
        else if (FileTree.Visibility == Visibility.Visible)
        {
            FileTree.Focus(FocusState.Programmatic);
            return;
        }

        if (_toolbarTrigger is null || !_toolbarTrigger.Focus(FocusState.Programmatic))
            FilesRootGrid.Focus(FocusState.Programmatic);
    }

    private void ToolbarOverlay_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!IsToolbarLogicallyOpen) return;
        _hoverTracker.EnterToolbar();
        UpdateToolbarState();
    }

    private void ToolbarOverlay_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!IsToolbarLogicallyOpen) return;
        if (_toolbarState.IsExpanded && !_hoverTracker.IsPointerInToolbar)
        {
            _hoverTracker.EnterToolbar();
            UpdateToolbarState();
        }
    }

    private void ToolbarOverlay_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _hoverTracker.ExitToolbar();
        UpdateToolbarState();
    }

    private void FilesToolbarContainer_GotFocus(object sender, RoutedEventArgs e)
    {
        if (!IsToolbarLogicallyOpen)
        {
            MoveFocusOutOfToolbar();
            return;
        }

        _toolbarFocused = true;
        UpdateToolbarState();
    }

    private void FilesToolbarContainer_LostFocus(object sender, RoutedEventArgs e)
    {
        _toolbarFocused = false;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed) return;
            if (IsToolbarLogicallyOpen &&
                XamlRoot is not null &&
                FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused &&
                IsDescendantOf(focused, FilesToolbarContainer))
            {
                _toolbarFocused = true;
            }

            UpdateToolbarState();
        });
    }

    private void ToolbarFlyout_Opened(object? sender, object e)
    {
        _flyoutOpen = true;
        _toolbarTransitionTimer.Stop();
        UpdateToolbarState();
    }

    private void ToolbarFlyout_Closed(object? sender, object e)
    {
        _flyoutOpen = PreviewOverflowFlyout.IsOpen || RootFolderCombo.IsDropDownOpen;
        UpdateToolbarState();
    }

    private static bool IsDescendantOf(DependencyObject element, DependencyObject ancestor)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor)) return true;
        }

        return false;
    }

    private void ToolbarTransitionTimer_Tick(DispatcherQueueTimer sender, object args)
        => UiAsyncEventGuard.RunSafe(() =>
        {
            if (_closed) return;
            SyncToolbarPointerExit();
            UpdateToolbarState();
        }, "SidebarFilesPage.ToolbarTransitionTimer");

    private void UpdateToolbarState(bool collapseImmediately = false)
    {
        if (_closed) return;
        var signals = new SidebarFilesToolbarSignals(
            IsPointerOnTrigger: _hoverTracker.IsPointerOnTrigger,
            IsPointerInToolbar: _hoverTracker.IsPointerInToolbar,
            IsToolbarFocused: _toolbarFocused,
            IsFlyoutOpen: _flyoutOpen || PreviewOverflowFlyout.IsOpen || RootFolderCombo.IsDropDownOpen,
            IsElementSelectionActive: _elementSelectionActive);

        var now = _clock.Elapsed;
        var expanded = _toolbarState.Update(signals, now, collapseImmediately);
        ApplyToolbarVisibility(expanded);

        var transitionPending = _hoverTracker.IsPointerOver ||
                                _toolbarState.GetRemainingDwellDelay(now).HasValue ||
                                _toolbarState.GetRemainingCollapseDelay(now).HasValue;
        if (transitionPending && !_toolbarTransitionTimer.IsRunning)
            _toolbarTransitionTimer.Start();
        else if (!transitionPending && _toolbarTransitionTimer.IsRunning)
            _toolbarTransitionTimer.Stop();
    }

    private void SyncToolbarPointerExit()
    {
        var canKeepToolbarOpen = _toolbarState.IsExpanded &&
            (_hoverTracker.IsPointerOver || _toolbarState.GetRemainingCollapseDelay(_clock.Elapsed).HasValue);
        if ((!_hoverTracker.IsPointerOver && !canKeepToolbarOpen) ||
            _sidebarWindowHandle == IntPtr.Zero ||
            XamlRoot is not { RasterizationScale: > 0 } root ||
            !GetCursorPos(out var screen))
        {
            return;
        }

        var origin = new ToolbarNativePoint();
        if (!ClientToScreen(_sidebarWindowHandle, ref origin))
            return;

        var pointer = new Point(
            (screen.X - (double)origin.X) / root.RasterizationScale,
            (screen.Y - (double)origin.Y) / root.RasterizationScale);

        if (_hoverTracker.IsPointerOnTrigger && !ContainsElement(_toolbarTrigger, pointer))
            _hoverTracker.ExitTrigger();
        if (canKeepToolbarOpen && IsToolbarLogicallyOpen && ContainsElement(FilesToolbarOverlay, pointer))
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

    private void ApplyToolbarVisibility(bool isExpanded)
    {
        if (FilesToolbarContainer.Visibility != Visibility.Visible &&
            _toolbarVisualPhase != SidebarBrowserToolbarVisualPhase.Closed)
        {
            StopToolbarAnimation();
            ResetToolbarVisuals();
            _toolbarVisualPhase = SidebarBrowserToolbarVisualPhase.Closed;
        }

        var visible = !_closed && _active && isExpanded;
        var hideImmediately = _closed || !_active;
        var previousPhase = _toolbarVisualPhase;
        var needsAnimationCheck = !hideImmediately &&
                                  !(previousPhase == SidebarBrowserToolbarVisualPhase.Open && visible) &&
                                  !(previousPhase == SidebarBrowserToolbarVisualPhase.Closed && !visible);
        var animationsEnabled = needsAnimationCheck && AreSystemAnimationsEnabled();

        switch (SidebarFilesToolbarState.ResolveTransitionAction(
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
                if (!visible && previousPhase == SidebarBrowserToolbarVisualPhase.Closed &&
                    FilesToolbarContainer.Visibility == Visibility.Visible)
                {
                    HideToolbarImmediate();
                }
                break;
        }
    }

    private bool AreSystemAnimationsEnabled()
    {
        if (AnimationsEnabledOverride is { } overrideReader)
        {
            try { return overrideReader(); }
            catch { }
        }

        try { return _uiSettings.AnimationsEnabled; }
        catch { return false; }
    }

    private void StartToolbarEntranceAnimation(SidebarBrowserToolbarVisualPhase previousPhase)
    {
        var liveOffset = FilesToolbarTransform.Y;
        var generation = StopToolbarAnimation();

        _toolbarVisualPhase = SidebarBrowserToolbarVisualPhase.Opening;
        FilesToolbarContainer.IsHitTestVisible = true;
        FilesToolbarContainer.Visibility = Visibility.Visible;
        FilesToolbarContainer.Measure(new Windows.Foundation.Size(FilesRootGrid.ActualWidth, FilesRootGrid.ActualHeight));
        var motion = SidebarTopSlide.Resolve(FilesToolbarContainer.DesiredSize.Height, FilesRootGrid.ActualHeight,
            liveOffset, opening: true, fromClosed: previousPhase == SidebarBrowserToolbarVisualPhase.Closed);
        FilesToolbarTransform.Y = motion.From;

        StartToolbarStoryboard(
            motion,
            SidebarTopSlide.EntranceDuration,
            EasingMode.EaseOut,
            generation,
            isClosing: false);
    }

    private void StartToolbarExitAnimation()
    {
        var motion = SidebarTopSlide.Resolve(FilesToolbarContainer.ActualHeight, FilesRootGrid.ActualHeight,
            FilesToolbarTransform.Y, opening: false);
        var generation = StopToolbarAnimation();

        _toolbarVisualPhase = SidebarBrowserToolbarVisualPhase.Closing;
        FilesToolbarContainer.IsHitTestVisible = false;
        ClearClosingToolbarInputState();
        if (_closed ||
            generation != _toolbarAnimationGeneration ||
            _toolbarVisualPhase != SidebarBrowserToolbarVisualPhase.Closing)
        {
            return;
        }

        FilesToolbarTransform.Y = motion.From;

        StartToolbarStoryboard(
            motion,
            SidebarTopSlide.ExitDuration,
            EasingMode.EaseIn,
            generation,
            isClosing: true);
    }

    private void ClearClosingToolbarInputState()
    {
        _hoverTracker.ExitToolbar();
        _toolbarFocused = false;
        _flyoutOpen = false;
        PreviewOverflowFlyout.Hide();
        RootFolderCombo.IsDropDownOpen = false;
        if (XamlRoot is not null &&
            FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused &&
            IsDescendantOf(focused, FilesToolbarContainer))
        {
            MoveFocusOutOfToolbar();
        }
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
        Storyboard.SetTarget(slide, FilesToolbarTransform);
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

    private void ToolbarExitGuardTimer_Tick(DispatcherQueueTimer sender, object args)
        => UiAsyncEventGuard.RunSafe(() =>
        {
            sender.Stop();
            if (!_closed && _toolbarVisualPhase == SidebarBrowserToolbarVisualPhase.Closing)
                HideToolbarImmediate();
        }, "SidebarFilesPage.ToolbarExitGuardTimer");

    private void ShowToolbarImmediate()
    {
        ResetToolbarVisuals();
        StopToolbarAnimation();
        _toolbarVisualPhase = SidebarBrowserToolbarVisualPhase.Open;
        FilesToolbarContainer.Visibility = Visibility.Visible;
    }

    internal void HideToolbarImmediate()
    {
        FilesToolbarContainer.Visibility = Visibility.Collapsed;
        ResetToolbarVisuals();
        StopToolbarAnimation();
        _toolbarVisualPhase = SidebarBrowserToolbarVisualPhase.Closed;
    }

    private void ResetToolbarVisuals()
    {
        FilesToolbarTransform.Y = 0.0;
        FilesToolbarContainer.IsHitTestVisible = true;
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


    private void PreviewOpenButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var entry = CurrentPreviewEntry;
        if (entry is null) return;
        await OpenEntryExternallyAsync(entry, openContainingFolder: false);
    }, nameof(PreviewOpenButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Warning));

    private void PreviewRevealButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var entry = CurrentPreviewEntry;
        if (entry is null) return;
        await RevealEntryAsync(entry);
    }, nameof(PreviewRevealButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Warning));

    private void PreviewCopyPathButton_Click(object sender, RoutedEventArgs e)
    {
        var entry = CurrentPreviewEntry;
        if (entry is null || _project is null) return;
        CopyFullPath(entry);
    }

    /// <summary>
    /// Resolves one entry against the access policy and launches it. Shared by the
    /// preview toolbar and the file tree context menu so both re-validate the same
    /// way; the entry is an immutable snapshot, so nothing is cached from open time.
    /// </summary>
    private async Task OpenEntryExternallyAsync(ProjectFileEntry entry, bool openContainingFolder)
    {
        if (_shell is null) return;
        var fullPath = TryResolveFullPath(entry);
        if (fullPath is null) return;

        string? error;
        if (openContainingFolder)
        {
            var directory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(directory))
            {
                ShowStatus("找不到上级文件夹。", InfoBarSeverity.Warning);
                return;
            }

            error = await _shell.OpenFolderAsync(directory);
        }
        else if (ProjectFileAccessPolicy.IsExecutableFile(entry.Name))
        {
            await RunExecutableEntryAsync(entry);
            return;
        }
        else
        {
            error = await _shell.OpenFileAsync(fullPath, entry.Name);
        }

        if (error is not null) ShowStatus(error, InfoBarSeverity.Warning);
    }

    private async Task RevealEntryAsync(ProjectFileEntry entry)
    {
        if (_shell is null) return;
        var fullPath = TryResolveFullPath(entry);
        if (fullPath is null) return;
        var error = await _shell.RevealFileAsync(fullPath);
        if (error is not null) ShowStatus(error, InfoBarSeverity.Warning);
    }

    /// <summary>
    /// Re-validates an entry against the access policy at click time and returns its
    /// absolute path, or reports the denial and returns null.
    /// </summary>
    private string? TryResolveFullPath(ProjectFileEntry entry)
    {
        if (_project is null || ActiveRootPath is not { Length: > 0 } rootPath)
        {
            ShowStatus("请先选择一个绑定了文件夹的项目。", InfoBarSeverity.Warning);
            return null;
        }

        var resolved = ProjectFileAccessPolicy.ResolveForRead(rootPath, entry.RelativePath);
        if (resolved.Allowed) return resolved.FullPath!;
        ShowStatus(resolved.Message ?? "无法访问该文件或文件夹。", InfoBarSeverity.Warning);
        return null;
    }

    private void CopyFullPath(ProjectFileEntry entry)
    {
        // Resolve through the access policy so the copied string is the same path the
        // open/reveal commands would use, instead of an independently combined one.
        var fullPath = TryResolveFullPath(entry);
        if (fullPath is null) return;
        CopyTextToClipboard(fullPath, "已复制完整路径。", "复制路径失败：");
    }

    private void CopyRelativePath(ProjectFileEntry entry)
    {
        var relative = entry.RelativePath.Replace('/', Path.DirectorySeparatorChar);
        CopyTextToClipboard(relative, "已复制相对路径。", "复制相对路径失败：");
    }

    private void CopyTextToClipboard(string text, string successMessage, string failurePrefix)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            Clipboard.Flush();
            ShowStatus(successMessage, InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowStatus(failurePrefix + exception.Message, InfoBarSeverity.Warning);
        }
    }

    /// <summary>
    /// Re-reads one directory and rebuilds only that subtree. The root falls back to
    /// a full root reload so the paging state stays consistent with LoadMoreButton.
    /// </summary>

    private async Task ShowFileInfoAsync(ProjectFileEntry entry)
    {
        if (_project is null) return;
        var fullPath = TryResolveFullPath(entry);
        if (fullPath is null) return;

        var lines = new List<string>
        {
            "名称：" + entry.Name,
            "相对路径：" + entry.RelativePath.Replace('/', Path.DirectorySeparatorChar),
            "完整路径：" + fullPath,
            "类型：" + ProjectFileVisuals.ResolveCategoryLabel(entry)
        };

        if (entry.Length is { } length) lines.Add("大小：" + ProjectFileVisuals.FormatFileSize(length) + $"（{length:N0} 字节）");
        if (entry.LastWriteTimeUtc is { } modified)
            lines.Add("修改时间：" + modified.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture));
        lines.Add("打开方式：" + (ProjectFileAccessPolicy.IsExecutableFile(entry.Name) ? "直接双击运行" : (ProjectFileAccessPolicy.CanOpenExternally(entry.Name) ? "使用默认应用打开" : "不支持直接打开（可复制路径或在资源管理器中定位）")));
        if (!string.IsNullOrWhiteSpace(entry.Status)) lines.Add("状态：" + entry.Status);

        var dialog = new ContentDialog
        {
            Title = "文件信息",
            Content = new TextBlock
            {
                Text = string.Join(Environment.NewLine, lines),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            },
            CloseButtonText = "关闭",
            XamlRoot = XamlRoot
        };

        try
        {
            await GatewayDialog.ShowAsync(dialog);
        }
        catch (Exception exception)
        {
            ShowStatus("无法显示文件信息：" + exception.Message, InfoBarSeverity.Warning);
        }
    }

    private void PreviewCopyContentButton_Click(object sender, RoutedEventArgs e)
    {
        var preview = _lastPreview;
        var text = _textWindow?.Text ?? (preview?.Truncated == false ? preview.Text : null);
        if (text is null)
        {
            ShowStatus("没有可复制的文本内容。", InfoBarSeverity.Informational);
            return;
        }
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            Clipboard.Flush();
            ShowStatus(_textWindow is not null ? "已复制当前显示的内容。" : "已复制文件内容。", InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowStatus("复制内容失败：" + exception.Message, InfoBarSeverity.Warning);
        }
    }

    private ProjectFileEntry? CurrentPreviewEntry => _previewEntry;

    private void ShowStatus(string message, InfoBarSeverity severity)
    {
        if (_closed) return;
        StatusBar.Message = message;
        StatusBar.Severity = severity;
        StatusBar.IsOpen = true;
        FilesStatusToastSurface.Visibility = Visibility.Visible;
        if (_hasAppearanceState)
            MaterialSurface.Apply(FilesStatusToastSurface, _appearanceState, floating: true);
        _statusToastTimer.Stop();
        _statusToastTimer.Interval = severity is InfoBarSeverity.Warning or InfoBarSeverity.Error
            ? WarningToastDuration
            : InfoToastDuration;
        _statusToastTimer.Start();
    }

    private void StatusBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (!sender.IsOpen) HideStatusToast();
    }

    private void StatusToastTimer_Tick(DispatcherQueueTimer sender, object args) => UiAsyncEventGuard.RunSafe(() =>
    {
        HideStatusToast();
    }, nameof(StatusToastTimer_Tick));

    private void HideStatusToast()
    {
        _statusToastTimer.Stop();
        if (StatusBar is not null) StatusBar.IsOpen = false;
        if (FilesStatusToastSurface is not null) FilesStatusToastSurface.Visibility = Visibility.Collapsed;
    }

    internal void ShowTransientStatus(string message, InfoBarSeverity severity) => ShowStatus(message, severity);

    private CancellationToken LifetimeToken => _lifetime?.Token ?? CancellationToken.None;

    private bool IsCurrent(int generation) =>
        _active && _session.ProjectGeneration == generation && !LifetimeToken.IsCancellationRequested;

    private string ResolveSelectedTargetDirectory(ProjectFileNode? row) =>
        row is null
            ? string.Empty
            : row.Entry.Kind == ProjectFileEntryKind.Directory
                ? row.Entry.RelativePath
                : ProjectFileOperations.GetParentRelativePath(row.Entry.RelativePath);

    private bool CanPasteIntoCurrentRoot() =>
        _clipboard is { } clip &&
        ActiveRootPath is { Length: > 0 } rootPath &&
        string.Equals(clip.RootPath, rootPath, StringComparison.OrdinalIgnoreCase);

    private void SetInternalClipboard(ProjectFileEntry entry, bool isCut)
    {
        if (ActiveRootPath is not { Length: > 0 } rootPath) return;
        _clipboard = new InternalClipboardItem(rootPath, entry.RelativePath, entry.Kind, isCut);
        SyncCutIndicators();
        ShowStatus(isCut ? $"已剪切 “{entry.Name}”，在目标文件夹按 Ctrl+V 移动。" : $"已复制 “{entry.Name}”，在目标文件夹按 Ctrl+V 粘贴。",
            InfoBarSeverity.Informational);
    }

    private void SyncCutIndicators()
    {
        var cutPath = _clipboard is { IsCut: true } clip &&
                      ActiveRootPath is { Length: > 0 } rootPath &&
                      string.Equals(clip.RootPath, rootPath, StringComparison.OrdinalIgnoreCase)
            ? ProjectFileAccessPolicy.NormalizeRelativePath(clip.RelativePath)
            : null;
        foreach (var row in _rows)
            row.SetCut(cutPath is not null &&
                       string.Equals(ProjectFileAccessPolicy.NormalizeRelativePath(row.Entry.RelativePath), cutPath,
                           StringComparison.OrdinalIgnoreCase));
    }

    private async Task CreateEntryInteractiveAsync(string parentRelativeDirectory, bool isDirectory)
    {
        if (_mutating || _project is null || ActiveRootPath is not { Length: > 0 } rootPath) return;
        var parentLabel = parentRelativeDirectory.Length == 0 ? "项目根目录" : parentRelativeDirectory;
        var name = await PromptNameDialogAsync(
            title: isDirectory ? "新建文件夹" : "新建文件",
            label: $"在 {parentLabel} 中输入{(isDirectory ? "文件夹" : "文件")}名称",
            initialValue: string.Empty,
            isDirectory: isDirectory,
            parentRelativeDirectory: parentRelativeDirectory,
            rootPath: rootPath,
            originalName: null);
        if (name is null) return;

        await RunMutationAsync(
            () => Task.Run(() => isDirectory
                ? ProjectFileOperations.CreateDirectory(rootPath, parentRelativeDirectory, name)
                : ProjectFileOperations.CreateFile(rootPath, parentRelativeDirectory, name)),
            onSuccess: async result =>
            {
                await RefreshAfterMutationAsync([parentRelativeDirectory], result.TargetRelativePath);
                if (result.Message is not null) ShowStatus(result.Message, InfoBarSeverity.Success);
            });
    }

    private async Task RenameEntryInteractiveAsync(ProjectFileEntry entry)
    {
        if (_mutating || _project is null || ActiveRootPath is not { Length: > 0 } rootPath) return;
        if (entry.Kind is not (ProjectFileEntryKind.File or ProjectFileEntryKind.Directory)) return;

        var isDirectory = entry.Kind == ProjectFileEntryKind.Directory;
        var parentDir = ProjectFileOperations.GetParentRelativePath(entry.RelativePath);
        var newName = await PromptNameDialogAsync(
            title: isDirectory ? "重命名文件夹" : "重命名文件",
            label: "输入新名称",
            initialValue: entry.Name,
            isDirectory: isDirectory,
            parentRelativeDirectory: parentDir,
            rootPath: rootPath,
            originalName: entry.Name);
        if (newName is null || string.Equals(newName, entry.Name, StringComparison.Ordinal)) return;

        var oldRelative = entry.RelativePath;
        await RunMutationAsync(
            () => Task.Run(() => ProjectFileOperations.Rename(rootPath, oldRelative, newName)),
            onSuccess: async result =>
            {
                if (_clipboard is { } clip &&
                    string.Equals(clip.RootPath, rootPath, StringComparison.OrdinalIgnoreCase) &&
                    ProjectFileOperations.IsSameOrDescendant(oldRelative, clip.RelativePath))
                {
                    _clipboard = null;
                }
                if (_previewVisible && _previewEntry is { } previewEntry &&
                    ProjectFileOperations.IsSameOrDescendant(oldRelative, previewEntry.RelativePath))
                {
                    await NavigateToPrimaryPageAsync();
                }

                await RefreshAfterMutationAsync([parentDir], result.TargetRelativePath);
                if (result.Message is not null) ShowStatus(result.Message, InfoBarSeverity.Success);
            });
    }

    private async Task DuplicateEntryAsync(ProjectFileEntry entry)
    {
        if (_mutating || _project is null || ActiveRootPath is not { Length: > 0 } rootPath) return;
        if (entry.Kind is not (ProjectFileEntryKind.File or ProjectFileEntryKind.Directory)) return;

        var parentDir = ProjectFileOperations.GetParentRelativePath(entry.RelativePath);
        await RunMutationAsync(
            () => Task.Run(() => ProjectFileOperations.Copy(
                rootPath, entry.RelativePath, parentDir,
                allowAutoRename: true, forceDuplicateSuffix: true, LifetimeToken)),
            onSuccess: async result =>
            {
                await RefreshAfterMutationAsync([parentDir], result.TargetRelativePath);
                if (result.Message is not null) ShowStatus(result.Message, InfoBarSeverity.Success);
            });
    }

    private async Task PasteIntoDirectoryAsync(string targetDirectory)
    {
        if (_mutating || _project is null || ActiveRootPath is not { Length: > 0 } rootPath) return;
        if (!CanPasteIntoCurrentRoot() || _clipboard is not { } clip)
        {
            ShowStatus("剪贴板中没有待粘贴的项目。", InfoBarSeverity.Informational);
            return;
        }

        var sourceRelative = clip.RelativePath;
        var sourceParent = ProjectFileOperations.GetParentRelativePath(sourceRelative);
        if (clip.IsCut)
        {
            await RunMutationAsync(
                () => Task.Run(() => ProjectFileOperations.Move(rootPath, sourceRelative, targetDirectory)),
                onSuccess: async result =>
                {
                    _clipboard = null;
                    if (_previewVisible && _previewEntry is { } previewEntry &&
                        ProjectFileOperations.IsSameOrDescendant(sourceRelative, previewEntry.RelativePath))
                    {
                        await NavigateToPrimaryPageAsync();
                    }
                    await RefreshAfterMutationAsync([sourceParent, targetDirectory], result.TargetRelativePath);
                    if (result.Message is not null) ShowStatus(result.Message, InfoBarSeverity.Success);
                });
        }
        else
        {
            await RunMutationAsync(
                () => Task.Run(() => ProjectFileOperations.Copy(
                    rootPath, sourceRelative, targetDirectory,
                    allowAutoRename: true, forceDuplicateSuffix: false, LifetimeToken)),
                onSuccess: async result =>
                {
                    await RefreshAfterMutationAsync([targetDirectory], result.TargetRelativePath);
                    if (result.Message is not null) ShowStatus(result.Message, InfoBarSeverity.Success);
                });
        }
    }

    private async Task DeleteEntryInteractiveAsync(ProjectFileEntry entry)
    {
        if (_mutating || _project is null || ActiveRootPath is not { Length: > 0 } rootPath || _shell is null) return;
        if (entry.Kind is not (ProjectFileEntryKind.File or ProjectFileEntryKind.Directory)) return;

        var choice = await PromptDeleteConfirmationAsync(entry);
        if (!choice.Confirmed) return;

        var parentDir = ProjectFileOperations.GetParentRelativePath(entry.RelativePath);
        await RunMutationAsync(
            () => Task.Run(() => ProjectFileOperations.Delete(rootPath, entry.RelativePath, choice.Permanent, _shell)),
            onSuccess: async result =>
            {
                if (_clipboard is { } clip &&
                    string.Equals(clip.RootPath, rootPath, StringComparison.OrdinalIgnoreCase) &&
                    ProjectFileOperations.IsSameOrDescendant(entry.RelativePath, clip.RelativePath))
                {
                    _clipboard = null;
                }
                if (_previewVisible && _previewEntry is { } previewEntry &&
                    ProjectFileOperations.IsSameOrDescendant(entry.RelativePath, previewEntry.RelativePath))
                {
                    await NavigateToPrimaryPageAsync();
                }
                await RefreshAfterMutationAsync([parentDir], selectRelativePath: null);
                if (result.Message is not null) ShowStatus(result.Message, InfoBarSeverity.Success);
            });
    }

    private async Task RunMutationAsync(
        Func<Task<ProjectFileOperationResult>> operation,
        Func<ProjectFileOperationResult, Task> onSuccess)
    {
        if (_mutating) return;
        _mutating = true;
        try
        {
            var result = await operation();
            if (!result.Succeeded)
            {
                ShowStatus(result.Message ?? "操作失败。", InfoBarSeverity.Warning);
                return;
            }
            await onSuccess(result);
        }
        finally
        {
            _mutating = false;
            SyncCutIndicators();
        }
    }

    private async Task RefreshRootPreservingExpansionAsync(string? selectRelativePath = null, bool expandTargetParents = false, bool quiet = false)
    {
        if (_project is null || ActiveRootPath is not { Length: > 0 } rootPath || _source is null) return;
        var expandedPaths = new HashSet<string>(
            _rows.Where(r => r.Entry.Kind == ProjectFileEntryKind.Directory && r.IsExpanded)
                .Select(r => ProjectFileAccessPolicy.NormalizeRelativePath(r.Entry.RelativePath)),
            StringComparer.OrdinalIgnoreCase);
        if (expandTargetParents && !string.IsNullOrEmpty(selectRelativePath))
        {
            var ancestor = ProjectFileOperations.GetParentRelativePath(selectRelativePath);
            while (ancestor.Length > 0)
            {
                expandedPaths.Add(ancestor);
                ancestor = ProjectFileOperations.GetParentRelativePath(ancestor);
            }
        }

        var selectedPath = selectRelativePath ?? (FileTree.SelectedItem as ProjectFileNode)?.Entry.RelativePath;
        var savedOffset = CaptureScrollOffset();
        var revision = ++_treeRevision;
        _loadingRoot = true;
        if (_rows.Count == 0) SetTreeLoading(true);
        var token = EnsureLifetime();

        try
        {
            var built = new List<ProjectFileNode>();
            var warnings = new List<string>();
            var rootSnapshot = await _source.ReadDirectoryAsync(rootPath, string.Empty, token);
            if (revision != _treeRevision || token.IsCancellationRequested) return;

            _session.BeginProject(rootPath);
            _projectInitialized = true;
            _session.StoreSnapshot(string.Empty, rootSnapshot);
            if (rootSnapshot.Warning is not null) warnings.Add(rootSnapshot.Warning);

            await AppendSnapshotEntriesAsync(rootPath, rootSnapshot.Entries, 0, expandedPaths, built, warnings, token);
            if (revision != _treeRevision || token.IsCancellationRequested) return;

            var didReset = _rows.ReconcileInPlace(built);
            UpdateEmptyState(rootSnapshot);
            SyncCutIndicators();

            if (!string.IsNullOrEmpty(selectedPath))
            {
                var target = _rows.FirstOrDefault(r =>
                    string.Equals(r.Entry.RelativePath, selectedPath, StringComparison.OrdinalIgnoreCase));
                if (target is not null)
                {
                    if (!ReferenceEquals(FileTree.SelectedItem, target))
                        FileTree.SelectedItem = target;
                    if (!string.IsNullOrEmpty(selectRelativePath))
                        FileTree.ScrollIntoView(target);
                    else if (didReset)
                        RestoreScrollOffset(savedOffset);
                }
                else if (didReset)
                {
                    RestoreScrollOffset(savedOffset);
                }
            }
            else if (didReset)
            {
                RestoreScrollOffset(savedOffset);
            }

            if (warnings.Count > 0 && !quiet)
                ShowStatus(warnings[0], InfoBarSeverity.Warning);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or PathTooLongException or ArgumentException)
        {
            if (revision == _treeRevision && !token.IsCancellationRequested && !quiet)
                ShowStatus("刷新文件列表失败：" + ex.Message, InfoBarSeverity.Warning);
        }
        finally
        {
            if (revision == _treeRevision)
            {
                _loadingRoot = false;
                SetTreeLoading(false);
            }
        }
    }

    private async Task AppendSnapshotEntriesAsync(
        string rootPath,
        IReadOnlyList<ProjectFileEntry> entries,
        int depth,
        HashSet<string> expandedPaths,
        List<ProjectFileNode> target,
        List<string> warnings,
        CancellationToken token)
    {
        if (_source is null) return;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            var node = new ProjectFileNode(entry, depth);
            target.Add(node);
            if (entry.Kind != ProjectFileEntryKind.Directory) continue;

            var normalized = ProjectFileAccessPolicy.NormalizeRelativePath(entry.RelativePath);
            if (!expandedPaths.Contains(normalized)) continue;

            var childSnapshot = await _source.ReadDirectoryAsync(rootPath, normalized, token);
            _session.StoreSnapshot(normalized, childSnapshot);
            if (childSnapshot.Warning is not null)
            {
                warnings.Add(childSnapshot.Warning);
                continue;
            }

            node.SetExpanded(true);
            await AppendSnapshotEntriesAsync(rootPath, childSnapshot.Entries, depth + 1, expandedPaths, target, warnings, token);
        }
    }

    private async Task RefreshAfterMutationAsync(IEnumerable<string> affectedDirectories, string? selectRelativePath)
    {
        if (_project is null || ActiveRootPath is not { Length: > 0 }) return;
        var normalized = affectedDirectories
            .Select(ProjectFileAccessPolicy.NormalizeRelativePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (normalized.Contains(string.Empty, StringComparer.Ordinal))
        {
            await RefreshRootPreservingExpansionAsync(selectRelativePath, expandTargetParents: !string.IsNullOrEmpty(selectRelativePath));
            return;
        }

        var savedOffset = CaptureScrollOffset();
        foreach (var dir in normalized)
        {
            _session.InvalidateSubtree(dir);
            var dirNode = _rows.FirstOrDefault(r =>
                r.Entry.Kind == ProjectFileEntryKind.Directory &&
                string.Equals(r.Entry.RelativePath, dir, StringComparison.OrdinalIgnoreCase));
            if (dirNode is null || !dirNode.IsExpanded) continue;

            var nestedExpanded = CaptureExpandedDescendants(dirNode);
            await RefreshDirectorySubtreeInPlaceAsync(dirNode, nestedExpanded);
        }

        if (!string.IsNullOrEmpty(selectRelativePath))
        {
            var parentDir = ProjectFileOperations.GetParentRelativePath(selectRelativePath);
            if (parentDir.Length > 0)
            {
                var parentNode = _rows.FirstOrDefault(r =>
                    r.Entry.Kind == ProjectFileEntryKind.Directory &&
                    string.Equals(r.Entry.RelativePath, parentDir, StringComparison.OrdinalIgnoreCase));
                if (parentNode is not null && !parentNode.IsExpanded)
                    await SetExpandedAsync(parentNode, true);
            }

            var targetNode = _rows.FirstOrDefault(r =>
                string.Equals(r.Entry.RelativePath, selectRelativePath, StringComparison.OrdinalIgnoreCase));
            if (targetNode is not null)
                FocusRow(targetNode);
        }
        else if (savedOffset > 0 && _rows.Count == 0)
        {
            RestoreScrollOffset(savedOffset);
        }

        SyncCutIndicators();
    }

    private async Task RefreshDirectorySubtreeInPlaceAsync(ProjectFileNode dirNode, string[] nestedExpanded)
    {
        if (_source is null || ActiveRootPath is not { Length: > 0 } rootPath) return;
        var revision = _treeRevision;
        var token = EnsureLifetime();
        var expandedSet = new HashSet<string>(
            nestedExpanded.Select(ProjectFileAccessPolicy.NormalizeRelativePath),
            StringComparer.OrdinalIgnoreCase);
        var path = ProjectFileAccessPolicy.NormalizeRelativePath(dirNode.Entry.RelativePath);
        try
        {
            var snapshot = await _source.ReadDirectoryAsync(rootPath, path, token);
            if (revision != _treeRevision || token.IsCancellationRequested || !_rows.Contains(dirNode)) return;
            _session.StoreSnapshot(path, snapshot);
            var built = new List<ProjectFileNode>();
            var warnings = new List<string>();
            await AppendSnapshotEntriesAsync(rootPath, snapshot.Entries, dirNode.Depth + 1, expandedSet, built, warnings, token);
            if (revision != _treeRevision || token.IsCancellationRequested || !_rows.Contains(dirNode)) return;
            ReplaceChildren(dirNode, built, expanded: true);
            if (warnings.Count > 0) ShowStatus(warnings[0], InfoBarSeverity.Warning);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private string[] CaptureExpandedDescendants(ProjectFileNode directoryNode)
    {
        var start = _rows.IndexOf(directoryNode) + 1;
        var list = new List<string>();
        for (var i = start; i < _rows.Count && _rows[i].Depth > directoryNode.Depth; i++)
        {
            if (_rows[i].Entry.Kind == ProjectFileEntryKind.Directory && _rows[i].IsExpanded)
                list.Add(_rows[i].Entry.RelativePath);
        }
        return list.ToArray();
    }

    private async Task<string?> PromptNameDialogAsync(
        string title,
        string label,
        string initialValue,
        bool isDirectory,
        string parentRelativeDirectory,
        string rootPath,
        string? originalName)
    {
        var input = new TextBox
        {
            Text = initialValue,
            PlaceholderText = isDirectory ? "例如：docs" : "例如：notes.md"
        };
        var errorText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Application.Current.Resources["SystemFillColorCriticalBrush"] as Brush,
            Visibility = Visibility.Collapsed
        };
        var content = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                input,
                errorText
            }
        };

        var dialog = new ContentDialog
        {
            Title = title,
            Content = content,
            PrimaryButtonText = originalName is null ? "创建" : "重命名",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        void Validate()
        {
            var candidate = input.Text;
            var check = ProjectFileOperations.ValidateEntryName(candidate);
            if (!check.IsValid)
            {
                errorText.Text = check.ErrorMessage;
                errorText.Visibility = Visibility.Visible;
                dialog.IsPrimaryButtonEnabled = false;
                return;
            }

            var isSameIgnoreCase = originalName is not null &&
                string.Equals(originalName, candidate, StringComparison.OrdinalIgnoreCase);
            if (!isSameIgnoreCase)
            {
                var rel = ProjectFileOperations.CombineRelativePath(parentRelativeDirectory, candidate);
                var resolved = ProjectFileAccessPolicy.ResolveProbe(rootPath, rel, followReparsePoints: false);
                if (resolved.Allowed && ProjectFileOperations.AnyEntryExists(resolved.FullPath!))
                {
                    errorText.Text = $"已存在同名文件或文件夹：“{candidate}”。";
                    errorText.Visibility = Visibility.Visible;
                    dialog.IsPrimaryButtonEnabled = false;
                    return;
                }
            }

            errorText.Visibility = Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = true;
        }

        input.TextChanged += (_, _) => Validate();
        dialog.Opened += (_, _) =>
        {
            Validate();
            input.Focus(FocusState.Programmatic);
            if (initialValue.Length > 0)
            {
                var (start, length) = ProjectFileOperations.GetRenameSelectionRange(initialValue, isDirectory);
                input.Select(start, length);
            }
        };
        input.KeyDown += (_, args) =>
        {
            if (args.Key == VirtualKey.Enter && dialog.IsPrimaryButtonEnabled)
            {
                args.Handled = true;
                dialog.Hide();
                input.Tag = "submitted";
            }
        };

        var result = await GatewayDialog.ShowAsync(dialog);
        var submitted = result == ContentDialogResult.Primary || Equals(input.Tag, "submitted");
        if (!submitted) return null;
        return ProjectFileOperations.ValidateEntryName(input.Text).IsValid ? input.Text : null;
    }

    private async Task<(bool Confirmed, bool Permanent)> PromptDeleteConfirmationAsync(ProjectFileEntry entry)
    {
        var isDirectory = entry.Kind == ProjectFileEntryKind.Directory;
        var permanentCheck = new CheckBox
        {
            Content = "彻底删除（不经过回收站，无法恢复）",
            IsChecked = false
        };
        var body = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new TextBlock
                {
                    Text = isDirectory
                        ? $"确定要删除文件夹 “{entry.Name}” 及其中的所有内容吗？"
                        : $"确定要删除文件 “{entry.Name}” 吗？",
                    TextWrapping = TextWrapping.Wrap
                },
                permanentCheck
            }
        };

        var dialog = new ContentDialog
        {
            Title = isDirectory ? "删除文件夹" : "删除文件",
            Content = body,
            PrimaryButtonText = "移至回收站",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        permanentCheck.Checked += (_, _) => dialog.PrimaryButtonText = "彻底删除";
        permanentCheck.Unchecked += (_, _) => dialog.PrimaryButtonText = "移至回收站";

        var result = await GatewayDialog.ShowAsync(dialog);
        return (result == ContentDialogResult.Primary, permanentCheck.IsChecked == true);
    }

    private async Task<ProjectFileConflictPolicy?> PromptImportConflictPolicyAsync(int conflictCount)
    {
        var dialog = new ContentDialog
        {
            Title = "存在同名项",
            Content = new TextBlock
            {
                Text = $"目标文件夹中已有 {conflictCount} 个同名文件或文件夹，请选择处理方式。",
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = "保留两者",
            SecondaryButtonText = "跳过同名项",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        var result = await GatewayDialog.ShowAsync(dialog);
        return result switch
        {
            ContentDialogResult.Primary => ProjectFileConflictPolicy.KeepBoth,
            ContentDialogResult.Secondary => ProjectFileConflictPolicy.Skip,
            _ => null
        };
    }

    private void FileTree_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        if (_project is null || ActiveRootPath is not { Length: > 0 } rootPath ||
            e.Items.FirstOrDefault() is not ProjectFileNode node ||
            node.Entry.Kind is not (ProjectFileEntryKind.File or ProjectFileEntryKind.Directory))
        {
            e.Cancel = true;
            return;
        }

        var resolved = ProjectFileAccessPolicy.ResolveForRead(rootPath, node.Entry.RelativePath);
        if (!resolved.Allowed || resolved.FullPath is not { Length: > 0 } fullPath)
        {
            e.Cancel = true;
            ShowStatus(resolved.Message ?? "无法拖动此项。", InfoBarSeverity.Warning);
            return;
        }

        _activeInternalDrag = new InternalFileDrag(rootPath, node.Entry.RelativePath, node.Entry.Kind);
        e.Data.RequestedOperation = DataPackageOperation.Move | DataPackageOperation.Copy;
        e.Data.SetDataProvider(StandardDataFormats.StorageItems, request =>
            ProvideDraggedStorageItems(request, fullPath, node.Entry.Kind));
    }

    private static async void ProvideDraggedStorageItems(
        DataProviderRequest request,
        string fullPath,
        ProjectFileEntryKind kind)
    {
        var deferral = request.GetDeferral();
        try
        {
            Windows.Storage.IStorageItem item = kind == ProjectFileEntryKind.Directory
                ? await Windows.Storage.StorageFolder.GetFolderFromPathAsync(fullPath)
                : await Windows.Storage.StorageFile.GetFileFromPathAsync(fullPath);
            request.SetData(new[] { item });
        }
        catch
        {
            // Leave drag payload without external storage items if Windows rejects the path.
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void FileTree_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        _activeInternalDrag = null;
        ClearDropHighlight();
    }

    private void FileTree_DragOver(object sender, DragEventArgs e) => HandleDragOver(e, fromRootHost: false);

    private void TreeHost_DragOver(object sender, DragEventArgs e) => HandleDragOver(e, fromRootHost: true);

    private void HandleDragOver(DragEventArgs e, bool fromRootHost)
    {
        if (_project is null || ActiveRootPath is not { Length: > 0 } rootPath)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            ClearDropHighlight();
            return;
        }

        var hovered = fromRootHost ? null : ResolveHoveredRow(e);
        var targetDir = ProjectFileOperations.ResolveDropTargetDirectory(
            hovered?.Entry.RelativePath, hovered?.Entry.Kind);
        var targetLabel = targetDir.Length == 0 ? "项目根目录" : Path.GetFileName(targetDir);

        if (_activeInternalDrag is { } drag &&
            string.Equals(drag.RootPath, rootPath, StringComparison.OrdinalIgnoreCase))
        {
            var copyMode = (e.Modifiers & DragDropModifiers.Control) != 0;
            var allowed = copyMode
                ? ProjectFileOperations.CanCopy(drag.RelativePath, targetDir)
                : ProjectFileOperations.CanMove(drag.RelativePath, targetDir);
            if (!allowed)
            {
                e.AcceptedOperation = DataPackageOperation.None;
                ClearDropHighlight();
                e.Handled = true;
                return;
            }

            e.AcceptedOperation = copyMode ? DataPackageOperation.Copy : DataPackageOperation.Move;
            e.DragUIOverride.Caption = copyMode ? $"复制到 {targetLabel}" : $"移动到 {targetLabel}";
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsContentVisible = true;
            ShowDropHighlight(hovered, targetDir);
            e.Handled = true;
            return;
        }

        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = $"导入到 {targetLabel}";
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsContentVisible = true;
            ShowDropHighlight(hovered, targetDir);
            e.Handled = true;
            return;
        }

        e.AcceptedOperation = DataPackageOperation.None;
        ClearDropHighlight();
    }

    private void FileTree_DragLeave(object sender, DragEventArgs e) => ClearDropHighlight();

    private void TreeHost_DragLeave(object sender, DragEventArgs e) => ClearDropHighlight();

    private void FileTree_Drop(object sender, DragEventArgs e) =>
        _ = UiAsyncEventGuard.RunSafeAsync(() => HandleDropAsync(e, fromRootHost: false),
            nameof(FileTree_Drop), _ => ShowStatus("拖放操作未能完成，请重试。", InfoBarSeverity.Warning));

    private void TreeHost_Drop(object sender, DragEventArgs e) =>
        _ = UiAsyncEventGuard.RunSafeAsync(() => HandleDropAsync(e, fromRootHost: true),
            nameof(TreeHost_Drop), _ => ShowStatus("拖放操作未能完成，请重试。", InfoBarSeverity.Warning));

    private async Task HandleDropAsync(DragEventArgs e, bool fromRootHost)
    {
        if (e.Handled) return;
        ClearDropHighlight();
        if (_mutating || _project is null || ActiveRootPath is not { Length: > 0 } rootPath) return;

        var hovered = fromRootHost ? null : ResolveHoveredRow(e);
        var targetDir = ProjectFileOperations.ResolveDropTargetDirectory(
            hovered?.Entry.RelativePath, hovered?.Entry.Kind);

        if (_activeInternalDrag is { } drag &&
            string.Equals(drag.RootPath, rootPath, StringComparison.OrdinalIgnoreCase))
        {
            e.Handled = true;
            _activeInternalDrag = null;
            var copyMode = (e.Modifiers & DragDropModifiers.Control) != 0;
            var sourceParent = ProjectFileOperations.GetParentRelativePath(drag.RelativePath);
            if (copyMode)
            {
                if (!ProjectFileOperations.CanCopy(drag.RelativePath, targetDir)) return;
                await RunMutationAsync(
                    () => Task.Run(() => ProjectFileOperations.Copy(
                        rootPath, drag.RelativePath, targetDir,
                        allowAutoRename: true, forceDuplicateSuffix: false, LifetimeToken)),
                    onSuccess: async result =>
                    {
                        await RefreshAfterMutationAsync([targetDir], result.TargetRelativePath);
                        if (result.Message is not null) ShowStatus(result.Message, InfoBarSeverity.Success);
                    });
            }
            else
            {
                if (!ProjectFileOperations.CanMove(drag.RelativePath, targetDir)) return;
                await RunMutationAsync(
                    () => Task.Run(() => ProjectFileOperations.Move(rootPath, drag.RelativePath, targetDir)),
                    onSuccess: async result =>
                    {
                        if (_clipboard is { } clip &&
                            string.Equals(clip.RootPath, rootPath, StringComparison.OrdinalIgnoreCase) &&
                            ProjectFileOperations.IsSameOrDescendant(drag.RelativePath, clip.RelativePath))
                        {
                            _clipboard = null;
                        }
                        if (_previewVisible && _previewEntry is { } previewEntry &&
                            ProjectFileOperations.IsSameOrDescendant(drag.RelativePath, previewEntry.RelativePath))
                        {
                            await NavigateToPrimaryPageAsync();
                        }
                        await RefreshAfterMutationAsync([sourceParent, targetDir], result.TargetRelativePath);
                        if (result.Message is not null) ShowStatus(result.Message, InfoBarSeverity.Success);
                    });
            }
            return;
        }

        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.Handled = true;
        var items = await e.DataView.GetStorageItemsAsync();
        var paths = items.Select(i => i.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
        if (paths.Length == 0) return;

        var conflictCount = CountImportConflicts(rootPath, paths, targetDir);
        var conflictPolicy = ProjectFileConflictPolicy.Skip;
        if (conflictCount > 0)
        {
            var chosen = await PromptImportConflictPolicyAsync(conflictCount);
            if (chosen is null) return;
            conflictPolicy = chosen.Value;
        }

        _mutating = true;
        try
        {
            var batch = await Task.Run(() =>
                ProjectFileOperations.ImportExternalItems(rootPath, paths, targetDir, conflictPolicy, LifetimeToken));
            await RefreshAfterMutationAsync([targetDir], batch.CreatedRelativePaths.FirstOrDefault());

            if (batch.Errors.Count > 0)
            {
                ShowStatus($"已导入 {batch.SucceededCount} 项，失败 {batch.Errors.Count} 项：{batch.Errors[0]}",
                    InfoBarSeverity.Warning);
            }
            else if (batch.SkippedLinksCount > 0)
            {
                ShowStatus($"已导入 {batch.SucceededCount} 项，跳过 {batch.SkippedCount} 项（含 {batch.SkippedLinksCount} 个链接）。",
                    InfoBarSeverity.Informational);
            }
            else if (batch.SkippedCount > 0)
            {
                ShowStatus($"已导入 {batch.SucceededCount} 项，跳过 {batch.SkippedCount} 个同名项。",
                    InfoBarSeverity.Informational);
            }
            else if (batch.SucceededCount > 0)
            {
                ShowStatus($"已导入 {batch.SucceededCount} 项。", InfoBarSeverity.Success);
            }
        }
        finally
        {
            _mutating = false;
        }
    }

    private static int CountImportConflicts(string rootPath, IReadOnlyList<string> paths, string targetDir)
    {
        var dirRes = ProjectFileAccessPolicy.ResolveProbe(rootPath, targetDir, followReparsePoints: false);
        if (!dirRes.Allowed || dirRes.FullPath is not { Length: > 0 } dirFull) return 0;
        var count = 0;
        foreach (var path in paths)
        {
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (ProjectFileOperations.AnyEntryExists(Path.Combine(dirFull, name)))
                count++;
        }
        return count;
    }

    private ProjectFileNode? ResolveHoveredRow(DragEventArgs e)
    {
        var item = FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
        if (item is not null && FileTree.ItemFromContainer(item) is ProjectFileNode direct)
            return direct;

        try
        {
            var rootPoint = e.GetPosition(null);
            foreach (var element in VisualTreeHelper.FindElementsInHostCoordinates(rootPoint, FileTree))
            {
                var ancestor = FindAncestor<ListViewItem>(element);
                if (ancestor is not null && FileTree.ItemFromContainer(ancestor) is ProjectFileNode hit)
                    return hit;
            }
        }
        catch
        {
            // Fall back to project root when visual hit-testing is unavailable.
        }

        return null;
    }

    private void ShowDropHighlight(ProjectFileNode? hovered, string targetDirectory)
    {
        if (targetDirectory.Length == 0)
        {
            DropTargetHighlight.Visibility = Visibility.Collapsed;
            RootDropBorder.BorderThickness = new Thickness(2);
            return;
        }

        RootDropBorder.BorderThickness = new Thickness(0);
        var dirRow = hovered is { Entry.Kind: ProjectFileEntryKind.Directory }
            ? hovered
            : _rows.FirstOrDefault(r =>
                r.Entry.Kind == ProjectFileEntryKind.Directory &&
                string.Equals(r.Entry.RelativePath, targetDirectory, StringComparison.OrdinalIgnoreCase));
        if (dirRow is null || FileTree.ContainerFromItem(dirRow) is not FrameworkElement container)
        {
            DropTargetHighlight.Visibility = Visibility.Collapsed;
            return;
        }

        try
        {
            var bounds = container.TransformToVisual(FileTree)
                .TransformBounds(new Rect(0, 0, container.ActualWidth, container.ActualHeight));
            DropTargetHighlight.Width = Math.Max(0, bounds.Width);
            DropTargetHighlight.Height = Math.Max(0, bounds.Height);
            DropTargetHighlightTransform.X = bounds.X;
            DropTargetHighlightTransform.Y = bounds.Y;
            DropTargetHighlight.Visibility = Visibility.Visible;
        }
        catch
        {
            DropTargetHighlight.Visibility = Visibility.Collapsed;
        }
    }

    private void ClearDropHighlight()
    {
        if (DropTargetHighlight is not null)
            DropTargetHighlight.Visibility = Visibility.Collapsed;
        if (RootDropBorder is not null)
            RootDropBorder.BorderThickness = new Thickness(0);
    }
}

public sealed class ProjectFileNode : System.ComponentModel.INotifyPropertyChanged
{
    public ProjectFileNode(ProjectFileEntry entry, int depth) => (Entry, Depth) = (entry, depth);
    public ProjectFileEntry Entry { get; private set; }
    public int Depth { get; private set; }
    public bool IsExpanded { get; private set; }
    public bool IsCut { get; private set; }
    public double RowOpacity => IsCut ? 0.55 : 1.0;
    public Thickness Indent => new(Math.Min(Depth, 12) * 12, 0, 0, 0);
    public string Name => Entry.Name;
    public string Glyph => ProjectFileVisuals.ResolveGlyph(Entry);
    public string Chevron => Entry.Kind == ProjectFileEntryKind.Directory ? (IsExpanded ? "\uE70D" : "\uE76C") : string.Empty;
    public string AccessibleName => Entry.Kind == ProjectFileEntryKind.Directory
        ? $"{ProjectFileVisuals.ResolveAccessibleName(Entry)}，第 {Depth + 1} 层，{(IsExpanded ? "已展开" : "已折叠")}"
        : ProjectFileVisuals.ResolveAccessibleName(Entry);

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    internal void SetExpanded(bool expanded)
    {
        if (IsExpanded == expanded) return;
        IsExpanded = expanded;
        PropertyChanged?.Invoke(this, new(nameof(Chevron)));
        PropertyChanged?.Invoke(this, new(nameof(AccessibleName)));
    }

    internal void SetCut(bool isCut)
    {
        if (IsCut == isCut) return;
        IsCut = isCut;
        PropertyChanged?.Invoke(this, new(nameof(RowOpacity)));
    }

    internal void UpdateFrom(ProjectFileNode source)
    {
        var oldEntry = Entry;
        var oldDepth = Depth;
        var oldExpanded = IsExpanded;
        Entry = source.Entry;
        Depth = source.Depth;
        IsExpanded = source.IsExpanded;

        if (!string.Equals(oldEntry.Name, Entry.Name, StringComparison.Ordinal))
            PropertyChanged?.Invoke(this, new(nameof(Name)));
        if (oldEntry.Kind != Entry.Kind || !string.Equals(oldEntry.Name, Entry.Name, StringComparison.Ordinal))
            PropertyChanged?.Invoke(this, new(nameof(Glyph)));
        if (oldDepth != Depth)
            PropertyChanged?.Invoke(this, new(nameof(Indent)));
        if (oldExpanded != IsExpanded || oldDepth != Depth || !string.Equals(oldEntry.Status, Entry.Status, StringComparison.Ordinal))
        {
            PropertyChanged?.Invoke(this, new(nameof(Chevron)));
            PropertyChanged?.Invoke(this, new(nameof(AccessibleName)));
        }
    }
}

internal sealed class FileRows : ObservableCollection<ProjectFileNode>
{
    private const int MaxIncrementalDelta = 250;

    public void ReplaceRange(int index, int count, IEnumerable<ProjectFileNode> rows)
    {
        CheckReentrancy();
        var items = (List<ProjectFileNode>)Items;
        items.RemoveRange(index, count);
        items.InsertRange(index, rows);
        OnPropertyChanged(new(nameof(Count)));
        OnPropertyChanged(new("Item[]"));
        OnCollectionChanged(new(System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
    }

    /// <summary>
    /// Updates a slice with individual Add/Remove notifications so WinUI's
    /// ListView keeps its scroll anchor locked without resetting or jumping.
    /// Returns true only if a full Reset fallback was required.
    /// </summary>
    public bool ReplaceRangeIncremental(int index, int count, IReadOnlyList<ProjectFileNode> rows)
    {
        if (Count == 0 || (index == 0 && count == Count && rows.Count == 0) ||
            count + rows.Count > MaxIncrementalDelta)
        {
            ReplaceRange(index, count, rows);
            return true;
        }

        // Remove surplus/old slice from back to front, then insert new rows in order.
        for (var i = index + count - 1; i >= index; i--)
            RemoveAt(i);
        for (var i = 0; i < rows.Count; i++)
            Insert(index + i, rows[i]);
        return false;
    }

    /// <summary>
    /// Reconciles the current rows against a freshly built snapshot in place,
    /// reusing existing node instances whenever identity matches so containers
    /// stay anchored and never bounce on refresh.
    /// Returns true only if a full Reset fallback was required.
    /// </summary>
    public bool ReconcileInPlace(IReadOnlyList<ProjectFileNode> desired)
    {
        if (Count == 0 || desired.Count == 0)
        {
            if (Count == 0 && desired.Count == 0) return false;
            ReplaceRange(0, Count, desired);
            return true;
        }

        var desiredKeys = new HashSet<string>(
            desired.Select(BuildIdentityKey),
            StringComparer.OrdinalIgnoreCase);
        var operations = 0;

        // First remove entries that no longer exist in the desired snapshot.
        for (var i = Count - 1; i >= 0; i--)
        {
            if (!desiredKeys.Contains(BuildIdentityKey(this[i])))
            {
                if (++operations > MaxIncrementalDelta)
                {
                    ReplaceRange(0, Count, desired);
                    return true;
                }
                RemoveAt(i);
            }
        }

        // Now align order and update metadata in place.
        for (var i = 0; i < desired.Count; i++)
        {
            var next = desired[i];
            var key = BuildIdentityKey(next);
            if (i < Count && string.Equals(BuildIdentityKey(this[i]), key, StringComparison.OrdinalIgnoreCase))
            {
                this[i].UpdateFrom(next);
                continue;
            }

            if (++operations > MaxIncrementalDelta)
            {
                ReplaceRange(0, Count, desired);
                return true;
            }

            var existingIndex = -1;
            for (var j = i + 1; j < Count; j++)
            {
                if (string.Equals(BuildIdentityKey(this[j]), key, StringComparison.OrdinalIgnoreCase))
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                var reused = this[existingIndex];
                reused.UpdateFrom(next);
                Move(existingIndex, i);
            }
            else
            {
                Insert(i, next);
            }
        }

        return false;
    }

    private static string BuildIdentityKey(ProjectFileNode node) =>
        $"{(int)node.Entry.Kind}|{ProjectFileAccessPolicy.NormalizeRelativePath(node.Entry.RelativePath)}";
}
