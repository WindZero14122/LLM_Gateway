using System.Collections.ObjectModel;
using System.Diagnostics;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Server;
using LLMGateway.Server.Mcp;
using LLMGateway.Server.ProjectContext;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private readonly ObservableCollection<McpProjectRow> _mcpProjects = [];
    private readonly ObservableCollection<McpWorkspaceRow> _mcpWorkspaces = [];
    private readonly ObservableCollection<McpCredentialRow> _mcpCredentialItems = [];
    private readonly SemaphoreSlim _mcpManagementRefreshLock = new(1, 1);
    private bool _mcpManagementVisible;
    private bool _mcpRefreshPending;
    private bool _mcpNotifyRefresh;
    private DispatcherQueueTimer? _mcpRefreshTimer;
    private bool _loadingMcpProjectSelection;
    private bool _loadingMcpWorkspaceSelection;
    private bool _mcpManagementRefreshRunning;
    private bool _projectCredentialOperationRunning;
    private bool _mcpLocalConfigRunning;
    private ContentDialog? _mcpActiveContentDialog;
    private DispatcherQueueTimer? _mcpRefreshStatusTimer;
    private bool _mcpManagementResponsiveNarrow;
    private bool _mcpManagementLayoutScheduled;
    private int _mcpProjectLoadVersion;
    private int _mcpSelectionChangedLoadVersion;

    public ObservableCollection<McpLocalGroupRow> McpLocalGroups { get; } = [];
    public ObservableCollection<McpToolRow> McpProjectTools { get; } = [];
    public ObservableCollection<McpProjectRow> McpProjects => _mcpProjects;
    public ObservableCollection<McpWorkspaceRow> McpWorkspaces => _mcpWorkspaces;
    public ObservableCollection<McpCredentialRow> McpCredentialItems => _mcpCredentialItems;
    private int McpToolCount => McpLocalGroups.Sum(group => group.Tools.Count) + McpProjectTools.Count;

    private void McpManagementCard_Loaded(object sender, RoutedEventArgs e)
    {
        // The Connections section is created on demand. Register the actual card only after it loads.
        MaterialCard_Loaded(sender, e);
        UpdateMcpManagementVisibility();
    }

    private void McpManagementCard_Unloaded(object sender, RoutedEventArgs e)
    {
        MaterialCard_Unloaded(sender, e);
        HideMcpManagement();
    }

    private void UpdateMcpManagementVisibility()
    {
        var visible = _currentSectionTag == "connections" && ConnectionsMcpGroup?.Visibility == Visibility.Visible &&
            McpManagementCard?.IsLoaded == true;
        if (_mcpManagementVisible == visible) return;
        if (!visible)
        {
            HideMcpManagement();
            return;
        }

        _mcpManagementVisible = true;
        RequestMcpRefresh();
    }

    private void HideMcpManagement()
    {
        _mcpManagementVisible = _mcpRefreshPending = _mcpNotifyRefresh = false;
        _mcpRefreshTimer?.Stop();
        _mcpRefreshTimer = null;
        HideMcpStatus();
    }

    private void RequestMcpRefresh(bool notify = false)
    {
        if (!_mcpManagementVisible) return; // Re-read on the next visit.
        _mcpRefreshPending = true;
        _mcpNotifyRefresh |= notify;
        SchedulePendingMcpRefresh();
    }

    // Changes made while a read or credential dialog is active share one trailing read.
    private void SchedulePendingMcpRefresh()
    {
        if (!_mcpRefreshPending || _mcpManagementRefreshRunning || _savingMcpEnabled || _projectCredentialOperationRunning ||
            _mcpLocalConfigRunning || _mcpActiveContentDialog is not null)
            return;

        _mcpRefreshTimer?.Stop();
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(200);
        timer.IsRepeating = false;
        timer.Tick += (sender, _) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
        {
            if (!ReferenceEquals(sender, _mcpRefreshTimer)) return;
            _mcpRefreshTimer = null;
            if (_savingMcpEnabled || _projectCredentialOperationRunning || _mcpLocalConfigRunning || _mcpActiveContentDialog is not null)
                return;

            var notify = _mcpNotifyRefresh;
            _mcpRefreshPending = _mcpNotifyRefresh = false;
            await RefreshMcpManagementAsync(notify);
        }, nameof(RefreshMcpManagementAsync), ShowAsyncEventFailure);
        _mcpRefreshTimer = timer;
        timer.Start();
    }

    private async Task RefreshMcpManagementAsync(bool notify)
    {
        _mcpManagementRefreshRunning = true;
        await _mcpManagementRefreshLock.WaitAsync();
        try
        {
            if (!_mcpManagementVisible) return;
            await LoadMcpEnabledAsync();
            if (!_mcpManagementVisible) return;
            var app = (App)Application.Current;
            McpEndpointText.Text = GatewayHost.BuildMcpEndpointUrl(app.GatewayPort);
            var services = app.GetEmbeddedGatewayServices();
            var catalog = services?.GetService<McpManagementCatalog>() ?? new McpManagementCatalog();
            McpLocalGroups.Clear();
            McpLocalGroups.Add(new(McpToolGroup.Vision, "识图", catalog));
            McpLocalGroups.Add(new(McpToolGroup.Search, "网页搜索", catalog));
            McpLocalGroups.Add(new(McpToolGroup.Inspiration, "灵感库", catalog));
            McpProjectTools.Clear();
            foreach (var item in catalog.ItemsForGroup(McpToolGroup.ProjectMemory))
                McpProjectTools.Add(new McpToolRow(item));

            if (services is null)
            {
                _mcpProjects.Clear();
                ClearMcpProjectDetails();
                SetMcpManagementStatus(InfoBarSeverity.Warning, "网关未运行", "可先查看工具列表；启动网关后才能管理项目和凭据。");
                return;
            }

            await LoadMcpProjectsCoreAsync(services.GetRequiredService<ProjectMemoryManagementService>(), notify);
        }
        catch (Exception)
        {
            SetMcpManagementStatus(InfoBarSeverity.Error, "MCP 刷新失败", "无法读取工具和项目凭据，请检查网关状态后重新打开本页。");
        }
        finally
        {
            _mcpManagementRefreshLock.Release();
            _mcpManagementRefreshRunning = false;
            SchedulePendingMcpRefresh();
        }
    }

    private async Task LoadMcpProjectsCoreAsync(ProjectMemoryManagementService service, bool notify)
    {
        var (projects, _, error) = await service.ListProjectsAsync();
        if (error is not null)
        {
            SetMcpManagementStatus(InfoBarSeverity.Error, "无法读取项目列表", error.Message);
            return;
        }

        _loadingMcpProjectSelection = true;
        try
        {
            var selectedId = (McpProjectCombo.SelectedItem as McpProjectRow)?.Id;
            _mcpProjects.Clear();
            foreach (var project in projects)
                _mcpProjects.Add(new McpProjectRow(project));

            var selected = _mcpProjects.FirstOrDefault(project => project.Id == selectedId)
                ?? _mcpProjects.FirstOrDefault(static project => !project.Project.IsArchived);
            McpProjectCombo.SelectedItem = selected;
        }
        finally
        {
            _loadingMcpProjectSelection = false;
        }

        if (McpProjectCombo.SelectedItem is McpProjectRow selectedProject)
        {
            var version = Interlocked.Increment(ref _mcpProjectLoadVersion);
            await LoadMcpProjectDetailsCoreAsync(service, selectedProject.Project, version, notify);
        }
        else
        {
            ClearMcpProjectDetails();
            if (notify)
                SetMcpManagementStatus(InfoBarSeverity.Success, "MCP 已刷新", $"已加载 {McpToolCount} 个工具，暂无项目。");
        }
    }

    private void McpProjectCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var version = Interlocked.Increment(ref _mcpSelectionChangedLoadVersion);
        if (_loadingMcpProjectSelection || McpProjectCombo.SelectedItem is not McpProjectRow projectRow)
            return;

        ClearMcpProjectSelectionDetails();

        var services = ((App)Application.Current).GetEmbeddedGatewayServices();
        if (services is null)
        {
            SetMcpManagementStatus(InfoBarSeverity.Warning, "网关未运行", "请先启动网关，再读取项目工作区和凭据。");
            return;
        }

        await LoadMcpProjectDetailsIfCurrentAsync(services.GetRequiredService<ProjectMemoryManagementService>(), projectRow.Project, version);
    }, nameof(McpProjectCombo_SelectionChanged), ShowAsyncEventFailure);

    private async Task LoadMcpProjectDetailsIfCurrentAsync(ProjectMemoryManagementService service, ContextProject project, int selectionVersion)
    {
        if (selectionVersion != Volatile.Read(ref _mcpSelectionChangedLoadVersion))
            return;

        await _mcpManagementRefreshLock.WaitAsync();
        try
        {
            if (selectionVersion != Volatile.Read(ref _mcpSelectionChangedLoadVersion) ||
                _projectCredentialOperationRunning ||
                McpProjectCombo.SelectedItem is not McpProjectRow selectedProject ||
                selectedProject.Id != project.Id)
            {
                return;
            }

            var projectLoadVersion = Interlocked.Increment(ref _mcpProjectLoadVersion);
            await LoadMcpProjectDetailsCoreAsync(service, project, projectLoadVersion);
        }
        finally
        {
            _mcpManagementRefreshLock.Release();
        }
    }

    private async Task LoadMcpProjectDetailsCoreAsync(ProjectMemoryManagementService service, ContextProject project, int version, bool notify = false)
    {
        try
        {
            var selectedWorkspaceId = (McpWorkspaceCombo.SelectedItem as McpWorkspaceRow)?.Id;
            var (workspaces, workspaceError) = await service.ListWorkspacesAsync(project.Id);
            var (credentials, credentialError) = await service.ListCredentialsAsync(project.Id);
            if (version != Volatile.Read(ref _mcpProjectLoadVersion))
                return;

            if (workspaceError is not null)
            {
                _mcpWorkspaces.Clear();
                _mcpCredentialItems.Clear();
                _mcpWorkspaceLoadSelection(null);
                SetMcpManagementStatus(InfoBarSeverity.Error, "无法读取工作区", workspaceError.Message);
                return;
            }
            if (credentialError is not null)
            {
                _mcpWorkspaces.Clear();
                _mcpCredentialItems.Clear();
                _mcpWorkspaceLoadSelection(null);
                SetMcpManagementStatus(InfoBarSeverity.Error, "无法读取凭据列表", credentialError.Message);
                return;
            }

            var workspaceRows = (workspaces ?? Array.Empty<ContextWorkspace>())
                .Where(static workspace => workspace.IsActive)
                .Select(static workspace => new McpWorkspaceRow(workspace))
                .ToArray();
            var credentialRows = (credentials ?? Array.Empty<ProjectMemoryCredentialInfo>())
                .Select(static credential => new McpCredentialRow(credential))
                .ToArray();
            var selectedWorkspace = workspaceRows.FirstOrDefault(workspace => workspace.Id == selectedWorkspaceId)
                ?? workspaceRows.FirstOrDefault();

            if (version != Volatile.Read(ref _mcpProjectLoadVersion))
                return;

            _mcpWorkspaces.Clear();
            foreach (var workspace in workspaceRows)
                _mcpWorkspaces.Add(workspace);
            _mcpCredentialItems.Clear();
            foreach (var credential in credentialRows)
                _mcpCredentialItems.Add(credential);

            if (version != Volatile.Read(ref _mcpProjectLoadVersion))
                return;

            _mcpWorkspaceLoadSelection(selectedWorkspace);
            var canIssue = !project.IsArchived;
            McpCredentialNameTextBox.IsEnabled = canIssue && !_projectCredentialOperationRunning;
            McpIssueCredentialButton.IsEnabled = canIssue && !_projectCredentialOperationRunning && selectedWorkspace is not null;
            if (project.IsArchived)
                SetMcpManagementStatus(InfoBarSeverity.Warning, "项目已归档", "已归档的项目不能签发新凭据。");
            else if (selectedWorkspace is null)
                SetMcpManagementStatus(InfoBarSeverity.Informational, "没有可用工作区", "请先在项目记忆页面添加一个工作区，再生成凭据。");
            else if (notify)
                SetMcpManagementStatus(InfoBarSeverity.Success, "MCP 已刷新", $"已加载 {McpToolCount} 个工具和 {credentials?.Count ?? 0} 个项目凭据。");

            ApplyMcpManagementResponsiveLayout();
        }
        catch (Exception)
        {
            if (version == _mcpProjectLoadVersion)
                SetMcpManagementStatus(InfoBarSeverity.Error, "无法读取项目详情", "请检查网关状态后重新选择项目。");
        }
    }

    private void _mcpWorkspaceLoadSelection(McpWorkspaceRow? workspace)
    {
        _loadingMcpWorkspaceSelection = true;
        try
        {
            McpWorkspaceCombo.SelectedItem = workspace;
        }
        finally
        {
            _loadingMcpWorkspaceSelection = false;
        }
    }

    private void ClearMcpProjectDetails()
    {
        ClearMcpProjectSelectionDetails();
    }

    private async Task LoadMcpProjectDetailsWithoutLockAsync(
        ProjectMemoryManagementService service,
        ContextProject project,
        int version)
    {
        await _mcpManagementRefreshLock.WaitAsync();
        try
        {
            await LoadMcpProjectDetailsCoreAsync(service, project, version);
        }
        finally
        {
            _mcpManagementRefreshLock.Release();
        }
    }

    private void McpWorkspaceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_projectCredentialOperationRunning && !_loadingMcpWorkspaceSelection && McpProjectCombo.SelectedItem is McpProjectRow project)
            McpIssueCredentialButton.IsEnabled = !project.Project.IsArchived && McpWorkspaceCombo.SelectedItem is McpWorkspaceRow;
    }

    private void McpIssueCredentialButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_projectCredentialOperationRunning || _mcpManagementRefreshRunning || _mcpLocalConfigRunning || _mcpActiveContentDialog is not null)
            return;

        if (McpProjectCombo.SelectedItem is not McpProjectRow projectRow ||
            McpWorkspaceCombo.SelectedItem is not McpWorkspaceRow workspaceRow ||
            workspaceRow.Workspace.ProjectId != projectRow.Id || !workspaceRow.Workspace.IsActive)
        {
            SetMcpManagementStatus(InfoBarSeverity.Warning, "请先选择项目和工作区", "签发项目凭据前，请先选择一个项目和工作区。");
            return;
        }
        var project = projectRow.Project;
        var workspace = workspaceRow.Workspace;

        var name = McpCredentialNameTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            SetMcpManagementStatus(InfoBarSeverity.Warning, "请填写凭据名称", "请为该客户端或工作区命名，方便以后识别和撤销。");
            McpCredentialNameTextBox.Focus(FocusState.Programmatic);
            return;
        }

        var services = ((App)Application.Current).GetEmbeddedGatewayServices();
        if (services is null)
        {
            SetMcpManagementStatus(InfoBarSeverity.Warning, "网关未运行", "请先启动网关，再签发项目凭据。");
            return;
        }

        SetProjectCredentialOperationBusy(true);
        try
        {
            var (issued, error) = await services.GetRequiredService<ProjectMemoryManagementService>()
                .IssueCredentialAsync(project.Id, name);
            if (error is not null || issued is null)
            {
                SetMcpManagementStatus(InfoBarSeverity.Error, "无法签发凭据", error?.Message ?? "请重试。");
                return;
            }

            McpCredentialNameTextBox.Text = string.Empty;
            await ShowIssuedProjectCredentialAsync(issued, workspace.Id);
            var version = Interlocked.Increment(ref _mcpProjectLoadVersion);
            await LoadMcpProjectDetailsWithoutLockAsync(services.GetRequiredService<ProjectMemoryManagementService>(), project, version);
        }
        catch (Exception exception)
        {
            SetMcpManagementStatus(InfoBarSeverity.Error, "无法签发凭据", exception.Message);
        }
        finally
        {
            SetProjectCredentialOperationBusy(false);
        }
    }, nameof(McpIssueCredentialButton_Click), ShowAsyncEventFailure);

    private async Task ShowIssuedProjectCredentialAsync(ProjectMemoryCredentialIssue issue, string workspaceId)
    {
        var format = CreateMcpConnectionFormatComboBox("McpIssuedCredentialFormatComboBox");
        var configurationText = GenerateMcpConnectionText(
            McpCredentialKind.ProjectCredential,
            issue.RawKey,
            workspaceId,
            GetSelectedMcpConnectionFormat(format),
            McpToolGroup.ProjectMemory);
        var configurationPreview = CreateSecretTextBlock(configurationText);
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new InfoBar
        {
            IsOpen = true,
            IsClosable = false,
            Severity = InfoBarSeverity.Warning,
            Title = "密钥仅显示这一次",
            Message = "关闭窗口后将无法再次查看，请立即复制密钥或配置。"
        });
        content.Children.Add(new TextBlock { Text = "项目凭据", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        content.Children.Add(CreateSecretTextBlock(issue.RawKey));
        content.Children.Add(new TextBlock { Text = "MCP 客户端配置", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        content.Children.Add(format);
        content.Children.Add(configurationPreview);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"已签发项目凭据：{issue.Credential.Name}",
            PrimaryButtonText = "复制完整配置",
            SecondaryButtonText = "复制密钥",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
            Content = new ScrollViewer { MaxHeight = 520, Content = content }
        };

        format.SelectionChanged += (_, _) =>
        {
            configurationText = GenerateMcpConnectionText(
                McpCredentialKind.ProjectCredential,
                issue.RawKey,
                workspaceId,
                GetSelectedMcpConnectionFormat(format),
                McpToolGroup.ProjectMemory);
            configurationPreview.Text = configurationText;
        };

        var result = await ShowMcpContentDialogAsync(dialog);
        if (result == ContentDialogResult.Primary)
            CopyTextToClipboard(configurationText);
        else if (result == ContentDialogResult.Secondary)
            CopyTextToClipboard(issue.RawKey);

        SetMcpManagementStatus(InfoBarSeverity.Success, "凭据已签发", "密钥仅显示这一次；若需再次导出配置，请重新签发凭据。");
    }

    private void McpCredentialRevokeButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_projectCredentialOperationRunning || _mcpManagementRefreshRunning)
            return;

        if ((sender as FrameworkElement)?.Tag is not McpCredentialRow row ||
            McpProjectCombo.SelectedItem is not McpProjectRow projectRow)
        {
            return;
        }
        var project = projectRow.Project;

        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "撤销项目凭据？",
            Content = $"撤销后，“{row.Name}”将立即失效且无法恢复。",
            PrimaryButtonText = "撤销凭据",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await ShowMcpContentDialogAsync(confirm) != ContentDialogResult.Primary)
            return;

        var services = ((App)Application.Current).GetEmbeddedGatewayServices();
        if (services is null)
        {
            SetMcpManagementStatus(InfoBarSeverity.Warning, "网关未运行", "请先启动网关，再撤销项目凭据。");
            return;
        }

        SetProjectCredentialOperationBusy(true);
        try
        {
            var (revoked, error) = await services.GetRequiredService<ProjectMemoryManagementService>()
                .RevokeCredentialAsync(project.Id, row.Id);
            if (error is not null || !revoked)
            {
                SetMcpManagementStatus(InfoBarSeverity.Error, "无法撤销凭据", error?.Message ?? "请重试。");
                return;
            }

            SetMcpManagementStatus(InfoBarSeverity.Success, "凭据已撤销", $"“{row.Name}”已失效。");
            var version = Interlocked.Increment(ref _mcpProjectLoadVersion);
            await LoadMcpProjectDetailsWithoutLockAsync(services.GetRequiredService<ProjectMemoryManagementService>(), project, version);
        }
        catch (Exception exception)
        {
            SetMcpManagementStatus(InfoBarSeverity.Error, "无法撤销凭据", exception.Message);
        }
        finally
        {
            SetProjectCredentialOperationBusy(false);
        }
    }, nameof(McpCredentialRevokeButton_Click), ShowAsyncEventFailure);

    private void McpLocalConfigButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_projectCredentialOperationRunning || _mcpLocalConfigRunning || _mcpActiveContentDialog is not null ||
            sender is not Button { Tag: McpLocalGroupRow group })
            return;

        _mcpLocalConfigRunning = true;
        try
        {
            var rawKey = await PickLocalApiKeyAsync();
            if (!string.IsNullOrWhiteSpace(rawKey))
                await ShowLocalMcpConfigAsync(group, rawKey);
        }
        catch (Exception exception)
        {
            SetMcpManagementStatus(InfoBarSeverity.Error, "无法生成配置", exception.Message);
        }
        finally
        {
            _mcpLocalConfigRunning = false;
            SchedulePendingMcpRefresh();
        }
    }, nameof(McpLocalConfigButton_Click), ShowAsyncEventFailure);

    private async Task ShowLocalMcpConfigAsync(McpLocalGroupRow group, string rawKey)
    {
        var format = CreateMcpConnectionFormatComboBox("McpConnectionFormatComboBox");
        var configurationText = GenerateMcpConnectionText(
            McpCredentialKind.LocalApiKey,
            rawKey,
            null,
            GetSelectedMcpConnectionFormat(format),
            group.Group);
        var maskedConfigurationText = MaskSecretText(configurationText, rawKey);
        var preview = CreateSecretTextBlock(maskedConfigurationText);
        var reveal = new CheckBox { Content = "显示密钥", IsChecked = false };
        AutomationProperties.SetAutomationId(reveal, "McpConfigRevealKeyCheckBox");
        AutomationProperties.SetName(reveal, "显示配置中的密钥");
        reveal.Checked += (_, _) => preview.Text = configurationText;
        reveal.Unchecked += (_, _) => preview.Text = maskedConfigurationText;

        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock { Text = "默认遮罩密钥；该 Local API Key 可访问支持它的全部网关工具。", TextWrapping = TextWrapping.Wrap });
        content.Children.Add(format);
        content.Children.Add(reveal);
        content.Children.Add(new ScrollViewer { MaxHeight = 420, Content = preview });
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"MCP 导入配置：{group.DisplayName}",
            PrimaryButtonText = "复制完整配置",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
            Content = content
        };

        format.SelectionChanged += (_, _) =>
        {
            configurationText = GenerateMcpConnectionText(
                McpCredentialKind.LocalApiKey,
                rawKey,
                null,
                GetSelectedMcpConnectionFormat(format),
                group.Group);
            maskedConfigurationText = MaskSecretText(configurationText, rawKey);
            preview.Text = reveal.IsChecked == true ? configurationText : maskedConfigurationText;
        };

        if (await ShowMcpContentDialogAsync(dialog) == ContentDialogResult.Primary)
        {
            CopyTextToClipboard(configurationText);
            SetMcpManagementStatus(InfoBarSeverity.Success, "已复制配置", "已将完整 MCP 配置（含密钥）复制到剪贴板。");
        }
    }

    private void McpToolSettingsButton_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: McpToolRow row } button)
            return;

        var item = row.Item;
        AutomationProperties.SetAutomationId(button, "McpToolSettingsButton_" + item.ToolName);
        AutomationProperties.SetName(button, GetMcpSettingsButtonName(item.SettingsDestination));
        button.Content = GetMcpSettingsButtonName(item.SettingsDestination);
        button.Visibility = item.SettingsDestination == McpSettingsDestination.None
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void McpCredentialActionButton_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not McpCredentialRow row)
            return;

        AutomationProperties.SetAutomationId(button, "McpCredentialRevokeButton_" + row.Id);
        AutomationProperties.SetName(button, $"撤销凭据 {row.Name}");
    }

    private void McpToolSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_projectCredentialOperationRunning && sender is Button { Tag: McpToolRow row })
            NavigateToMcpSettings(row.Item.SettingsDestination);
    }

    private void NavigateToMcpSettings(McpSettingsDestination destination)
    {
        switch (destination)
        {
            case McpSettingsDestination.VisionModels:
                NavigateAndFocus(NavItemRacePools, VisionModelCombo);
                break;
            case McpSettingsDestination.SearchProxy:
                NavigateAndFocus(NavItemSearch, SearchProxySwitch);
                break;
            case McpSettingsDestination.ProjectMemory:
                NavigateAndFocus(NavItemSettings, ProjectMemoryEmbeddingModelCombo);
                break;
            case McpSettingsDestination.McpGeneral:
                SelectConnectionsSubview(ConnectionsNavigationState.McpTab);
                NavigateAndFocus(NavItemConnections, McpEnabledSwitch);
                break;
            case McpSettingsDestination.InspirationSidebar:
                OpenExternalSidebar();
                break;
        }
    }

    private void NavigateAndFocus(NavigationViewItem navigationItem, FrameworkElement target)
    {
        RootNavView.SelectedItem = navigationItem;
        DispatcherQueue.TryEnqueue(() => DispatcherQueue.TryEnqueue(() =>
        {
            target.StartBringIntoView();
            target.Focus(FocusState.Programmatic);
        }));
    }

    private void McpProjectMemoryManageButton_Click(object sender, RoutedEventArgs e)
    {
        RootNavView.SelectedItem = NavItemProjectMemory;
    }

    private McpManagementCatalog ResolveMcpCatalog()
    {
        var services = ((App)Application.Current).GetEmbeddedGatewayServices();
        return services?.GetService<McpManagementCatalog>() ?? new McpManagementCatalog();
    }

    private string GenerateMcpConnectionText(
        McpCredentialKind credentialKind,
        string bearerKey,
        string? workspaceId,
        McpConnectionFormat format,
        McpToolGroup group) =>
        ResolveMcpCatalog().GenerateConnectionText(
            ((App)Application.Current).GatewayPort,
            credentialKind,
            bearerKey,
            workspaceId,
            format,
            group);

    private static McpConnectionFormat GetSelectedMcpConnectionFormat(ComboBox format)
    {
        if (format.SelectedItem is ComboBoxItem { Tag: McpConnectionFormat selected })
        {
            return selected;
        }

        return McpConnectionFormat.ClaudeJson;
    }

    private static ComboBox CreateMcpConnectionFormatComboBox(string automationId)
    {
        var combo = new ComboBox
        {
            Header = "客户端格式",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = 0
        };
        combo.Items.Add(new ComboBoxItem { Content = "Claude JSON", Tag = McpConnectionFormat.ClaudeJson });
        combo.Items.Add(new ComboBoxItem { Content = "Codex JSON", Tag = McpConnectionFormat.CodexJson });
        combo.Items.Add(new ComboBoxItem { Content = "Codex TOML", Tag = McpConnectionFormat.CodexToml });
        AutomationProperties.SetAutomationId(combo, automationId);
        AutomationProperties.SetName(combo, "选择客户端的 MCP 配置格式");
        return combo;
    }

    public static string GetMcpToolDisplayAutomationId(string toolName) => "McpToolDisplay_" + toolName;
    public static string GetMcpToolNameAutomationId(string toolName) => "McpToolName_" + toolName;
    public static string GetMcpToolDescriptionAutomationId(string toolName) => "McpToolDescription_" + toolName;
    public static string GetMcpToolParametersAutomationId(string toolName) => "McpToolParameters_" + toolName;
    public static string GetMcpWorkspacePathAutomationId(string id) => "McpWorkspacePath_" + id;
    public static string GetMcpWorkspaceMachineAutomationId(string id) => "McpWorkspaceMachine_" + id;

    private static string GetMcpSettingsButtonName(McpSettingsDestination destination) => destination switch
    {
        McpSettingsDestination.VisionModels => "识图设置",
        McpSettingsDestination.SearchProxy => "搜索设置",
        McpSettingsDestination.InspirationSidebar => "打开灵感项目",
        McpSettingsDestination.ProjectMemory => "记忆模型设置",
        McpSettingsDestination.McpGeneral => "MCP设置",
        _ => "设置"
    };

    private static string MaskSecret(string value)
    {
        if (value.Length <= 10)
            return new string('*', value.Length);
        return value[..6] + new string('*', Math.Min(16, value.Length - 10)) + value[^4..];
    }

    private static string MaskSecretText(string value, string secret) =>
        string.IsNullOrEmpty(secret)
            ? value
            : value.Replace(secret, MaskSecret(secret), StringComparison.Ordinal);

    private static TextBlock CreateSecretTextBlock(string value) => new()
    {
        Text = value,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true,
        FontFamily = new FontFamily("Consolas"),
        FontSize = 12
    };

    private static void CopyTextToClipboard(string value)
    {
        var package = new DataPackage();
        package.SetText(value);
        Clipboard.SetContent(package);
        Clipboard.Flush();
    }

    private void SetProjectCredentialOperationBusy(bool isBusy)
    {
        _projectCredentialOperationRunning = isBusy;
        if (!isBusy) SchedulePendingMcpRefresh();
        McpProjectCombo.IsEnabled = !isBusy;
        McpWorkspaceCombo.IsEnabled = !isBusy;
        McpCredentialNameTextBox.IsEnabled = !isBusy && McpProjectCombo.SelectedItem is McpProjectRow project && !project.Project.IsArchived;
        McpIssueCredentialButton.IsEnabled = !isBusy &&
            McpProjectCombo.SelectedItem is McpProjectRow selectedProject && !selectedProject.Project.IsArchived &&
            McpWorkspaceCombo.SelectedItem is McpWorkspaceRow selectedWorkspace && selectedWorkspace.Workspace.IsActive;
        McpToolCatalogItemsControl.IsEnabled = !isBusy;
        McpToolCatalogItemsControl.Opacity = isBusy ? 0.72 : 1.0;
    }

    private async Task<ContentDialogResult> ShowMcpContentDialogAsync(ContentDialog dialog)
    {
        if (_mcpActiveContentDialog is not null)
            throw new InvalidOperationException("Another MCP dialog is already open. Finish it before starting this action.");

        _mcpActiveContentDialog = dialog;
        try
        {
            return await GatewayDialog.ShowAsync(dialog);
        }
        finally
        {
            if (ReferenceEquals(_mcpActiveContentDialog, dialog))
                _mcpActiveContentDialog = null;
            SchedulePendingMcpRefresh();
        }
    }

    private void ClearMcpProjectSelectionDetails()
    {
        _mcpProjectLoadVersion++;
        _mcpWorkspaces.Clear();
        _mcpCredentialItems.Clear();
        _loadingMcpWorkspaceSelection = true;
        McpWorkspaceCombo.SelectedItem = null;
        _loadingMcpWorkspaceSelection = false;
        McpCredentialNameTextBox.Text = string.Empty;
        McpCredentialNameTextBox.IsEnabled = false;
        McpIssueCredentialButton.IsEnabled = false;
    }

    private void McpManagementCard_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_mcpManagementLayoutScheduled)
            return;

        _mcpManagementLayoutScheduled = DispatcherQueue.TryEnqueue(() =>
        {
            _mcpManagementLayoutScheduled = false;
            UpdateMcpManagementResponsiveLayout(McpManagementCard.ActualWidth);
        });
    }

    private void UpdateMcpManagementResponsiveLayout(double width)
    {
        if (width <= 0)
            return;

        var narrow = width < CompactLayoutThreshold;
        if (_mcpManagementResponsiveNarrow == narrow)
            return;

        ApplyMcpManagementResponsiveLayout(narrow);
    }

    private void ApplyMcpManagementResponsiveLayout() =>
        ApplyMcpManagementResponsiveLayout(_mcpManagementResponsiveNarrow);

    private void ApplyMcpManagementResponsiveLayout(bool narrow)
    {
        var previous = _mcpManagementResponsiveNarrow;

        try
        {
            _mcpManagementResponsiveNarrow = narrow;
            McpProjectSelectionGrid.ColumnSpacing = narrow ? 0 : 10;
            McpProjectSelectionGrid.RowSpacing = narrow ? 10 : 0;
            McpProjectSelectionGrid.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            Grid.SetRow(McpWorkspaceCombo, narrow ? 1 : 0);
            Grid.SetColumn(McpWorkspaceCombo, narrow ? 0 : 1);

            McpCredentialInputGrid.ColumnSpacing = narrow ? 0 : 10;
            McpCredentialInputGrid.RowSpacing = narrow ? 10 : 0;
            Grid.SetRow(McpIssueCredentialButton, narrow ? 1 : 0);
            Grid.SetColumn(McpIssueCredentialButton, narrow ? 0 : 1);
            McpIssueCredentialButton.HorizontalAlignment = narrow ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;

            McpProjectContextHeaderGrid.ColumnSpacing = narrow ? 0 : 12;
            McpProjectContextHeaderGrid.RowSpacing = narrow ? 10 : 0;
            Grid.SetRow(McpProjectMemoryManageButton, narrow ? 1 : 0);
            Grid.SetColumn(McpProjectMemoryManageButton, narrow ? 0 : 1);
            McpProjectMemoryManageButton.HorizontalAlignment = narrow ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
            McpProjectMemoryManageButton.Margin = narrow ? new Thickness(0) : new Thickness(0, 0, 0, 0);
            McpProjectMemoryManageButton.VerticalAlignment = VerticalAlignment.Center;
        }
        catch (Exception exception)
        {
            _mcpManagementResponsiveNarrow = previous;
            Debug.WriteLine($"MCP management responsive layout adjustment failed: {exception.Message}");
        }
    }

    private void SetMcpManagementStatus(InfoBarSeverity severity, string title, string message)
    {
        if (!_mcpManagementVisible) return;
        _mcpRefreshStatusTimer?.Stop();
        McpManagementInfoBar.Severity = severity;
        McpManagementInfoBar.Title = title;
        McpManagementInfoBar.Message = message;
        McpStatusToastSurface.Visibility = Visibility.Visible;
        McpManagementInfoBar.IsOpen = true;

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(severity == InfoBarSeverity.Success ? 3 : 8);
        timer.IsRepeating = false;
        timer.Tick += (sender, _) => UiAsyncEventGuard.RunSafe(() =>
        {
            if (ReferenceEquals(_mcpRefreshStatusTimer, sender)) HideMcpStatus();
        }, "MainPage.McpManagement.RefreshStatusTimer", ShowAsyncEventFailure);
        _mcpRefreshStatusTimer = timer;
        timer.Start();
    }

    private void McpManagementInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (!sender.IsOpen) HideMcpStatus();
    }

    private void HideMcpStatus()
    {
        _mcpRefreshStatusTimer?.Stop();
        _mcpRefreshStatusTimer = null;
        McpStatusToastSurface.Visibility = Visibility.Collapsed;
        if (McpManagementInfoBar.IsOpen) McpManagementInfoBar.IsOpen = false;
    }
}

