using System.Text;
using LLMGateway.App.Markdown;
using LLMGateway.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using Windows.System;

namespace LLMGateway.App;

public sealed partial class SkillsPage : Page
{
    private readonly LocalSkillStore _skillStore = new();
    private readonly CodexSkillConfigFileStore _configStore = new();
    private readonly ProjectFileShellService _shellService = new();
    private IReadOnlyList<SkillListItem> _allSkills = Array.Empty<SkillListItem>();
    private SkillListItem? _selectedSkill;
    private CodexSkillConfigSnapshot? _configSnapshot;
    private string _originalManifest = string.Empty;
    private bool _editing;
    private bool _updatingSelection;
    private bool _restoringSelection;
    private bool _pageLoaded;
    private int _selectionVersion;
    private int _resourceVersion;

    public SkillsPage()
    {
        InitializeComponent();
        // XAML applies SelectedIndex before later named controls exist.
        // Subscribe after construction so filtering can safely access the list.
        SearchBox.TextChanged += SearchBox_TextChanged;
        FilterCombo.SelectionChanged += FilterCombo_SelectionChanged;
        SkillRootText.Text = _skillStore.SkillRootPath;
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        if (_pageLoaded) return;
        _pageLoaded = true;
        await RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        if (_editing && !await ConfirmLeaveEditorAsync()) return;
        SetEditing(false);
        var priorPath = _selectedSkill?.DirectoryPath;
        try
        {
            _configSnapshot = await _configStore.ReadAsync();
            _allSkills = await _skillStore.ListAsync(_configSnapshot.Text);
            SkillRootText.Text = _skillStore.SkillRootPath;
        }
        catch (Exception exception)
        {
            _configSnapshot = null;
            try
            {
                _allSkills = (await _skillStore.ListAsync(null)).Select(static item => item with
                {
                    CodexStatus = CodexSkillEnablementStatus.InvalidConfiguration,
                    CodexEnabled = null,
                }).ToArray();
            }
            catch { _allSkills = Array.Empty<SkillListItem>(); }
            ShowStatus("读取技能或 Codex 配置失败：" + exception.Message, InfoBarSeverity.Error);
        }

        SkillCountText.Text = _allSkills.Count.ToString();
        ApplySearchFilter();
        var next = _allSkills.FirstOrDefault(item => string.Equals(item.DirectoryPath, priorPath, StringComparison.OrdinalIgnoreCase)) ??
                   _allSkills.FirstOrDefault();
        _updatingSelection = true;
        SkillsList.SelectedItem = next;
        _updatingSelection = false;
        await SelectSkillAsync(next);
    }

    private void ApplySearchFilter()
    {
        var query = SearchBox.Text?.Trim();
        var matches = string.IsNullOrEmpty(query)
            ? _allSkills
            : _allSkills.Where(item => item.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                                       item.DirectoryName.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                                       (item.Description?.Contains(query, StringComparison.CurrentCultureIgnoreCase) ?? false)).ToArray();
        SkillsList.ItemsSource = FilterSkills(matches, FilterCombo.SelectedIndex);
        UpdateSkillSelectionVisuals();
    }

