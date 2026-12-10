using Windows.System;
using LLMGateway.Core.Inspirations;
using LLMGateway.App.Markdown;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Collections.ObjectModel;
using System.Globalization;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace LLMGateway.App;

public sealed partial class SidebarFilesPage : Page, ISidebarPageNavigation
{
    private readonly SidebarFilesSession _session = new();
    private readonly SidebarFilesRootState _rootState = new();
    private readonly FileRows _rows = new();
    private readonly HashSet<ProjectFileNode> _loadingDirectories = new();
    private int _treeRevision;
    private IProjectFileSource? _source;
    private ProjectFileShellService? _shell;
    private bool _initialized;
    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _previewCancellation;
    private InspirationProject? _project;
    private ProjectFileEntry? _previewEntry;
    private bool _active;
    private bool _previewVisible;
    private bool _projectInitialized;
    private bool _updatingRootSelector;
    private int _previewGeneration;
    private ProjectFilePreview? _lastPreview;
    private ProjectTextWindow? _textWindow;
    private CancellationTokenSource? _textWindowLoad;
    private bool _syncingTextPosition;

    private string? ActiveRootPath => _rootState.SelectedRoot?.FolderPath;

    public SidebarFilesPage()
    {
        InitializeComponent();
        FileTree.ItemsSource = _rows;
        TextScrollViewer.AddHandler(PointerWheelChangedEvent,
            new PointerEventHandler(TextScrollViewer_PointerWheelChanged), true);
        Loaded += (_, _) => UpdateActivation();
        Unloaded += (_, _) => StopLifetime();
    }

    public SidebarPageLevel PageLevel => _previewVisible ? SidebarPageLevel.Secondary : SidebarPageLevel.Primary;

    public event Action<SidebarPageLevel>? PageLevelChanged;

    public Task NavigateToPrimaryPageAsync()
    {
        _previewCancellation?.Cancel();
        ResetTextWindow();
        _previewVisible = false;
        _previewEntry = null;
        _lastPreview = null;
        PreviewHost.Visibility = Visibility.Collapsed;
        TreeHost.Visibility = Visibility.Visible;
        PageLevelChanged?.Invoke(PageLevel);
        return Task.CompletedTask;
    }

    internal void Initialize(IProjectFileSource source, ProjectFileShellService shell)
    {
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
            RootFolderCombo.Visibility = _rootState.Roots.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _updatingRootSelector = false;
        }

        if (project is null)
        {
            _ = NavigateToPrimaryPageAsync();
            _projectInitialized = false;
            _loadingDirectories.Clear();
            _session.Clear();
            ProjectNameText.Text = "未绑定项目";
            ProjectPathText.Text = "选择一个项目后浏览文件";
            ToolTipService.SetToolTip(ProjectPathText, null);
            RefreshButton.IsEnabled = false;
            OpenRootButton.IsEnabled = false;
            ResetTree();
            ShowEmptyState("选择一个项目后即可浏览其中的文件。", showButton: true);
            return;
        }

        if (ActiveRootPath is not { Length: > 0 } activeRoot)
        {
            _ = NavigateToPrimaryPageAsync();
            _projectInitialized = false;
            _loadingDirectories.Clear();
            _session.Clear();
            ProjectNameText.Text = project.Name;
            ProjectPathText.Text = "未绑定本地文件夹";
            ToolTipService.SetToolTip(ProjectPathText, null);
            RefreshButton.IsEnabled = false;
            OpenRootButton.IsEnabled = false;
            ResetTree();
            ShowEmptyState("当前项目未绑定文件夹。请在主窗口“项目”页绑定文件夹。", showButton: false);
            return;
        }

