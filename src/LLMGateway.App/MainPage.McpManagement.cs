using System.Collections.ObjectModel;
using System.Diagnostics;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Server;
using LLMGateway.Server.Mcp;
using LLMGateway.Server.ProjectContext;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private readonly ObservableCollection<McpToolRow> _mcpManagementItems = [];
    private readonly ObservableCollection<McpProjectRow> _mcpProjects = [];
    private readonly ObservableCollection<McpWorkspaceRow> _mcpWorkspaces = [];
    private readonly ObservableCollection<McpCredentialRow> _mcpCredentialItems = [];
    private readonly SemaphoreSlim _mcpManagementRefreshLock = new(1, 1);
    private bool _mcpManagementLoaded;
    private bool _loadingMcpProjectSelection;
    private bool _loadingMcpWorkspaceSelection;
    private bool _mcpManagementRefreshRunning;
    private bool _projectCredentialOperationRunning;
    private ContentDialog? _mcpActiveContentDialog;
    private bool _mcpManagementResponsiveNarrow;
    private bool _mcpManagementLayoutScheduled;
    private int _mcpProjectLoadVersion;
    private int _mcpSelectionChangedLoadVersion;

    public ObservableCollection<McpToolRow> McpManagementItems => _mcpManagementItems;
    public ObservableCollection<McpProjectRow> McpProjects => _mcpProjects;
    public ObservableCollection<McpWorkspaceRow> McpWorkspaces => _mcpWorkspaces;
    public ObservableCollection<McpCredentialRow> McpCredentialItems => _mcpCredentialItems;

    private async void McpManagementCard_Loaded(object sender, RoutedEventArgs e)
    {
        if (_mcpManagementLoaded)
            return;

        _mcpManagementLoaded = true;
        await RefreshMcpManagementAsync();
    }

    private async void McpManagementRefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshMcpManagementAsync();
    }

    private async Task RefreshMcpManagementAfterGatewayStartAsync()
    {
        try
        {
            var services = ((App)Application.Current).GetEmbeddedGatewayServices();
            if (services is null)
                return;

            var projects = McpProjects;
            var credentials = McpCredentialItems;
            if (projects.Count > 0 && credentials.Count > 0)
                return;

            await RefreshMcpManagementAsync();
        }
        catch (Exception exception)
        {
            SetMcpManagementStatus(InfoBarSeverity.Error, "MCP 管理刷新失败", exception.Message);
        }
    }

    private async Task RefreshMcpManagementAsync()
    {
        Interlocked.Increment(ref _mcpSelectionChangedLoadVersion);
        await _mcpManagementRefreshLock.WaitAsync();
        _mcpManagementRefreshRunning = true;
        try
        {
            if (_projectCredentialOperationRunning)
                return;

            var app = (App)Application.Current;
            McpEndpointText.Text = GatewayHost.BuildMcpEndpointUrl(app.GatewayPort);
            McpManagementRefreshButton.IsEnabled = false;
            var services = app.GetEmbeddedGatewayServices();
            var catalog = services?.GetService<McpManagementCatalog>() ?? new McpManagementCatalog();
            _mcpManagementItems.Clear();
            foreach (var item in catalog.Items)
                _mcpManagementItems.Add(new McpToolRow(item));

            if (services is null)
            {
                _mcpProjects.Clear();
                ClearMcpProjectDetails();
                SetMcpManagementStatus(InfoBarSeverity.Warning, "网关服务未运行", "工具目录仍可查看；启动网关后才能读取项目、工作区和凭据。");
                return;
            }

            SetMcpManagementStatus(InfoBarSeverity.Informational, "正在刷新", "正在读取项目与凭据…");
            await LoadMcpProjectsCoreAsync(services.GetRequiredService<ProjectMemoryManagementService>());
        }
        catch (Exception exception)
        {
            SetMcpManagementStatus(InfoBarSeverity.Error, "刷新失败", exception.Message);
        }
        finally
        {
            _mcpManagementRefreshRunning = false;
            McpManagementRefreshButton.IsEnabled = !_projectCredentialOperationRunning;
            _mcpManagementRefreshLock.Release();
        }
    }

    private async Task LoadMcpProjectsAsync(ProjectMemoryManagementService service)
    {
        await _mcpManagementRefreshLock.WaitAsync();
        try
        {
            await LoadMcpProjectsCoreAsync(service);
        }
        finally
        {
            _mcpManagementRefreshLock.Release();
        }
    }

    private async Task LoadMcpProjectsCoreAsync(ProjectMemoryManagementService service)
    {
        var (projects, _, error) = await service.ListProjectsAsync();
        if (error is not null)
        {
            SetMcpManagementStatus(InfoBarSeverity.Error, "项目读取失败", error.Message);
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
            await LoadMcpProjectDetailsCoreAsync(service, selectedProject.Project, version);
        }
        else
        {
            ClearMcpProjectDetails();
            SetMcpManagementStatus(InfoBarSeverity.Informational, "暂无项目", $"已加载 {_mcpManagementItems.Count} 个 MCP 工具。打开项目记忆页创建或关联项目。");
        }
    }

    private async void McpProjectCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var version = Interlocked.Increment(ref _mcpSelectionChangedLoadVersion);
        if (_loadingMcpProjectSelection || McpProjectCombo.SelectedItem is not McpProjectRow projectRow)
            return;

        ClearMcpProjectSelectionDetails();

        var services = ((App)Application.Current).GetEmbeddedGatewayServices();
        if (services is null)
        {
            SetMcpManagementStatus(InfoBarSeverity.Warning, "网关服务未运行", "启动网关服务后才能读取项目工作区与凭据。");
            return;
        }

        await LoadMcpProjectDetailsIfCurrentAsync(services.GetRequiredService<ProjectMemoryManagementService>(), projectRow.Project, version);
    }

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

    private async Task LoadMcpProjectDetailsCoreAsync(ProjectMemoryManagementService service, ContextProject project, int version)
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
                SetMcpManagementStatus(InfoBarSeverity.Error, "工作区读取失败", workspaceError.Message);
                return;
            }
            if (credentialError is not null)
            {
                _mcpWorkspaces.Clear();
                _mcpCredentialItems.Clear();
                _mcpWorkspaceLoadSelection(null);
                SetMcpManagementStatus(InfoBarSeverity.Error, "凭据读取失败", credentialError.Message);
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
                SetMcpManagementStatus(InfoBarSeverity.Warning, "已归档项目", "已归档项目的凭据不可签发。");
            else if (selectedWorkspace is null)
                SetMcpManagementStatus(InfoBarSeverity.Informational, "没有可用工作区", "项目凭据配置需要一个活动工作区；可从项目记忆页面登记工作区。");
            else
                SetMcpManagementStatus(InfoBarSeverity.Success, "已刷新", $"已加载 {_mcpManagementItems.Count} 个 MCP 工具和 {credentials?.Count ?? 0} 个项目凭据。");

            ApplyMcpManagementResponsiveLayout();
        }
        catch (Exception exception)
        {
            if (version == _mcpProjectLoadVersion)
                SetMcpManagementStatus(InfoBarSeverity.Error, "项目详情读取失败", exception.Message);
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

    private async void McpIssueCredentialButton_Click(object sender, RoutedEventArgs e)
    {
        if (_projectCredentialOperationRunning || _mcpManagementRefreshRunning || _mcpActiveContentDialog is not null)
            return;

        if (McpProjectCombo.SelectedItem is not McpProjectRow projectRow ||
            McpWorkspaceCombo.SelectedItem is not McpWorkspaceRow workspaceRow ||
            workspaceRow.Workspace.ProjectId != projectRow.Id || !workspaceRow.Workspace.IsActive)
        {
            SetMcpManagementStatus(InfoBarSeverity.Warning, "选择项目和工作区", "签发项目凭据前，请先选择一个项目及其活动工作区。");
            return;
        }
        var project = projectRow.Project;
        var workspace = workspaceRow.Workspace;

        var name = McpCredentialNameTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            SetMcpManagementStatus(InfoBarSeverity.Warning, "填写凭据名称", "请为这个 Harness 或工作区命名，便于之后识别和撤销。");
            McpCredentialNameTextBox.Focus(FocusState.Programmatic);
            return;
        }

        var services = ((App)Application.Current).GetEmbeddedGatewayServices();
        if (services is null)
        {
            SetMcpManagementStatus(InfoBarSeverity.Warning, "网关服务未运行", "启动网关服务后才能签发项目凭据。");
            return;
        }

        SetProjectCredentialOperationBusy(true);
        try
        {
            var (issued, error) = await services.GetRequiredService<ProjectMemoryManagementService>()
                .IssueCredentialAsync(project.Id, name);
            if (error is not null || issued is null)
            {
                SetMcpManagementStatus(InfoBarSeverity.Error, "凭据签发失败", error?.Message ?? "服务没有返回新凭据。");
                return;
            }

            McpCredentialNameTextBox.Text = string.Empty;
            await ShowIssuedProjectCredentialAsync(issued, workspace.Id);
            var version = Interlocked.Increment(ref _mcpProjectLoadVersion);
            await LoadMcpProjectDetailsWithoutLockAsync(services.GetRequiredService<ProjectMemoryManagementService>(), project, version);
        }
        catch (Exception exception)
        {
            SetMcpManagementStatus(InfoBarSeverity.Error, "凭据签发失败", exception.Message);
        }
        finally
        {
            SetProjectCredentialOperationBusy(false);
        }
    }

    private async Task ShowIssuedProjectCredentialAsync(ProjectMemoryCredentialIssue issue, string workspaceId)
    {
        var format = CreateMcpConnectionFormatComboBox("McpIssuedCredentialFormatComboBox");
        var configurationText = GenerateMcpConnectionText(
            McpCredentialKind.ProjectCredential,
            issue.RawKey,
            workspaceId,
            GetSelectedMcpConnectionFormat(format));
        var configurationPreview = CreateSecretTextBlock(configurationText);
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new InfoBar
        {
            IsOpen = true,
            IsClosable = false,
            Severity = InfoBarSeverity.Warning,
            Title = "此密钥只显示这一次",
            Message = "关闭窗口后网关只保留哈希，无法再次读取。请立即复制密钥或完整导入配置。"
        });
        content.Children.Add(new TextBlock { Text = "项目凭据", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        content.Children.Add(CreateSecretTextBlock(issue.RawKey));
        content.Children.Add(new TextBlock { Text = "Harness MCP 配置", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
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
                GetSelectedMcpConnectionFormat(format));
            configurationPreview.Text = configurationText;
        };

        var result = await ShowMcpContentDialogAsync(dialog);
        if (result == ContentDialogResult.Primary)
            CopyTextToClipboard(configurationText);
        else if (result == ContentDialogResult.Secondary)
            CopyTextToClipboard(issue.RawKey);

        SetMcpManagementStatus(InfoBarSeverity.Success, "凭据已签发", "原始密钥已从界面状态清除；之后可撤销此凭据，重新导出需要再次签发。");
    }

    private async void McpCredentialRevokeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_projectCredentialOperationRunning)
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
            Content = $"“{row.Name}”撤销后将立即无法访问项目上下文。此操作不能撤回。",
            PrimaryButtonText = "撤销凭据",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await ShowMcpContentDialogAsync(confirm) != ContentDialogResult.Primary)
            return;

        var services = ((App)Application.Current).GetEmbeddedGatewayServices();
        if (services is null)
        {
            SetMcpManagementStatus(InfoBarSeverity.Warning, "网关服务未运行", "启动网关服务后才能撤销项目凭据。");
            return;
        }

        SetProjectCredentialOperationBusy(true);
        try
        {
            var (revoked, error) = await services.GetRequiredService<ProjectMemoryManagementService>()
                .RevokeCredentialAsync(project.Id, row.Id);
            if (error is not null || !revoked)
            {
                SetMcpManagementStatus(InfoBarSeverity.Error, "凭据撤销失败", error?.Message ?? "服务未能撤销该凭据。");
                return;
            }

            SetMcpManagementStatus(InfoBarSeverity.Success, "凭据已撤销", $"“{row.Name}”已失效。");
            var version = Interlocked.Increment(ref _mcpProjectLoadVersion);
            await LoadMcpProjectDetailsWithoutLockAsync(services.GetRequiredService<ProjectMemoryManagementService>(), project, version);
        }
        catch (Exception exception)
        {
            SetMcpManagementStatus(InfoBarSeverity.Error, "凭据撤销失败", exception.Message);
        }
        finally
        {
            SetProjectCredentialOperationBusy(false);
        }
    }

    private void McpCredentialExportButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is McpCredentialRow row)
        {
            SetMcpManagementStatus(InfoBarSeverity.Informational, "需要重新签发", $"“{row.Name}”的原始密钥不可恢复。请签发新凭据并更新 Harness 配置。");
        }
    }

    private async void McpToolConfigButton_Click(object sender, RoutedEventArgs e)
    {
        if (_projectCredentialOperationRunning || _mcpActiveContentDialog is not null ||
            !TryGetToolCatalogItem((sender as FrameworkElement)?.Tag, out var item))
            return;

        if (item.CredentialKind == McpCredentialKind.ProjectCredential)
        {
            McpProjectContextPanel.StartBringIntoView();
            McpProjectCombo.Focus(FocusState.Programmatic);
            SetMcpManagementStatus(InfoBarSeverity.Informational, "项目凭据配置", "选择项目和工作区后签发新凭据。已有凭据只保存哈希，不能重新生成导入配置。");
            return;
        }

        var rawKey = await PickLocalApiKeyAsync();
        if (string.IsNullOrWhiteSpace(rawKey))
            return;

        try
        {
            await ShowLocalMcpConfigAsync(item, rawKey);
        }
        catch (Exception exception)
        {
            SetMcpManagementStatus(InfoBarSeverity.Error, "配置生成失败", exception.Message);
        }
    }

    private async Task ShowLocalMcpConfigAsync(McpToolCatalogItem item, string rawKey)
    {
        var format = CreateMcpConnectionFormatComboBox("McpConnectionFormatComboBox");
        var configurationText = GenerateMcpConnectionText(
            McpCredentialKind.LocalApiKey,
            rawKey,
            null,
            GetSelectedMcpConnectionFormat(format));
        var maskedConfigurationText = MaskSecretText(configurationText, rawKey);
        var preview = CreateSecretTextBlock(maskedConfigurationText);
        var reveal = new CheckBox { Content = "显示密钥", IsChecked = false };
        AutomationProperties.SetAutomationId(reveal, "McpConfigRevealKeyCheckBox");
        AutomationProperties.SetName(reveal, "显示配置中的密钥");
        reveal.Checked += (_, _) => preview.Text = configurationText;
        reveal.Unchecked += (_, _) => preview.Text = maskedConfigurationText;

        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock { Text = "预览默认隐藏 Bearer Key。此 Local API Key 可用于所有接受 Local API Key 的网关工具。", TextWrapping = TextWrapping.Wrap });
        content.Children.Add(format);
        content.Children.Add(reveal);
        content.Children.Add(new ScrollViewer { MaxHeight = 420, Content = preview });
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"MCP 导入配置：{item.DisplayName}",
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
                GetSelectedMcpConnectionFormat(format));
            maskedConfigurationText = MaskSecretText(configurationText, rawKey);
            preview.Text = reveal.IsChecked == true ? configurationText : maskedConfigurationText;
        };

        if (await ShowMcpContentDialogAsync(dialog) == ContentDialogResult.Primary)
        {
            CopyTextToClipboard(configurationText);
            SetMcpManagementStatus(InfoBarSeverity.Success, "已复制配置", "已将含有 Local API Key 的完整 MCP 配置复制到剪贴板。");
        }
    }

    private void McpToolSettingsButton_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || !TryGetToolCatalogItem(button.Tag, out var item))
            return;

        AutomationProperties.SetAutomationId(button, "McpToolSettingsButton_" + item.ToolName);
        AutomationProperties.SetName(button, GetMcpSettingsButtonName(item.SettingsDestination));
        button.Content = GetMcpSettingsButtonName(item.SettingsDestination);
        button.Visibility = item.SettingsDestination == McpSettingsDestination.None
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void McpToolActionButton_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && TryGetToolCatalogItem(button.Tag, out var item))
        {
            AutomationProperties.SetAutomationId(button, "McpToolConfigButton_" + item.ToolName);
            AutomationProperties.SetName(button, $"为 {item.DisplayName} 查看或复制导入配置");
        }
    }

    private void McpCredentialActionButton_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not McpCredentialRow row)
            return;

        var isExport = button.Content?.ToString() == "导入配置";
        AutomationProperties.SetAutomationId(button, (isExport ? "McpCredentialExportButton_" : "McpCredentialRevokeButton_") + row.Id);
        AutomationProperties.SetName(button, isExport
            ? $"{row.Name}：不可恢复旧密钥，请重新签发"
            : $"撤销凭据 {row.Name}");
        if (isExport)
            ToolTipService.SetToolTip(button, "网关只保存凭据哈希，无法导出旧配置。请签发新凭据。");
    }

    private void McpToolSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (TryGetToolCatalogItem((sender as FrameworkElement)?.Tag, out var item))
            NavigateToMcpSettings(item.SettingsDestination);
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
                NavigateAndFocus(NavItemConnections, McpEnabledSwitch);
                break;
            case McpSettingsDestination.InspirationSidebar:
                RootNavView.SelectedItem = NavItemInspiration;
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
        McpConnectionFormat format) =>
        ResolveMcpCatalog().GenerateConnectionText(
            ((App)Application.Current).GatewayPort,
            credentialKind,
            bearerKey,
            workspaceId,
            format);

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
            Header = "Harness 格式",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = 0
        };
        combo.Items.Add(new ComboBoxItem { Content = "Claude JSON", Tag = McpConnectionFormat.ClaudeJson });
        combo.Items.Add(new ComboBoxItem { Content = "Codex JSON", Tag = McpConnectionFormat.CodexJson });
        combo.Items.Add(new ComboBoxItem { Content = "Codex TOML", Tag = McpConnectionFormat.CodexToml });
        AutomationProperties.SetAutomationId(combo, automationId);
        AutomationProperties.SetName(combo, "选择 Harness 的 MCP 配置格式");
        return combo;
    }

    private bool TryGetToolCatalogItem(object? tag, out McpToolCatalogItem item)
    {
        var row = tag is string toolName
            ? _mcpManagementItems.FirstOrDefault(candidate => candidate.ToolName == toolName)
            : tag as McpToolRow;
        item = row?.Item!;
        return row is not null;
    }

    public static string GetMcpCredentialKindLabel(McpCredentialKind credentialKind) => credentialKind switch
    {
        McpCredentialKind.LocalApiKey => "凭据：Local API Key",
        McpCredentialKind.ProjectCredential => "凭据：项目凭据",
        _ => "凭据：未知"
    };

    public static string GetMcpToolDisplayAutomationId(string toolName) => "McpToolDisplay_" + toolName;
    public static string GetMcpToolNameAutomationId(string toolName) => "McpToolName_" + toolName;
    public static string GetMcpToolDescriptionAutomationId(string toolName) => "McpToolDescription_" + toolName;
    public static string GetMcpToolCredentialAutomationId(string toolName) => "McpToolCredential_" + toolName;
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
        McpManagementRefreshButton.IsEnabled = !isBusy && !_mcpManagementRefreshRunning;
        McpProjectCombo.IsEnabled = !isBusy;
        McpWorkspaceCombo.IsEnabled = !isBusy;
        McpCredentialNameTextBox.IsEnabled = !isBusy && McpProjectCombo.SelectedItem is McpProjectRow project && !project.Project.IsArchived;
        McpIssueCredentialButton.IsEnabled = !isBusy &&
            McpProjectCombo.SelectedItem is McpProjectRow selectedProject && !selectedProject.Project.IsArchived &&
            McpWorkspaceCombo.SelectedItem is McpWorkspaceRow selectedWorkspace && selectedWorkspace.Workspace.IsActive;
        McpToolCatalogItemsControl.IsHitTestVisible = !isBusy;
        McpToolCatalogItemsControl.Opacity = isBusy ? 0.72 : 1.0;
    }

    private async Task<ContentDialogResult> ShowMcpContentDialogAsync(ContentDialog dialog)
    {
        if (_mcpActiveContentDialog is not null)
            throw new InvalidOperationException("Another MCP dialog is already open. Finish it before starting this action.");

        _mcpActiveContentDialog = dialog;
        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            if (ReferenceEquals(_mcpActiveContentDialog, dialog))
                _mcpActiveContentDialog = null;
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
        McpManagementInfoBar.Severity = severity;
        McpManagementInfoBar.Title = title;
        McpManagementInfoBar.Message = message;
        McpManagementInfoBar.IsOpen = true;
    }
}

