using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private bool _updatingAgentProgressSwitch;

    private async void SettingsAgentProgressSwitch_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle || Application.Current is not App app) return;
        var enabled = await app.GetAgentProgressEnabledAsync();
        if (!ReferenceEquals(toggle, SettingsAgentProgressSwitch)) return;
        ApplyAgentProgressSwitchState(toggle, enabled);
    }

    private async void SettingsAgentProgressSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updatingAgentProgressSwitch || sender is not ToggleSwitch { IsEnabled: true } toggle ||
            Application.Current is not App app) return;

        toggle.IsEnabled = false;
        var requested = toggle.IsOn;
        var enabled = false;
        var message = "";
        try
        {
            enabled = await app.SetAgentProgressEnabledAsync(requested);
            if (requested && !enabled) message = "未能开启本机进度上报。";
        }
        catch
        {
            enabled = await app.GetAgentProgressEnabledAsync();
            message = requested ? "未能保存开启设置，请重试。" :
                "本次运行已停用。设置未能保存，重启后请核对。";
        }

        if (!ReferenceEquals(toggle, SettingsAgentProgressSwitch)) return;
        SettingsAgentProgressStatus.Text = message;
        ApplyAgentProgressSwitchState(toggle, enabled);
    }

    private void ApplyAgentProgressSwitchState(ToggleSwitch toggle, bool enabled)
    {
        _updatingAgentProgressSwitch = true;
        try { toggle.IsOn = enabled; }
        finally
        {
            _updatingAgentProgressSwitch = false;
            toggle.IsEnabled = true;
        }
    }
    private HashSet<SidebarTab> _shownHiddenBaseline = [];
    private bool _savingTabChoices;
    internal void OpenSidebarSettings()
    {
        _settingsCategory = SettingsCategoryRules.SidebarCategory;
        RootNavView.SelectedItem = RootNavView.SettingsItem;
        ApplySectionVisibility("settings");
        ApplySettingsCategoryVisibility();
    }

    private bool _loadingTerminalSettings;
    private bool _savingTerminalSettings;

    private async Task LoadTerminalSettingsAsync()
    {
        var combo = SettingsTerminalProfileComboBox;
        if (combo is null || _savingTerminalSettings) return;
        _loadingTerminalSettings = true;
        try
        {
            var raw = await _repository.GetAppSettingAsync(SidebarTerminalSettings.SettingKey);
            if (!ReferenceEquals(combo, SettingsTerminalProfileComboBox) || _savingTerminalSettings) return;
            var settings = SidebarTerminalSettings.FromJson(raw);
            PopulateTerminalProfileOptions(combo, settings);
        }
        catch (Exception)
        {
            if (ReferenceEquals(combo, SettingsTerminalProfileComboBox))
                SettingsTerminalStatusText.Text = "暂时无法读取终端设置，请重试。";
        }
        finally
        {
            _loadingTerminalSettings = false;
        }
    }

    internal void ApplyExternalTerminalSettings(SidebarTerminalSettings settings)
    {
        if (SettingsTerminalProfileComboBox is not { IsLoaded: true } combo || _savingTerminalSettings)
            return;
        _loadingTerminalSettings = true;
        try
        {
            PopulateTerminalProfileOptions(combo, SidebarTerminalSettings.Normalize(settings));
        }
        finally
        {
            _loadingTerminalSettings = false;
        }
    }

    private void PopulateTerminalProfileOptions(ComboBox combo, SidebarTerminalSettings settings)
    {
        var options = SidebarTerminalShellCatalog.DetectOptions();
        combo.Items.Clear();
        ComboBoxItem? selected = null;
        foreach (var option in options)
        {
            var item = new ComboBoxItem
            {
                Content = option.IsAvailable ? option.Label : $"{option.Label}（未检测到）",
                Tag = option.Kind
            };
            combo.Items.Add(item);
            if (option.Kind == settings.ProfileKind)
                selected = item;
        }
        combo.SelectedItem = selected ?? combo.Items.FirstOrDefault();
        SettingsTerminalCustomPathBox.Text = settings.CustomExecutablePath;
        SettingsTerminalCustomArgsBox.Text = settings.CustomArguments;
        UpdateTerminalSettingsPreview(settings);
    }

    private SidebarTerminalSettings ReadTerminalSettingsDraft()
    {
        var kind = SettingsTerminalProfileComboBox?.SelectedItem is ComboBoxItem { Tag: SidebarTerminalProfileKind selectedKind }
            ? selectedKind
            : SidebarTerminalProfileKind.Auto;
        return new SidebarTerminalSettings
        {
            ProfileKind = kind,
            CustomExecutablePath = SettingsTerminalCustomPathBox?.Text ?? string.Empty,
            CustomArguments = SettingsTerminalCustomArgsBox?.Text ?? string.Empty
        };
    }

    private void UpdateTerminalSettingsPreview(SidebarTerminalSettings settings)
    {
        if (SettingsTerminalCustomPanel is null || SettingsTerminalResolvedPathText is null)
            return;

        SettingsTerminalCustomPanel.Visibility = settings.ProfileKind == SidebarTerminalProfileKind.Custom
            ? Visibility.Visible
            : Visibility.Collapsed;

        var resolved = SidebarTerminalShellCatalog.ResolveLaunchSpec(settings);
        SettingsTerminalResolvedPathText.Text = resolved.Succeeded && resolved.Spec is { } spec
            ? $"当前解析：{spec.DisplayName}（{spec.ExecutablePath}）"
            : resolved.ErrorMessage ?? string.Empty;
    }

    private void SettingsTerminalProfileComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingTerminalSettings) return;
        SettingsTerminalStatusText.Text = string.Empty;
        UpdateTerminalSettingsPreview(ReadTerminalSettingsDraft());
    }

    private void SettingsTerminalBrowseButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        picker.FileTypeFilter.Add(".exe");
        picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder;
        WinRT.Interop.InitializeWithWindow.Initialize(picker, ((App)Application.Current).MainWindowHandle);
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;
        SettingsTerminalCustomPathBox.Text = file.Path;
        SettingsTerminalStatusText.Text = string.Empty;
        UpdateTerminalSettingsPreview(ReadTerminalSettingsDraft());
    }, nameof(SettingsTerminalBrowseButton_Click));

    private async void SaveTerminalSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_savingTerminalSettings) return;
        var draft = SidebarTerminalSettings.Normalize(ReadTerminalSettingsDraft());
        var resolved = SidebarTerminalShellCatalog.ResolveLaunchSpec(draft);
        if (!resolved.Succeeded)
        {
            SettingsTerminalResolvedPathText.Text = resolved.ErrorMessage ?? "终端程序配置无效。";
            SettingsTerminalStatusText.Text = resolved.ErrorMessage ?? "未能保存，请检查路径。";
            return;
        }

        _savingTerminalSettings = true;
        SaveTerminalSettingsButton.IsEnabled = false;
        try
        {
            await _repository.SetAppSettingAsync(SidebarTerminalSettings.SettingKey, draft.ToJson());
            UpdateTerminalSettingsPreview(draft);
            ((App)Application.Current).ApplySidebarTerminalSettings(draft);
            SettingsTerminalStatusText.Text = "终端设置已保存。新开或空闲终端会立即使用新程序。";
        }
        catch (Exception)
        {
            SettingsTerminalStatusText.Text = "未能保存终端设置，请重试。";
        }
        finally
        {
            _savingTerminalSettings = false;
            SaveTerminalSettingsButton.IsEnabled = true;
        }
    }

    internal async Task ReloadPortableSidebarSettingsAsync()
    {
        await LoadSidebarQuotaVisibilityAsync();
        await LoadTerminalSettingsAsync();
        if (SettingsSidebarTabChoices is not { IsLoaded: true } choices || _savingTabChoices) return;
        var raw = await _repository.GetAppSettingAsync(SidebarTabStripLogic.HiddenSettingKey);
        if (!ReferenceEquals(choices,SettingsSidebarTabChoices) || _savingTabChoices) return;
        var toggles = choices.Children.OfType<ToggleSwitch>().ToArray();
        if (toggles.Length != SidebarTabStripLogic.DefaultOrder.Count) return;
        var fresh = SidebarTabStripLogic.ParseHidden(raw);
        var draft = toggles.Where(t => !t.IsOn).Select(t => (SidebarTab)t.Tag).ToHashSet();
        var rebased = SidebarTabStripLogic.RebaseHiddenEdits(_shownHiddenBaseline,draft,fresh);
        _shownHiddenBaseline = fresh;
        foreach (var t in toggles) t.IsOn = !rebased.Contains((SidebarTab)t.Tag);
    }

    private async void SettingsSidebarPanel_Loaded(object sender, RoutedEventArgs e)
    {
        await LoadPortableSidebarChoicesAsync();
        await LoadTerminalSettingsAsync();
    }

    private async Task LoadPortableSidebarChoicesAsync()
    {
        var choices = SettingsSidebarTabChoices;
        if (choices is null || choices.Children.Count != 0) return;
        try
        {
            var raw = await _repository.GetAppSettingAsync(SidebarTabStripLogic.HiddenSettingKey);
            if (!ReferenceEquals(choices, SettingsSidebarTabChoices) || choices.Children.Count != 0) return;
            var hidden = SidebarTabStripLogic.ParseHidden(raw);
            _shownHiddenBaseline = hidden;
            foreach (var tab in SidebarTabStripLogic.DefaultOrder)
            {
                var toggle = new ToggleSwitch
                {
                    Header = SidebarTabStripLogic.GetLabel(tab),
                    HeaderTemplate = (DataTemplate)Resources["SidebarTabChoiceHeaderTemplate"],
                    MinWidth = 0,
                    IsOn = !hidden.Contains(tab),
                    Tag = tab
                };
                AutomationProperties.SetAutomationId(toggle, "SidebarTabEnabled_" + SidebarTabStripLogic.ToId(tab));
                toggle.Toggled += (_, _) =>
                {
                    var any = choices.Children.OfType<ToggleSwitch>().Any(item => item.IsOn);
                    SaveSidebarTabSettingsButton.IsEnabled = any;
                    SidebarTabSettingsStatus.Text = any ? "" : "至少开启一个标签页才能保存。";
                };
                choices.Children.Add(toggle);
            }
            SaveSidebarTabSettingsButton.IsEnabled = true;
        }
        catch (Exception)
        {
            if (ReferenceEquals(choices, SettingsSidebarTabChoices))
                SidebarTabSettingsStatus.Text = "暂时无法读取侧边栏设置，请重新打开设置页后重试。";
        }
    }

    private async void SaveSidebarTabSettings_Click(object sender, RoutedEventArgs e)
    {
        var choices = SettingsSidebarTabChoices;
        var toggles = choices.Children.OfType<ToggleSwitch>().ToArray();
        if (toggles.Length != SidebarTabStripLogic.DefaultOrder.Count || !toggles.Any(item => item.IsOn)) return;
        var draft = toggles.Where(t => !t.IsOn).Select(t => (SidebarTab)t.Tag).ToHashSet();
        var baseline = _shownHiddenBaseline;
        _savingTabChoices = true;
        SaveSidebarTabSettingsButton.IsEnabled = false;
        foreach (var item in toggles) item.IsEnabled = false;
        try
        {
            var key = SidebarTabStripLogic.HiddenSettingKey;
            var current = await _repository.GetAppSettingAsync(key);
            var rebased = SidebarTabStripLogic.RebaseHiddenEdits(baseline,draft,SidebarTabStripLogic.ParseHidden(current));
            if (rebased.Count == toggles.Length) throw new InvalidOperationException("至少要开启一个标签页。");
            var hidden = string.Join(",",SidebarTabStripLogic.DefaultOrder.Where(rebased.Contains).Select(SidebarTabStripLogic.ToId));
            if (!await _repository.TrySetAppSettingsAsync(new Dictionary<string,string?> { [key] = current }, new Dictionary<string,string> { [key] = hidden }))
                throw new InvalidOperationException("侧栏设置刚有变动，请重试。");
            _shownHiddenBaseline = rebased;
            foreach (var t in toggles) t.IsOn = !rebased.Contains((SidebarTab)t.Tag);
            ((App)Application.Current).ApplySidebarTabVisibility(hidden);
            if (ReferenceEquals(choices, SettingsSidebarTabChoices)) SidebarTabSettingsStatus.Text = "侧边栏设置已保存。";
        }
        catch (Exception)
        {
            if (ReferenceEquals(choices, SettingsSidebarTabChoices)) SidebarTabSettingsStatus.Text = "未能保存，请重试。";
        }
        finally
        {
            _savingTabChoices = false;
            foreach (var item in toggles) item.IsEnabled = true;
            if (ReferenceEquals(choices, SettingsSidebarTabChoices)) SaveSidebarTabSettingsButton.IsEnabled = true;
        }
    }
}