    private void UpdateSkillSelectionVisuals()
    {
        foreach (var item in SkillsList.Items)
        {
            if (SkillsList.ContainerFromItem(item) is not ListViewItem container) continue;
            var marker = FindNamedVisualChild<Border>(container, "SelectionIndicator");
            if (marker is not null)
                marker.Visibility = container.IsSelected ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static T? FindNamedVisualChild<T>(DependencyObject parent, string name) where T : FrameworkElement
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T element && string.Equals(element.Name, name, StringComparison.Ordinal)) return element;
            var nested = FindNamedVisualChild<T>(child, name);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static IReadOnlyList<SkillListItem> FilterSkills(IEnumerable<SkillListItem> items, int filter) => filter switch
    {
        1 => items.Where(static item => item.CodexEnabled == true && item.CodexStatus is CodexSkillEnablementStatus.Enabled or CodexSkillEnablementStatus.Unconfigured).ToArray(),
        2 => items.Where(static item => item.CodexStatus == CodexSkillEnablementStatus.Disabled).ToArray(),
        3 => items.Where(static item => !item.IsValid || item.CodexStatus is CodexSkillEnablementStatus.Conflict or CodexSkillEnablementStatus.InvalidConfiguration || !item.DirectoryNameMatches).ToArray(),
        _ => items.ToArray(),
    };

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplySearchFilter();
    private void FilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => ApplySearchFilter();
    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void SkillsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateSkillSelectionVisuals();
        if (_updatingSelection || _restoringSelection) return;
        var candidate = SkillsList.SelectedItem as SkillListItem;
        if (_editing && !await ConfirmLeaveEditorAsync())
        {
            _restoringSelection = true;
            SkillsList.SelectedItem = _selectedSkill;
            _restoringSelection = false;
            return;
        }
        if (candidate is not null)
            candidate = _allSkills.FirstOrDefault(item => string.Equals(item.DirectoryPath, candidate.DirectoryPath, StringComparison.OrdinalIgnoreCase)) ?? candidate;
        SetEditing(false);
        await SelectSkillAsync(candidate);
    }

    private async Task SelectSkillAsync(SkillListItem? skill)
    {
        var version = ++_selectionVersion;
        _selectedSkill = skill;
        DetailsCard.Visibility = skill is null ? Visibility.Collapsed : Visibility.Visible;
        DetailsPanel.Visibility = skill is null ? Visibility.Collapsed : Visibility.Visible;
        if (skill is null)
        {
            ResourceSelector.ItemsSource = null;
            OpenResourceButton.Visibility = Visibility.Collapsed;
            return;
        }

        SkillTitleText.Text = skill.Title;
        SkillDescriptionText.Text = skill.Description ?? string.Empty;
        SkillPathText.Text = skill.DirectoryPath;
        EditButton.IsEnabled = skill.IsValid;
        _updatingSelection = true;
        CodexEnablementSwitch.IsOn = skill.CodexEnabled == true;
        CodexEnablementSwitch.IsEnabled = skill.IsValid && _configSnapshot is not null &&
            skill.CodexStatus is CodexSkillEnablementStatus.Enabled or CodexSkillEnablementStatus.Disabled or CodexSkillEnablementStatus.Unconfigured;
        CodexStatusText.Text = _configSnapshot is null
            ? "Codex 启用状态未知（配置文件不可读取）"
            : skill.CodexStatus switch
            {
                CodexSkillEnablementStatus.Enabled => "已在 Codex 配置中启用；重启 Codex 后生效。",
                CodexSkillEnablementStatus.Disabled => "已在 Codex 配置中禁用；重启 Codex 后生效。",
                CodexSkillEnablementStatus.Unconfigured => "沿用 Codex 默认行为；此技能当前没有单独的启停覆盖。",
                CodexSkillEnablementStatus.Conflict => "Codex 配置中存在重复技能条目，已停用开关。",
                _ => "Codex 启停配置无法安全解析，已停用开关。",
            };
        _updatingSelection = false;

        try
        {
            var manifest = await _skillStore.ReadManifestAsync(skill);
            if (version != _selectionVersion) return;
            _originalManifest = manifest;
            var presentation = SkillMarkdownPresentation.Parse(skill.DirectoryName, manifest);
            SkillTitleText.Text = presentation.Name ?? skill.Name ?? skill.Title;
            SkillDescriptionText.Text = presentation.Description ?? skill.Description ?? string.Empty;
            SkillDescriptionText.Visibility = string.IsNullOrWhiteSpace(SkillDescriptionText.Text) ? Visibility.Collapsed : Visibility.Visible;
            if (string.IsNullOrWhiteSpace(presentation.Version))
            {
                SkillVersionText.Text = string.Empty;
                SkillVersionBadge.Visibility = Visibility.Collapsed;
            }
            else
            {
                SkillVersionText.Text = presentation.Version.StartsWith('v') ? presentation.Version : "v" + presentation.Version;
                SkillVersionBadge.Visibility = Visibility.Visible;
            }
            PreviewTitle.Text = skill.IsValid ? "SKILL.md" : skill.Error ?? "SKILL.md 无效";
            PreviewTextBox.Visibility = Visibility.Collapsed;
            PreviewMarkdownBlock.Visibility = Visibility.Visible;
            ReviewMarkdownRenderer.Render(PreviewMarkdownBlock, presentation.Body, subduedSeparators: true, copySourceText: manifest);
            var files = await _skillStore.ListFilesAsync(skill);
            if (version != _selectionVersion) return;
            ResourceSelector.ItemsSource = files;
            var manifestEntry = files
                .FirstOrDefault(static entry => string.Equals(entry.RelativePath, "SKILL.md", StringComparison.OrdinalIgnoreCase));
            ResourceSelector.SelectedItem = manifestEntry;
        }
        catch (Exception exception)
        {
            PreviewTitle.Text = skill.Error ?? exception.Message;
            PreviewMarkdownBlock.Blocks.Clear();
            PreviewTextBox.Text = string.Empty;
            ResourceSelector.ItemsSource = null;
        }
    }

