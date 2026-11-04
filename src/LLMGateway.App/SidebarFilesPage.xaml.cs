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
    private const int PageSize = 200;
    private const int MaxNodes = 2_000;

    private readonly SidebarFilesSession _session = new();
    private readonly Dictionary<string, TreeViewNode> _directoryNodes = new(StringComparer.Ordinal);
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
    private int _previewGeneration;
    private ProjectFilePreview? _lastPreview;

    public SidebarFilesPage()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateActivation();
        Unloaded += (_, _) => StopLifetime();
        FileTree.RootNodes.Clear();
    }

    public SidebarPageLevel PageLevel => _previewVisible ? SidebarPageLevel.Secondary : SidebarPageLevel.Primary;

    public event Action<SidebarPageLevel>? PageLevelChanged;

    public Task NavigateToPrimaryPageAsync()
    {
        _previewCancellation?.Cancel();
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
        var previousFolder = _project?.FolderPath;
        _project = project;
        _ = NavigateToPrimaryPageAsync();
        if (project is null)
        {
            _projectInitialized = false;
            _session.Clear();
            ProjectNameText.Text = "未绑定项目";
            ProjectPathText.Text = "选择一个项目后浏览文件";
            RefreshButton.IsEnabled = false;
            OpenRootButton.IsEnabled = false;
            FileTree.RootNodes.Clear();
            _directoryNodes.Clear();
            ShowEmptyState("选择一个项目后即可浏览该项目目录中的文件。", showButton: true);
            return;
        }

        var sameProject = _projectInitialized &&
            string.Equals(previousFolder, project.FolderPath, StringComparison.OrdinalIgnoreCase);
        _projectInitialized = true;
        ProjectNameText.Text = project.Name;
        ProjectPathText.Text = project.FolderPath;
        ToolTipService.SetToolTip(ProjectPathText, project.FolderPath);
        RefreshButton.IsEnabled = true;
        OpenRootButton.IsEnabled = true;
        if (sameProject) return;
        _session.BeginProject(project.FolderPath);
        FileTree.RootNodes.Clear();
        _directoryNodes.Clear();
        if (_active) _ = ReloadRootAsync();
    }

    internal void SetActive(bool active)
    {
        var wasActive = _active;
        _active = active;
        UpdateActivation();
        if (!wasActive && active && _project is not null && _projectInitialized && FileTree.RootNodes.Count > 0)
            _ = SafeRefreshVisibleDirectoriesAsync();
    }

    private async Task SafeRefreshVisibleDirectoriesAsync()
    {
        try
        {
            await RefreshVisibleDirectoriesAsync();
        }
        catch (OperationCanceledException)
        {
            // Tab deactivation cancels refreshes without surfacing an error.
        }
        catch (ObjectDisposedException)
        {
            // Shutdown may race with an activation refresh.
        }
    }

    /// <summary>Reloads the root and every expanded directory after the tab becomes active again.</summary>
    private async Task RefreshVisibleDirectoriesAsync()
    {
        if (_project is null || _source is null || !_active) return;
        await ReloadRootAsync();
        // Rebuild from the shallowest directory first so nested expanded nodes exist
        // in the visual tree before their own children are restored.
        var expanded = _session.ExpandedDirectories
            .OrderBy(path => path.Count(c => c == '/'))
            .ThenBy(path => path, StringComparer.Ordinal)
            .ToArray();
        foreach (var relativeDirectory in expanded)
        {
            if (!_active) return;
            var snapshot = await ReReadDirectoryAsync(relativeDirectory);
            if (snapshot is null || !_directoryNodes.TryGetValue(relativeDirectory, out var treeNode)) continue;
            var displayed = _session.GetDisplayedCount(relativeDirectory);
            var limit = Math.Min(snapshot.Entries.Count, Math.Max(displayed, Math.Min(PageSize, snapshot.Entries.Count)));
            limit = Math.Min(limit, Math.Max(0, MaxNodes - _session.TotalNodes));
            var released = treeNode.Children
                .Select(child => child.Content as ProjectFileNode)
                .Count(child => child is not null && !child.IsLoadMore);
            treeNode.Children.Clear();
            _session.UpdateNodeCount(-released);
            foreach (var entry in snapshot.Entries.Take(limit))
                treeNode.Children.Add(CreateTreeNode(entry));
            _session.SetDisplayedCount(relativeDirectory, limit);
            _session.UpdateNodeCount(limit);
            if (snapshot.Entries.Count > limit)
                treeNode.Children.Add(CreateLoadMoreNode(relativeDirectory, snapshot.Entries.Count - limit));
            treeNode.HasUnrealizedChildren = false;
        }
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
        if (_active && IsLoaded && Visibility == Visibility.Visible && _project is not null)
        {
            if (_lifetime is null || _lifetime.IsCancellationRequested)
                _lifetime = new CancellationTokenSource();
            if (FileTree.RootNodes.Count == 0) _ = ReloadRootAsync();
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

    private async Task ReloadRootAsync()
    {
        if (_project is null || _source is null) return;
        var generation = _session.ProjectGeneration;
        try
        {
            var snapshot = await _source.ReadDirectoryAsync(_project.FolderPath, string.Empty, LifetimeToken);
            if (!IsCurrent(generation)) return;
            _session.StoreSnapshot(string.Empty, snapshot);
            BuildRootNodes(snapshot);
        }
        catch (OperationCanceledException)
        {
            // The tab or window was deactivated while the root was loading.
        }
        catch (ObjectDisposedException)
        {
            // Shutdown raced with an in-flight root enumeration.
        }
    }

    private void BuildRootNodes(ProjectDirectorySnapshot snapshot)
    {
        FileTree.RootNodes.Clear();
        _directoryNodes.Clear();
        _session.ResetDisplayState();
        AppendNodes(FileTree.RootNodes, snapshot, string.Empty);
        UpdateEmptyState(snapshot);
    }

    private void AppendNodes(IList<TreeViewNode> target, ProjectDirectorySnapshot snapshot, string parentRelativePath)
    {
        var displayed = _session.GetDisplayedCount(parentRelativePath);
        var limit = Math.Min(snapshot.Entries.Count, Math.Max(displayed, Math.Min(PageSize, snapshot.Entries.Count)));
        if (parentRelativePath.Length == 0)
            limit = Math.Min(limit, Math.Max(0, MaxNodes - _session.TotalNodes));
        foreach (var entry in snapshot.Entries.Take(limit))
        {
            target.Add(CreateTreeNode(entry));
        }
        _session.SetDisplayedCount(parentRelativePath, limit);
        if (parentRelativePath.Length == 0)
            _session.UpdateNodeCount(limit);
        LoadMoreButton.Visibility = limit < snapshot.Entries.Count && parentRelativePath.Length == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (snapshot.Warning is not null) ShowStatus(snapshot.Warning, InfoBarSeverity.Warning);
    }

    private void UpdateEmptyState(ProjectDirectorySnapshot snapshot)
    {
        if (_project is null)
        {
            ShowEmptyState("选择一个项目后即可浏览该项目目录中的文件。", showButton: true);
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

    private async void FileTree_Expanding(TreeView sender, TreeViewExpandingEventArgs args)
    {
        if (args.Node.Content is not ProjectFileNode node || node.Entry.Kind != ProjectFileEntryKind.Directory)
            return;
        if (args.Node.Children.Count > 0)
        {
            args.Node.HasUnrealizedChildren = false;
            return;
        }

        var snapshot = await LoadDirectoryAsync(node.Entry.RelativePath);
        if (snapshot is null) return;
        var displayed = _session.GetDisplayedCount(node.Entry.RelativePath);
        var limit = Math.Min(snapshot.Entries.Count, Math.Max(displayed, Math.Min(PageSize, snapshot.Entries.Count)));
        limit = Math.Min(limit, Math.Max(0, MaxNodes - _session.TotalNodes));
        if (limit == 0)
        {
            ShowStatus("已创建的文件节点达到上限，请收起部分目录后重试。", InfoBarSeverity.Warning);
            return;
        }
        foreach (var entry in snapshot.Entries.Take(limit))
            args.Node.Children.Add(CreateTreeNode(entry));
        _session.SetDisplayedCount(node.Entry.RelativePath, limit);
        _session.UpdateNodeCount(limit);
        if (snapshot.Entries.Count > limit)
            args.Node.Children.Add(CreateLoadMoreNode(node.Entry.RelativePath, snapshot.Entries.Count - limit));
        args.Node.HasUnrealizedChildren = false;
        _session.MarkExpanded(node.Entry.RelativePath);
    }

    private void FileTree_Collapsed(TreeView sender, TreeViewCollapsedEventArgs args)
    {
        if (args.Node.Content is not ProjectFileNode node) return;
        _session.MarkCollapsed(node.Entry.RelativePath);
        var released = _session.ReleaseSubtree(node.Entry.RelativePath);
        _session.UpdateNodeCount(-released);
        args.Node.Children.Clear();
        RemoveDescendantNodeReferences(args.Node);
        if (_session.TryGetSnapshot(node.Entry.RelativePath)?.Entries.Count > 0)
            args.Node.HasUnrealizedChildren = true;
    }

    /// <summary>
    /// Right-click / menu-key entry point for the file tree. The hit test walks up
    /// from the original source because the pointer can land on the chevron, the
    /// glyph or row padding; anything that is not inside a TreeViewItem is ignored
    /// so a blank-area right click cannot throw.
    /// </summary>
    private void FileTree_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        var item = FindAncestor<TreeViewItem>(args.OriginalSource as DependencyObject);
        if (item is null) return;
        var treeNode = FileTree.NodeFromContainer(item);
        if (treeNode?.Content is not ProjectFileNode node) return;

        args.TryGetPosition(FileTree, out var position);
        var context = new ProjectFileMenuContext(
            CanExpand: !node.IsLoadMore && !treeNode.IsExpanded && node.Entry.Kind == ProjectFileEntryKind.Directory &&
                        (treeNode.HasUnrealizedChildren || treeNode.Children.Count > 0),
            CanCollapse: !node.IsLoadMore && treeNode.IsExpanded);

        // Snapshot the immutable entry, not the container: containers are recycled
        // while the menu is open, so a captured TreeViewNode could point at another row.
        var captured = node.Entry;
        var capturedNode = treeNode;
        ShowContextMenu(ProjectFileContextMenu.Build(captured, context), captured, capturedNode, position);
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
        ProjectFileEntry entry,
        TreeViewNode treeNode,
        Point position)
    {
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
                menuItem.Click += async (_, _) => await ExecuteMenuCommandAsync(command, entry, treeNode);
            menu.Items.Add(menuItem);
        }

        menu.ShowAt(FileTree, new FlyoutShowOptions { Position = position, ShowMode = FlyoutShowMode.Standard });
    }

    private async Task ExecuteMenuCommandAsync(
        ProjectFileMenuCommand command,
        ProjectFileEntry entry,
        TreeViewNode treeNode)
    {
        switch (command)
        {
            case ProjectFileMenuCommand.Expand:
                treeNode.IsExpanded = true;
                break;
            case ProjectFileMenuCommand.Collapse:
                treeNode.IsExpanded = false;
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
                await RefreshDirectoryAsync(entry.RelativePath);
                break;
            case ProjectFileMenuCommand.FileInfo:
                await ShowFileInfoAsync(entry);
                break;
            case ProjectFileMenuCommand.LoadMore:
                await LoadMoreForDirectoryAsync(entry.RelativePath);
                break;
        }
    }

    private void RemoveDescendantNodeReferences(TreeViewNode node)
    {
        foreach (var child in node.Children)
        {
            if (child.Content is ProjectFileNode childNode)
                _directoryNodes.Remove(childNode.Entry.RelativePath);
            RemoveDescendantNodeReferences(child);
        }
    }

    private async void FileTree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        var node = args.InvokedItem switch
        {
            ProjectFileNode direct => direct,
            TreeViewNode treeNode => treeNode.Content as ProjectFileNode,
            _ => null
        };
        if (node is null) return;
        if (node.IsLoadMore)
        {
            await LoadMoreForDirectoryAsync(node.Entry.RelativePath);
            return;
        }
        if (node.Entry.Kind == ProjectFileEntryKind.Link)
        {
            ShowStatus(node.Entry.Status ?? "链接或重解析点暂不支持打开。", InfoBarSeverity.Warning);
            return;
        }
        if (node.Entry.Kind == ProjectFileEntryKind.Directory) return;
        if (ProjectFileAccessPolicy.IsExecutableFile(node.Entry.Name))
        {
            if (args.InvokedItem is TreeViewNode invokedTreeNode)
            {
                FileTree.SelectedNode = invokedTreeNode;
            }
            ShowStatus($"可执行程序：{node.Entry.Name}（双击直接运行）", InfoBarSeverity.Informational);
            return;
        }
        await ShowPreviewAsync(node.Entry);
    }

    private async void FileItem_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TreeViewNode { Content: ProjectFileNode node } })
        {
            if (node.Entry.Kind == ProjectFileEntryKind.File &&
                ProjectFileAccessPolicy.IsExecutableFile(node.Entry.Name))
            {
                e.Handled = true;
                await RunExecutableEntryAsync(node.Entry);
            }
        }
    }

    private async void FileTree_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (e.Handled) return;
        var item = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject);
        if (item is null) return;
        var treeNode = FileTree.NodeFromContainer(item);
        if (treeNode?.Content is not ProjectFileNode node) return;

        if (node.Entry.Kind == ProjectFileEntryKind.File &&
            ProjectFileAccessPolicy.IsExecutableFile(node.Entry.Name))
        {
            e.Handled = true;
            await RunExecutableEntryAsync(node.Entry);
        }
    }

    private async void FileTree_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            if (FileTree.SelectedNode?.Content is ProjectFileNode node &&
                node.Entry.Kind == ProjectFileEntryKind.File &&
                ProjectFileAccessPolicy.IsExecutableFile(node.Entry.Name))
            {
                e.Handled = true;
                await RunExecutableEntryAsync(node.Entry);
            }
        }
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
        else
        {
            ShowStatus($"已启动程序：{entry.Name}", InfoBarSeverity.Success);
        }
    }

    private TreeViewNode CreateTreeNode(ProjectFileEntry entry)
    {
        var node = new TreeViewNode { Content = new ProjectFileNode(entry) };
        if (entry.Kind == ProjectFileEntryKind.Directory)
        {
            node.HasUnrealizedChildren = true;
            _directoryNodes[entry.RelativePath] = node;
        }
        return node;
    }

    private TreeViewNode CreateLoadMoreNode(string relativeDirectory, int remaining)
    {
        var entry = new ProjectFileEntry(relativeDirectory,
            $"显示更多（还有 {remaining} 项）", ProjectFileEntryKind.LoadMore, null, null, null);
        return new TreeViewNode { Content = new ProjectFileNode(entry) };
    }

    private async Task LoadMoreForDirectoryAsync(string relativeDirectory)
    {
        var snapshot = _session.TryGetSnapshot(relativeDirectory) ?? await LoadDirectoryAsync(relativeDirectory);
        if (snapshot is null || !_directoryNodes.TryGetValue(relativeDirectory, out var treeNode)) return;
        var target = Math.Min(snapshot.Entries.Count, _session.GetDisplayedCount(relativeDirectory) + PageSize);
        var existing = treeNode.Children
            .Select(child => child.Content as ProjectFileNode)
            .Where(child => child is not null && !child.IsLoadMore)
            .Count();
        var requested = target - existing;
        var allowed = Math.Min(requested, Math.Max(0, MaxNodes - _session.TotalNodes));
        if (allowed <= 0)
        {
            ShowStatus("已创建的文件节点达到上限，请收起部分目录后重试。", InfoBarSeverity.Warning);
            return;
        }
        var insertIndex = Math.Max(0, treeNode.Children.Count - 1);
        foreach (var entry in snapshot.Entries.Skip(existing).Take(allowed))
            treeNode.Children.Insert(insertIndex++, CreateTreeNode(entry));
        var updated = existing + allowed;
        _session.SetDisplayedCount(relativeDirectory, updated);
        _session.UpdateNodeCount(allowed);
        var last = treeNode.Children.LastOrDefault()?.Content as ProjectFileNode;
        if (last is { IsLoadMore: true })
        {
            treeNode.Children.RemoveAt(treeNode.Children.Count - 1);
            if (snapshot.Entries.Count > updated)
                treeNode.Children.Add(CreateLoadMoreNode(relativeDirectory, snapshot.Entries.Count - updated));
        }
        else if (snapshot.Entries.Count > updated)
        {
            treeNode.Children.Add(CreateLoadMoreNode(relativeDirectory, snapshot.Entries.Count - updated));
        }
    }

    private async Task<ProjectDirectorySnapshot?> LoadDirectoryAsync(string relativeDirectory)
    {
        if (_project is null || _source is null) return null;
        var generation = _session.ProjectGeneration;
        var cached = _session.TryGetSnapshot(relativeDirectory);
        if (cached is not null) return cached;
        try
        {
            var snapshot = await _source.ReadDirectoryAsync(_project.FolderPath, relativeDirectory, LifetimeToken);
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
        if (_project is null || _source is null) return null;
        var generation = _session.ProjectGeneration;
        try
        {
            var snapshot = await _source.ReadDirectoryAsync(_project.FolderPath, relativeDirectory, LifetimeToken);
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
        if (_project is null || _source is null) return;
        _previewCancellation?.Cancel();
        _previewCancellation?.Dispose();
        _previewCancellation = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken);
        var token = _previewCancellation.Token;
        var generation = ++_previewGeneration;
        _previewEntry = entry;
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
            var preview = await _source.ReadPreviewAsync(_project.FolderPath, entry.RelativePath, token);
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
            var bitmap = new BitmapImage();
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
                MetadataText.Text = "图片解码失败，可使用系统默认应用打开。";
                MetadataPanel.Visibility = Visibility.Visible;
                ShowStatus("图片解码失败：" + exception.Message, InfoBarSeverity.Warning);
                return;
            }
            PreviewImage.Source = bitmap;
            ImageScrollViewer.Visibility = Visibility.Visible;
            if (preview.Warning is not null) ShowStatus(preview.Warning, InfoBarSeverity.Warning);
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
            PreviewCopyContentButton.Visibility = Visibility.Visible;
        }
        else
        {
            MetadataText.Text = preview.Warning ?? "该文件暂不支持内置预览。";
            MetadataPanel.Visibility = Visibility.Visible;
        }

        if (preview.Warning is not null)
            ShowStatus(preview.Warning, preview.Kind == ProjectFilePreviewKind.Metadata
                ? InfoBarSeverity.Informational
                : InfoBarSeverity.Warning);
    }

    private void HidePreviewContent()
    {
        TextScrollViewer.Visibility = Visibility.Collapsed;
        MarkdownScrollViewer.Visibility = Visibility.Collapsed;
        ImageScrollViewer.Visibility = Visibility.Collapsed;
        MetadataPanel.Visibility = Visibility.Collapsed;
        PreviewCopyContentButton.Visibility = Visibility.Collapsed;
        PreviewImage.Source = null;
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        _session.BeginProject(_project!.FolderPath);
        _projectInitialized = true;
        _directoryNodes.Clear();
        await ReloadRootAsync();
    }

    private async void OpenRootButton_Click(object sender, RoutedEventArgs e)
    {
        if (_project is null || _shell is null) return;
        var error = await _shell.OpenFolderAsync(_project.FolderPath);
        if (error is not null) ShowStatus(error, InfoBarSeverity.Warning);
    }

    private void EmptyStateButton_Click(object sender, RoutedEventArgs e) =>
        ProjectMenuRequested?.Invoke();

    internal event Action? ProjectMenuRequested;

    private async void LoadMoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        var snapshot = _session.TryGetSnapshot(string.Empty);
        if (snapshot is null)
        {
            await ReloadRootAsync();
            return;
        }
        if (_session.TotalNodes >= MaxNodes)
        {
            ShowStatus("已创建的文件节点达到上限，请收起部分目录后重试。", InfoBarSeverity.Warning);
            return;
        }
        var next = Math.Min(snapshot.Entries.Count, _session.GetDisplayedCount(string.Empty) + PageSize);
        _session.SetDisplayedCount(string.Empty, next);
        BuildRootNodes(snapshot);
    }

    private async void PreviewOpenButton_Click(object sender, RoutedEventArgs e)
    {
        var entry = CurrentPreviewEntry;
        if (entry is null) return;
        await OpenEntryExternallyAsync(entry, openContainingFolder: false);
    }

    private async void PreviewRevealButton_Click(object sender, RoutedEventArgs e)
    {
        var entry = CurrentPreviewEntry;
        if (entry is null) return;
        await RevealEntryAsync(entry);
    }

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
                ShowStatus("无法确定该条目的上级目录。", InfoBarSeverity.Warning);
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
        if (_project is null)
        {
            ShowStatus("尚未绑定项目，无法解析路径。", InfoBarSeverity.Warning);
            return null;
        }

        var resolved = ProjectFileAccessPolicy.ResolveForRead(_project.FolderPath, entry.RelativePath);
        if (resolved.Allowed) return resolved.FullPath!;
        ShowStatus(resolved.Message ?? "该条目不可访问。", InfoBarSeverity.Warning);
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
    private async Task RefreshDirectoryAsync(string relativeDirectory)
    {
        if (_project is null || _source is null) return;
        var normalized = ProjectFileAccessPolicy.NormalizeRelativePath(relativeDirectory);
        if (normalized.Length == 0)
        {
            await ReloadRootAsync();
            return;
        }

        if (!_directoryNodes.TryGetValue(normalized, out var treeNode)) return;
        var snapshot = await ReReadDirectoryAsync(normalized);
        if (snapshot is null) return;

        var displayed = _session.GetDisplayedCount(normalized);
        var limit = Math.Min(snapshot.Entries.Count, Math.Max(displayed, Math.Min(PageSize, snapshot.Entries.Count)));
        limit = Math.Min(limit, Math.Max(0, MaxNodes - _session.TotalNodes));

        var released = treeNode.Children
            .Select(child => child.Content as ProjectFileNode)
            .Count(child => child is not null && !child.IsLoadMore);
        treeNode.Children.Clear();
        _session.UpdateNodeCount(-released);
        foreach (var child in snapshot.Entries.Take(limit))
            treeNode.Children.Add(CreateTreeNode(child));
        _session.SetDisplayedCount(normalized, limit);
        _session.UpdateNodeCount(limit);
        if (snapshot.Entries.Count > limit)
            treeNode.Children.Add(CreateLoadMoreNode(normalized, snapshot.Entries.Count - limit));
        treeNode.HasUnrealizedChildren = false;
        if (snapshot.Warning is not null) ShowStatus(snapshot.Warning, InfoBarSeverity.Warning);
    }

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
        lines.Add("运行/打开：" + (ProjectFileAccessPolicy.IsExecutableFile(entry.Name) ? "允许（支持直接双击运行）" : (ProjectFileAccessPolicy.CanOpenExternally(entry.Name) ? "允许" : "不允许（可复制路径或在资源管理器中定位）")));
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
            await dialog.ShowAsync();
        }
        catch (Exception exception)
        {
            ShowStatus("无法显示文件信息：" + exception.Message, InfoBarSeverity.Warning);
        }
    }

    private void PreviewCopyContentButton_Click(object sender, RoutedEventArgs e)
    {
        var preview = _lastPreview;
        if (preview?.Text is null)
        {
            ShowStatus("当前预览没有可复制的文本内容。", InfoBarSeverity.Informational);
            return;
        }
        try
        {
            var package = new DataPackage();
            package.SetText(preview.Text);
            Clipboard.SetContent(package);
            Clipboard.Flush();
            ShowStatus(preview.Truncated ? "已复制当前预览。" : "已复制文件内容。", InfoBarSeverity.Success);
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

public sealed class ProjectFileNode
{
    public ProjectFileNode(ProjectFileEntry entry) => Entry = entry;

    public ProjectFileEntry Entry { get; }

    public string Name => Entry.Name;

    public string Glyph => ProjectFileVisuals.ResolveGlyph(Entry);

    public string AccessibleName => ProjectFileVisuals.ResolveAccessibleName(Entry);

    public bool IsLoadMore => Entry.Kind == ProjectFileEntryKind.LoadMore;
}