public sealed class McpLocalGroupRow
{
    internal McpLocalGroupRow(McpToolGroup group, string displayName, McpManagementCatalog catalog)
    {
        Group = group;
        DisplayName = displayName;
        ConfigButtonAutomationId = "McpConfigButton_" + group;
        ConfigButtonName = $"导入{displayName} MCP 配置";
        Tools = catalog.ItemsForGroup(group).Select(item => new McpToolRow(item)).ToArray();
    }

    internal McpToolGroup Group { get; }
    public string DisplayName { get; }
    public string ConfigButtonAutomationId { get; }
    public string ConfigButtonName { get; }
    public IReadOnlyList<McpToolRow> Tools { get; }
}

public sealed class McpToolRow
{
    public McpToolRow(McpToolCatalogItem item)
    {
        Item = item;
        ToolName = item.ToolName;
        DisplayName = item.DisplayName;
        Description = item.Description;
        ParameterSummary = item.ParameterSummary;
        SettingsDestination = item.SettingsDestination;
    }

    internal McpToolCatalogItem Item { get; }
    public string ToolName { get; }
    public string DisplayName { get; }
    public string Description { get; }
    public string ParameterSummary { get; }
    public McpSettingsDestination SettingsDestination { get; }
}

public sealed class McpProjectRow
{
    public McpProjectRow(ContextProject project)
    {
        Project = project;
        Id = project.Id;
        Name = project.Name;
    }