    private async void ResourcesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        OpenResourceButton.Visibility = Visibility.Collapsed;
        if (ResourceSelector.SelectedItem is not SkillFileEntry entry || _selectedSkill is null) return;
        var resourceVersion = ++_resourceVersion;
        var skill = _selectedSkill;
        if (string.Equals(entry.RelativePath, "SKILL.md", StringComparison.OrdinalIgnoreCase))
        {
            PreviewTitle.Text = "SKILL.md";
            PreviewTextBox.Visibility = Visibility.Collapsed;
            PreviewMarkdownBlock.Visibility = Visibility.Visible;
            var presentation = SkillMarkdownPresentation.Parse(_selectedSkill.DirectoryName, _originalManifest);
            ReviewMarkdownRenderer.Render(PreviewMarkdownBlock, presentation.Body, subduedSeparators: true, copySourceText: _originalManifest);
            return;
        }
        if (entry.IsDirectory) return;
        if (ProjectFileAccessPolicy.IsTextFile(entry.Name))
        {
            try
            {
                var content = await _skillStore.ReadTextFileAsync(skill, entry.RelativePath);
                if (resourceVersion != _resourceVersion || !ReferenceEquals(skill, _selectedSkill)) return;
                PreviewTitle.Text = entry.RelativePath;
                PreviewMarkdownBlock.Visibility = Visibility.Collapsed;
                PreviewTextBox.Visibility = Visibility.Visible;
                PreviewTextBox.Text = content;
            }
            catch (Exception exception) { ShowStatus(exception.Message, InfoBarSeverity.Warning); }
            return;
        }
        if (resourceVersion != _resourceVersion || !ReferenceEquals(skill, _selectedSkill)) return;
        PreviewTitle.Text = entry.RelativePath;
        PreviewMarkdownBlock.Visibility = Visibility.Collapsed;
        PreviewTextBox.Visibility = Visibility.Visible;
        PreviewTextBox.Text = ProjectFileAccessPolicy.CanOpenExternally(entry.Name)
            ? "此文件类型不支持内嵌预览。点击“使用默认应用打开”后，Windows 会将其交给关联程序。"
            : "此文件类型不支持内嵌预览或系统打开。";
        OpenResourceButton.Visibility = ProjectFileAccessPolicy.CanOpenExternally(entry.Name)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void OpenResourceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedSkill is null || ResourceSelector.SelectedItem is not SkillFileEntry { IsDirectory: false } entry) return;
        try
        {
            var path = await _skillStore.ResolveExternalResourcePathAsync(_selectedSkill, entry.RelativePath);
            var message = await _shellService.OpenFileAsync(path, entry.Name);
            ShowStatus(message ?? $"已请求使用系统默认应用打开 {entry.Name}。", message is null ? InfoBarSeverity.Informational : InfoBarSeverity.Warning);
        }
        catch (Exception exception) { ShowStatus("无法安全打开该技能资源：" + exception.Message, InfoBarSeverity.Warning); }
    }

    private async void CodexEnablementSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updatingSelection || _selectedSkill is null || _configSnapshot is null || !_selectedSkill.IsValid) return;
        CodexEnablementSwitch.IsEnabled = false;
        try
        {
            _configSnapshot = await _configStore.SetEnabledAsync(_selectedSkill.DirectoryPath,
                Path.Combine(_selectedSkill.DirectoryPath, "SKILL.md"), CodexEnablementSwitch.IsOn, _configSnapshot.Hash);
            _allSkills = await _skillStore.ListAsync(_configSnapshot.Text);
            var selected = _allSkills.FirstOrDefault(item => string.Equals(item.DirectoryPath, _selectedSkill.DirectoryPath, StringComparison.OrdinalIgnoreCase));
            ApplySearchFilter();
            _updatingSelection = true;
            SkillsList.SelectedItem = selected;
            _updatingSelection = false;
            await SelectSkillAsync(selected);
            ShowStatus("Codex 启停配置已保存。重启 Codex 后检查技能清单。", InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowStatus("没有更改技能文件；Codex 配置更新失败：" + exception.Message, InfoBarSeverity.Error);
            await RefreshAsync();
        }
    }

    private void EditButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedSkill is not { IsValid: true }) return;
        EditorTextBox.Text = _originalManifest;
        SetEditing(true);
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        SaveButton.IsEnabled = false;
        await SaveCurrentManifestAsync();
        SaveButton.IsEnabled = true;
    }

    internal async Task<bool> SaveCurrentManifestAsync()
    {
        var skill = _selectedSkill;
        if (skill is null || !skill.IsValid) return false;
        try
        {
            var updated = await _skillStore.SaveManifestAsync(skill, EditorTextBox.Text, skill.ManifestHash);
            _originalManifest = await _skillStore.ReadManifestAsync(updated);
            var selected = updated with { CodexStatus = skill.CodexStatus, CodexEnabled = skill.CodexEnabled };
            _allSkills = _allSkills.Select(item => item.DirectoryPath == updated.DirectoryPath ? selected : item).ToArray();
            _updatingSelection = true;
            try
            {
                ApplySearchFilter();
                SkillsList.SelectedItem = selected;
            }
            finally { _updatingSelection = false; }
            SetEditing(false);
            await SelectSkillAsync(selected);
            ShowStatus("SKILL.md 已保存。Codex 会重新读取已保存的技能文件。", InfoBarSeverity.Success);
            return true;
        }
        catch (Exception exception)
        {
            ShowStatus("保存失败；编辑内容仍保留在页面中：" + exception.Message, InfoBarSeverity.Error);
            return false;
        }
    }

    private async void CancelEditButton_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmLeaveEditorAsync()) return;
        SetEditing(false);
        EditorTextBox.Text = _originalManifest;
    }

    private async Task<bool> ConfirmLeaveEditorAsync()
    {
        if (!_editing || string.Equals(EditorTextBox.Text, _originalManifest, StringComparison.Ordinal)) return true;
        var dialog = new ContentDialog
        {
            Title = "SKILL.md 有未保存的修改",
            Content = "保存当前修改，或放弃修改后继续。",
            PrimaryButtonText = "保存并继续",
            SecondaryButtonText = "放弃修改",
            CloseButtonText = "继续编辑",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary) return await SaveCurrentManifestAsync();
        return result == ContentDialogResult.Secondary;
    }

    private void SetEditing(bool editing)
    {
        _editing = editing;
        EditorTextBox.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        PreviewSurface.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
        PreviewScroll.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
        EditButton.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
        SaveButton.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        CancelEditButton.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        CodexEnablementSwitch.IsEnabled = !editing && _selectedSkill?.IsValid == true && _configSnapshot is not null &&
            _selectedSkill.CodexStatus is CodexSkillEnablementStatus.Enabled or CodexSkillEnablementStatus.Disabled or CodexSkillEnablementStatus.Unconfigured;
    }

    private async void NewButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editing && !await ConfirmLeaveEditorAsync()) return;
        var name = new TextBox { PlaceholderText = "例如 code-review", MaxLength = 64 };
        var description = new TextBox { PlaceholderText = "说明技能何时使用以及它做什么", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 92 };
        var body = new StackPanel { Spacing = 8, Children = { new TextBlock { Text = "目录名称会作为 Agent Skill 的 name；使用小写字母、数字和连字符。", TextWrapping = TextWrapping.Wrap }, name, description } };
        var dialog = new ContentDialog { Title = "新建技能", Content = body, PrimaryButtonText = "创建", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary, XamlRoot = XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            var created = await _skillStore.CreateAsync(name.Text, description.Text);
            await RefreshAsync();
            SkillsList.SelectedItem = _allSkills.FirstOrDefault(item => item.DirectoryPath == created.DirectoryPath);
            ShowStatus("技能目录和最小 SKILL.md 已创建。", InfoBarSeverity.Success);
        }
        catch (Exception exception) { ShowStatus("创建失败：" + exception.Message, InfoBarSeverity.Error); }
    }

    private async void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editing && !await ConfirmLeaveEditorAsync()) return;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, ((App)Application.Current).MainWindowHandle);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;
            var imported = await _skillStore.ImportAsync(folder.Path);
            await RefreshAsync();
            SkillsList.SelectedItem = _allSkills.FirstOrDefault(item => item.DirectoryPath == imported.DirectoryPath);
            ShowStatus($"已导入技能 {imported.Title}。", InfoBarSeverity.Success);
        }
        catch (Exception exception) { ShowStatus("导入失败；现有技能未被覆盖：" + exception.Message, InfoBarSeverity.Error); }
    }

    private async void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedSkill is null) return;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, ((App)Application.Current).MainWindowHandle);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;
            await _skillStore.ExportAsync(_selectedSkill, folder.Path);
            ShowStatus($"技能已导出到 {Path.Combine(folder.Path, _selectedSkill.DirectoryName)}。", InfoBarSeverity.Success);
        }
        catch (Exception exception) { ShowStatus("导出失败：" + exception.Message, InfoBarSeverity.Error); }
    }

    private async void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedSkill is null || (_editing && !await ConfirmLeaveEditorAsync())) return;
        var dialog = new ContentDialog
        {
            Title = "将技能移至 Windows 回收站？",
            Content = _selectedSkill.DirectoryPath,
            PrimaryButtonText = "移至回收站",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            var deleted = _selectedSkill.Title;
            await _skillStore.DeleteAsync(_selectedSkill);
            await RefreshAsync();
            ShowStatus($"{deleted} 已移至 Windows 回收站。", InfoBarSeverity.Success);
        }
        catch (Exception exception) { ShowStatus("删除失败；原技能目录仍保留：" + exception.Message, InfoBarSeverity.Error); }
    }

    private async void OpenRootButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var root = _skillStore.PrepareRootForUserAction();
            if (!Directory.Exists(root)) Directory.CreateDirectory(root);
            await Launcher.LaunchFolderAsync(await Windows.Storage.StorageFolder.GetFolderFromPathAsync(root));
        }
        catch (Exception exception) { ShowStatus("无法打开技能目录：" + exception.Message, InfoBarSeverity.Error); }
    }

    private void ShowStatus(string message, InfoBarSeverity severity)
    {
        StatusBar.Message = message;
        StatusBar.Severity = severity;
        StatusBar.IsOpen = true;
    }
}