        var hadInitialized = _projectInitialized;
        _projectInitialized = true;
        ProjectNameText.Text = project.Name;
        ProjectPathText.Text = activeRoot;
        ToolTipService.SetToolTip(ProjectPathText, activeRoot);
        RefreshButton.IsEnabled = true;
        OpenRootButton.IsEnabled = true;
        if (hadInitialized && !change.ShouldResetNavigation) return;
        ResetNavigationForRoot(activeRoot);
    }

    private void ResetNavigationForRoot(string rootPath)
    {
        _ = NavigateToPrimaryPageAsync();
        _loadingDirectories.Clear();
        _session.BeginProject(rootPath);
        ResetTree();
        if (_active) _ = ReloadRootAsync();
    }

    private void RootFolderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingRootSelector || RootFolderCombo.SelectedItem is not SidebarFileRootOption option)
            return;

        var change = _rootState.SelectRoot(option.FolderPath);
        if (!change.ShouldResetNavigation || change.ActiveRoot is not { } active)
            return;

        ProjectPathText.Text = active.FolderPath;
        ToolTipService.SetToolTip(ProjectPathText, active.FolderPath);
        ResetNavigationForRoot(active.FolderPath);
    }

    internal void SetActive(bool active)
    {
        _active = active;
        UpdateActivation();
    }

    internal void Shutdown()
    {
        StopLifetime();
        var preview = _previewCancellation;
        _previewCancellation = null;
        preview?.Cancel();
        preview?.Dispose();
    }

    private void UpdateActivation()
    {
        if (_active && IsLoaded && Visibility == Visibility.Visible && _project is not null && ActiveRootPath is not null)
        {
            if (_lifetime is null || _lifetime.IsCancellationRequested)
            {
                _lifetime = new CancellationTokenSource();
                if (_previewVisible && _previewEntry is { } entry &&
                    (_lastPreview is null || (_lastPreview.Truncated && _textWindow is null)))
                    _ = ShowPreviewAsync(entry);
            }
            if (_rows.Count == 0 && !_loadingRoot) _ = ReloadRootAsync();
        }
        else
        {
            StopLifetime();
        }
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

    private async Task ReloadRootAsync()
    {
        if (_project is null || ActiveRootPath is not { Length: > 0 } rootPath || _source is null || _loadingRoot) return;
        var revision = _treeRevision;
        var token = LifetimeToken;
        _loadingRoot = true;
        try
        {
            var snapshot = await _source.ReadDirectoryAsync(rootPath, string.Empty, token);
            if (revision != _treeRevision || token.IsCancellationRequested) return;
            _rows.ReplaceRange(0, _rows.Count, snapshot.Entries.Select(entry => new ProjectFileNode(entry, 0)));
            UpdateEmptyState(snapshot);
            if (snapshot.Warning is not null) ShowStatus(snapshot.Warning, InfoBarSeverity.Warning);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (revision == _treeRevision)
            {
                _loadingRoot = false;
                if (token.IsCancellationRequested && _active && !LifetimeToken.IsCancellationRequested && _lifetime is not null)
                    _ = ReloadRootAsync();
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
            ShowEmptyState(string.IsNullOrWhiteSpace(snapshot.Warning) ? "该项目目录为空。" : snapshot.Warning!, showButton: false);
            return;
        }
        EmptyStatePanel.Visibility = Visibility.Collapsed;
        FileTree.Visibility = Visibility.Visible;
    }

    private void ShowEmptyState(string text, bool showButton)
    {
        FileTree.Visibility = Visibility.Collapsed;
        EmptyStateText.Text = text;
        EmptyStateButton.Visibility = showButton ? Visibility.Visible : Visibility.Collapsed;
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
        var index = _rows.IndexOf(row) + 1;
        var end = index;
        while (end < _rows.Count && _rows[end].Depth > row.Depth) end++;
        var selected = FileTree.SelectedItem as ProjectFileNode;
        var selectionIndex = selected is null ? -1 : _rows.IndexOf(selected);
        var focused = XamlRoot is not null &&
            FindAncestor<ListViewItem>(FocusManager.GetFocusedElement(XamlRoot) as DependencyObject) is not null;
        row.SetExpanded(expanded);
        _rows.ReplaceRange(index, end - index, children);
        if (selected is not null || focused)
        {
            var target = selectionIndex >= 0 && (selectionIndex < index || selectionIndex >= end) ? selected! : row;
            FileTree.SelectedItem = target;
            if (focused)
            {
                FileTree.ScrollIntoView(target);
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(FileTree.SelectedItem, target) && FileTree.ContainerFromItem(target) is Control container)
                        container.Focus(FocusState.Keyboard);
                });
            }
        }
    }

    private void FileTree_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        var item = FindAncestor<ListViewItem>(args.OriginalSource as DependencyObject);
        if (item is null || FileTree.ItemFromContainer(item) is not ProjectFileNode row) return;
        args.TryGetPosition(FileTree, out var position);
        var directory = row.Entry.Kind == ProjectFileEntryKind.Directory;
        var context = new ProjectFileMenuContext(directory && !row.IsExpanded, directory && row.IsExpanded);
        ShowContextMenu(ProjectFileContextMenu.Build(row.Entry, context), row, position);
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
        ProjectFileNode row,
        Point position)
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
                menuItem.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(async () => {await ExecuteMenuCommandAsync(command, row, revision);
                }, "SidebarFilesPage.ContextMenuCommand", _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Warning));
            menu.Items.Add(menuItem);
        }

        menu.ShowAt(FileTree, new FlyoutShowOptions { Position = position, ShowMode = FlyoutShowMode.Standard });
    }

    private async Task ExecuteMenuCommandAsync(
        ProjectFileMenuCommand command,
        ProjectFileNode row, int revision)
    {
        if (revision != _treeRevision || !_rows.Contains(row)) return;
        var entry = row.Entry;
        switch (command)
        {
            case ProjectFileMenuCommand.Expand:
                await SetExpandedAsync(row, true);
                break;
            case ProjectFileMenuCommand.Collapse:
                await SetExpandedAsync(row, false);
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
                else await ReReadDirectoryAsync(entry.RelativePath);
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
        var container = FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
        var row = (container is null ? FileTree.SelectedItem : FileTree.ItemFromContainer(container)) as ProjectFileNode;
        if (row is null) return;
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
        PreviewNameText.Text = entry.Name;
        PreviewPathText.Text = entry.RelativePath;
        PreviewCopyContentButton.Visibility = Visibility.Collapsed;
        PreviewProgress.IsActive = true;
        PreviewProgress.Visibility = Visibility.Visible;
        HidePreviewContent();
        var isExe = ProjectFileAccessPolicy.IsExecutableFile(entry.Name);
        PreviewOpenButton.IsEnabled = isExe || ProjectFileAccessPolicy.CanOpenExternally(entry.Name);
        PreviewOpenButtonText.Text = isExe ? "运行程序" : "系统打开";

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
            PreviewCopyContentButton.Visibility = Visibility.Visible;
        }
        else if (preview.Kind == ProjectFilePreviewKind.Text && preview.Text is not null)
        {
            PreviewTextBox.Text = preview.Text;
            TextScrollViewer.Visibility = Visibility.Visible;
            TextScrollViewer.ChangeView(0, 0, null, true);
            PreviewCopyContentButton.Visibility = Visibility.Visible;
        }
        else
        {
            MetadataText.Text = preview.Warning ?? "暂不支持预览此文件。";
            MetadataPanel.Visibility = Visibility.Visible;
        }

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
        PreviewCopyContentButton.Visibility = Visibility.Collapsed;
        PreviewImage.Source = null;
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
            PreviewCopyContentButton.Visibility = Visibility.Visible;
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

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_project is null || ActiveRootPath is not { Length: > 0 } rootPath) return;
        _session.BeginProject(rootPath);
        _projectInitialized = true;
        ResetTree();
        await ReloadRootAsync();
    }, nameof(RefreshButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Warning));

    private void OpenRootButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_project is null || ActiveRootPath is not { Length: > 0 } rootPath || _shell is null) return;
        var error = await _shell.OpenFolderAsync(rootPath);
        if (error is not null) ShowStatus(error, InfoBarSeverity.Warning);
    }, nameof(OpenRootButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Warning));

    private void EmptyStateButton_Click(object sender, RoutedEventArgs e) =>
        ProjectMenuRequested?.Invoke();

    internal event Action? ProjectMenuRequested;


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
        StatusBar.Message = message;
        StatusBar.Severity = severity;
        StatusBar.IsOpen = true;
    }

    internal void ShowTransientStatus(string message, InfoBarSeverity severity) => ShowStatus(message, severity);

    private CancellationToken LifetimeToken => _lifetime?.Token ?? CancellationToken.None;

    private bool IsCurrent(int generation) =>
        _active && _session.ProjectGeneration == generation && !LifetimeToken.IsCancellationRequested;
}

public sealed class ProjectFileNode : System.ComponentModel.INotifyPropertyChanged
{
    public ProjectFileNode(ProjectFileEntry entry, int depth) => (Entry, Depth) = (entry, depth);
    public ProjectFileEntry Entry { get; }
    public int Depth { get; }
    public bool IsExpanded { get; private set; }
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
        IsExpanded = expanded;
        PropertyChanged?.Invoke(this, new(nameof(Chevron)));
        PropertyChanged?.Invoke(this, new(nameof(AccessibleName)));
    }
}

internal sealed class FileRows : ObservableCollection<ProjectFileNode>
{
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
}