    internal ContextProject Project { get; }
    public string Id { get; }
    public string Name { get; }
}

public sealed class McpWorkspaceRow
{
    public McpWorkspaceRow(ContextWorkspace workspace)
    {
        Workspace = workspace;
        Id = workspace.Id;
        RootPath = workspace.RootPath;
        MachineId = workspace.MachineId;
    }

    internal ContextWorkspace Workspace { get; }
    public string Id { get; }
    public string RootPath { get; }
    public string MachineId { get; }
}

public sealed class McpCredentialRow
{
    public McpCredentialRow(ProjectMemoryCredentialInfo credential)
    {
        Id = credential.Id;
        Name = credential.Name;
        NameAutomationId = "McpCredentialName_" + credential.Id;
        StatusAutomationId = "McpCredentialStatus_" + credential.Id;
        ScopesAutomationId = "McpCredentialScopes_" + credential.Id;
        CanRevoke = credential.IsActive && !credential.IsRevoked;
        ScopesText = credential.Scopes.Count == 0
            ? "未指定权限"
            : "权限：" + string.Join("、", credential.Scopes);
        StatusText = (credential.IsRevoked
            ? $"已撤销 · 创建于 {credential.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}"
            : credential.IsExpired
                ? $"已过期 · 创建于 {credential.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}"
                : credential.IsActive
                    ? $"使用中 · 创建于 {credential.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}"
                    : $"已停用 · 创建于 {credential.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}")
            + " · 密钥无法再次查看，如需导出请重新签发";
    }

    public string Id { get; }
    public string Name { get; }
    public string NameAutomationId { get; }
    public string StatusAutomationId { get; }
    public string ScopesAutomationId { get; }
    public bool CanRevoke { get; }
    public string ScopesText { get; }
    public string StatusText { get; }
}