public sealed class McpToolRow
{
    public McpToolRow(McpToolCatalogItem item)
    {
        Item = item;
        ToolName = item.ToolName;
        DisplayName = item.DisplayName;
        Description = item.Description;
        CredentialKind = item.CredentialKind;
        ParameterSummary = item.ParameterSummary;
        SettingsDestination = item.SettingsDestination;
    }

    internal McpToolCatalogItem Item { get; }
    public string ToolName { get; }
    public string DisplayName { get; }
    public string Description { get; }
    public McpCredentialKind CredentialKind { get; }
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
            ? "未声明权限范围"
            : "权限：" + string.Join("、", credential.Scopes);
        StatusText = (credential.IsRevoked
            ? $"已撤销 · 创建于 {credential.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}"
            : credential.IsExpired
                ? $"已过期 · 创建于 {credential.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}"
                : credential.IsActive
                    ? $"使用中 · 创建于 {credential.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}"
                    : $"已停用 · 创建于 {credential.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}")
            + " · 原始密钥不可恢复，需重新签发才能生成配置";
    }

    public string Id { get; }
    public string Name { get; }
    public string NameAutomationId { get; }
    public string StatusAutomationId { get; }
    public string ScopesAutomationId { get; }
    public bool CanRevoke { get; }
    public bool CanExportConnection => false;
    public string ScopesText { get; }
    public string StatusText { get; }
}
