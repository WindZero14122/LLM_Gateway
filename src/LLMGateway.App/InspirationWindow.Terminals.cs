using LLMGateway.Core.Inspirations;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class InspirationWindow
{
    private readonly Dictionary<string, SidebarTerminalPage> _projectTerminals = new(StringComparer.Ordinal);
    private SidebarTerminalPage TerminalPageContent = null!;
    private SidebarTerminalSettings _terminalSettings = new();
    private string _terminalProjectScope = InspirationWorkspace.Local;
    private InspirationProject? _terminalSidebarProject;
    private MainWindowBackgroundRenderState? _terminalAppearance;

    public ProjectPickerCard UnboundProjectCard { get; } = new();

    private SidebarTerminalPage CreateProjectTerminal(string scope, InspirationProject? project)
    {
        var terminal = new SidebarTerminalPage();
        if (Application.Current is App app)
            AppTypographyResources.ApplyToWindowRoot(app.UiTypographyPreferences.StartupApplied, null, terminal);
        terminal.ApplyTerminalSettings(_terminalSettings, restartIfIdle: false);
        terminal.SetProject(project);
        terminal.IsForegroundTerminal = () => IsForegroundTerminal(terminal);
        if (_terminalAppearance is { } appearance) terminal.ApplyAppearanceState(appearance);
        terminal.AttentionChanged += () => UpdateTerminalAttention(scope, terminal);
        terminal.ElementMarkerRequested += () => _elementMarker?.InvokeMarkShortcut(WindowRoot);
        _projectTerminals.Add(scope, terminal);
        TerminalPageHost.Children.Add(terminal);
        return terminal;
    }

    internal void ApplySidebarTerminalSettings(SidebarTerminalSettings settings)
    {
        _terminalSettings = SidebarTerminalSettings.Normalize(settings);
        UpdateTerminalShellMenuLabel();
        foreach (var terminal in _projectTerminals.Values)
            terminal.ApplyTerminalSettings(_terminalSettings, restartIfIdle: true);
    }

    private void UpdateTerminalShellMenuLabel()
    {
        if (TerminalShellMenuValueText is not null)
            TerminalShellMenuValueText.Text = SidebarTerminalShellCatalog.GetShortLabel(_terminalSettings);
    }

    private void OnTerminalSettingsSelected(SidebarTerminalSettings settings)
    {
        _terminalSettings = SidebarTerminalSettings.Normalize(settings);
        foreach (var terminal in _projectTerminals.Values)
            terminal.ApplyTerminalSettings(_terminalSettings, restartIfIdle: false);

        if (_settingsRepository is { } repository)
        {
            var json = _terminalSettings.ToJson();
            _ = UiAsyncEventGuard.RunSafeAsync(async () =>
            {
                await repository.InitializeAsync();
                await repository.SetAppSettingAsync(SidebarTerminalSettings.SettingKey, json);
            }, nameof(OnTerminalSettingsSelected));
        }

        if (Application.Current is App app)
            app.NotifySidebarTerminalSettingsChanged(_terminalSettings.Clone());
    }

    private void OnOpenTerminalSettingsRequested()
    {
        if (Application.Current is App app)
            app.OpenSidebarTerminalSettings();
    }

    private void SetTerminalProject(InspirationProject? project, bool directSwitch)
    {
        _terminalSidebarProject = project;
        var scope = project is null ? InspirationWorkspace.Local : InspirationWorkspace.ForProject(project.Id);
        if (_projectTerminals.TryGetValue(scope, out var next)) next.SetProject(project);
        if (scope == _terminalProjectScope) return;

        var previous = TerminalPageContent;
        var retainPrevious = previous.HasContent;
        if (!SidebarTerminalActivity.ShouldSwitchProject(directSwitch, retainPrevious)) return;

        if (!retainPrevious)
        {
            _projectTerminals.Remove(_terminalProjectScope);
            TerminalPageHost.Children.Remove(previous);
            previous.Shutdown();
        }
        else previous.Visibility = Visibility.Collapsed;

        _terminalProjectScope = scope;
        TerminalPageContent = next ?? CreateProjectTerminal(scope, project);
        TerminalPageContent.Visibility = Visibility.Visible;
        if (_selectedTab == SidebarTab.Terminal)
        {
            TerminalPageContent.OnActivated();
            MarkForegroundTerminalViewed();
        }
    }

    private void ApplyProjectTerminalAppearance(MainWindowBackgroundRenderState state)
    {
        _terminalAppearance = state;
        foreach (var terminal in _projectTerminals.Values) terminal.ApplyAppearanceState(state);
    }

    private void ShutDownProjectTerminals()
    {
        foreach (var terminal in _projectTerminals.Values) terminal.Shutdown();
        _projectTerminals.Clear();
    }

    private void MarkForegroundTerminalViewed()
    {
        if (TerminalPageContent is { } terminal && IsForegroundTerminal(terminal)) terminal.MarkViewed();
    }

    private bool IsForegroundTerminal(SidebarTerminalPage terminal)
    {
        if (_windowClosed || _allowClose || !ReferenceEquals(terminal, TerminalPageContent) ||
            _selectedTab != SidebarTab.Terminal || ProjectPickerPopup.Visibility == Visibility.Visible ||
            !AppWindow.IsVisible) return false;
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        return GetForegroundWindow() == handle && !IsIconic(handle);
    }

    private ProjectPickerCard CreateProjectPickerCard(InspirationProject project)
    {
        var card = new ProjectPickerCard(project);
        if (_projectTerminals.TryGetValue(InspirationWorkspace.ForProject(project.Id), out var terminal))
            card.UpdateTerminalAttention(terminal.Attention);
        return card;
    }

    private void UpdateTerminalAttention(string scope, SidebarTerminalPage terminal)
    {
        if (ReferenceEquals(terminal, TerminalPageContent)) MarkForegroundTerminalViewed();
        if (scope == InspirationWorkspace.Local)
        {
            UnboundProjectCard.UpdateTerminalAttention(terminal.Attention);
            AutomationProperties.SetItemStatus(UnboundProjectButton, UnboundProjectCard.TerminalStatusText);
            ToolTipService.SetToolTip(UnboundProjectButton,
                terminal.Attention == SidebarTerminalAttention.None ? null : UnboundProjectCard.TerminalStatusText);
            return;
        }

        foreach (var card in _projectCards)
            if (InspirationWorkspace.ForProject(card.Project.Id) == scope)
                card.UpdateTerminalAttention(terminal.Attention);
    }

    private void ConfigureProjectMenuForTab()
    {
        var isTerminal = _selectedTab == SidebarTab.Terminal;
        ProjectMenuActions.Visibility = isTerminal ? Visibility.Collapsed : Visibility.Visible;
        TerminalMenuActions.Visibility = isTerminal ? Visibility.Visible : Visibility.Collapsed;
        TerminalCopyDirectoryButton.IsEnabled = isTerminal && TerminalPageContent.CurrentDirectory is not null;
        TerminalOpenExternalButton.IsEnabled = TerminalCopyDirectoryButton.IsEnabled;
        TerminalClearScreenButton.IsEnabled = isTerminal && TerminalPageContent.CanClearScreen;
        UpdateTerminalShellMenuLabel();
    }

    private void TerminalMenuShellFlyout_Opening(object sender, object e)
    {
        TerminalMenuShellFlyout.Items.Clear();
        var options = SidebarTerminalShellCatalog.DetectOptions();
        foreach (var option in options)
        {
            if (option.Kind == SidebarTerminalProfileKind.Custom)
                continue;

            var isSelected = _terminalSettings.ProfileKind == option.Kind;
            var text = option.IsAvailable
                ? (isSelected ? $"\u2713 {option.Label}" : option.Label)
                : $"{option.Label}（未检测到）";
            var item = new MenuFlyoutItem
            {
                Text = text,
                IsEnabled = option.IsAvailable,
                Tag = option.Kind
            };
            item.Click += TerminalMenuShellOption_Click;
            TerminalMenuShellFlyout.Items.Add(item);
        }

        TerminalMenuShellFlyout.Items.Add(new MenuFlyoutSeparator());
        var customItem = new MenuFlyoutItem
        {
            Text = _terminalSettings.ProfileKind == SidebarTerminalProfileKind.Custom
                ? $"\u2713 自定义终端程序（{SidebarTerminalShellCatalog.GetShortLabel(_terminalSettings)}）…"
                : "自定义终端程序…"
        };
        customItem.Click += (_, _) =>
        {
            HideProjectPickerImmediate();
            OnOpenTerminalSettingsRequested();
        };
        TerminalMenuShellFlyout.Items.Add(customItem);
    }

    private void TerminalMenuShellOption_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_windowClosed || sender is not MenuFlyoutItem { Tag: SidebarTerminalProfileKind kind })
            return;

        var terminal = TerminalPageContent;
        HideProjectPickerImmediate();
        if (terminal.Attention == SidebarTerminalAttention.Running)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = TerminalPageHost.XamlRoot,
                Title = "切换并重启终端？",
                Content = $"会结束「{terminal.ProjectName}」正在运行的命令，并使用新的终端程序重新启动。",
                PrimaryButtonText = "切换并重启",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await GatewayDialog.ShowAsync(dialog) != ContentDialogResult.Primary)
                return;
        }

        if (_windowClosed || !ReferenceEquals(terminal, TerminalPageContent))
            return;

        var updated = _terminalSettings.Clone();
        updated.ProfileKind = kind;
        OnTerminalSettingsSelected(updated);
        UpdateTerminalShellMenuLabel();
        terminal.Restart();
        terminal.OnActivated();
    }, nameof(TerminalMenuShellOption_Click));

    private void TerminalCopyDirectory_Click(object sender, RoutedEventArgs e) =>
        UiAsyncEventGuard.RunSafe(() =>
        {
            if (_selectedTab != SidebarTab.Terminal) return;
            TerminalPageContent.CopyDirectory();
            HideProjectPickerImmediate();
        }, nameof(TerminalCopyDirectory_Click));

    private void TerminalClearScreen_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedTab != SidebarTab.Terminal) return;
        TerminalPageContent.ClearScreen();
        HideProjectPickerImmediate();
    }

    private void TerminalOpenExternal_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_selectedTab != SidebarTab.Terminal || TerminalPageContent.CurrentDirectory is not { } directory)
            return;
        HideProjectPickerImmediate();
        var terminalAlias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "wt.exe");
        if (!Directory.Exists(directory) || !File.Exists(terminalAlias))
        {
            await ShowProjectErrorAsync("无法打开 Windows 终端", "请确认 Windows 终端可用，且当前目录仍然存在。");
            return;
        }
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(terminalAlias) { UseShellExecute = true };
            start.ArgumentList.Add("new-tab");
            start.ArgumentList.Add("--startingDirectory");
            start.ArgumentList.Add(directory);
            using var process = System.Diagnostics.Process.Start(start);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            await ShowProjectErrorAsync("无法打开 Windows 终端", "请确认 Windows 终端可用，且当前目录仍然存在。");
        }
    }, nameof(TerminalOpenExternal_Click));

    private void TerminalRestart_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_selectedTab != SidebarTab.Terminal) return;
        var terminal = TerminalPageContent;
        HideProjectPickerImmediate();
        if (terminal.Attention == SidebarTerminalAttention.Running)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = TerminalPageHost.XamlRoot,
                Title = "重启终端会话？",
                Content = $"会结束「{terminal.ProjectName}」正在运行的命令。",
                PrimaryButtonText = "重启",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await GatewayDialog.ShowAsync(dialog) != ContentDialogResult.Primary) return;
        }
        if (_windowClosed || _selectedTab != SidebarTab.Terminal || !ReferenceEquals(terminal, TerminalPageContent)) return;
        terminal.Restart();
        terminal.OnActivated();
    }, nameof(TerminalRestart_Click));
}
