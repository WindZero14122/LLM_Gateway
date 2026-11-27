using System.Collections.ObjectModel;
using System.Diagnostics;
using LLMGateway.App.Markdown;
using LLMGateway.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.System;

namespace LLMGateway.App;

public sealed partial class SkillsPage : Page
{
    private const double CompactHeaderThreshold = 540;
    private const double CompactFilterBarThreshold = 660;
    private const double CompactFilterWrapThreshold = 420;
    private const double CompactDetailThreshold = 660;

    private readonly LocalSkillStore _skillStore = new();
    private readonly CodexSkillConfigFileStore _configStore = new();
    private readonly ProjectFileShellService _shellService = new();
    private readonly ObservableCollection<SkillCardViewModel> _catalogCards = new();

    private IReadOnlyList<SkillListItem> _allSkills = Array.Empty<SkillListItem>();
    private IReadOnlyList<SkillResourceItemViewModel> _resourceRows = Array.Empty<SkillResourceItemViewModel>();
    private IReadOnlyList<SkillResourceItemViewModel> _selectableResourceRows = Array.Empty<SkillResourceItemViewModel>();
    private SkillListItem? _selectedSkill;
    private SkillResourceItemViewModel? _selectedResource;
    private CodexSkillConfigSnapshot? _configSnapshot;
    private string _originalManifest = string.Empty;
    private string _editorBaselineText = string.Empty;
    private string _previewCopyText = string.Empty;

    private bool _isDetailView;
    private bool _initialized;
    private bool _editing;
    private bool _updatingFilter;
    private bool _updatingSelection;
    private bool _restoringResourceSelection;
    private bool _codexToggleInFlight;
    private bool _pageLoaded;
    private bool _dialogOpen;
    private int _selectionVersion;
    private int _resourceVersion;
    private SkillFilterKind _activeFilter = SkillFilterKind.All;

    private bool _layoutUpdateScheduled;
    private double _requestedPageWidth;
    private double _requestedGridWidth;
    private double _appliedGridItemWidth;
    private bool? _appliedCompactHeader;
    private bool? _appliedCompactFilterBar;
    private bool? _appliedCompactFilterWrap;
    private bool? _appliedCompactDetail;
    private ItemsWrapGrid? _skillsWrapGrid;

    public SkillsPage()
    {
        InitializeComponent();
        _initialized = true;
        // XAML initializes properties before later named controls exist; wire interactive filter events afterward.
        FilterCombo.SelectedIndex = 0;
        SearchBox.TextChanged += SearchBox_TextChanged;
        FilterBar.SelectionChanged += FilterBar_SelectionChanged;
        FilterCombo.SelectionChanged += FilterCombo_SelectionChanged;
        SkillsGrid.ItemsSource = _catalogCards;
        SkillRootText.Text = _skillStore.SkillRootPath;
        ActualThemeChanged += Page_ActualThemeChanged;
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        if (_pageLoaded) return;
        _pageLoaded = true;
        await RefreshAsync();
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        _layoutUpdateScheduled = false;
    }

    private void Page_ActualThemeChanged(FrameworkElement sender, object args)
    {
        RebuildCatalogCards();
        if (_selectedSkill is not null)
        {
            UpdateDetailStatusVisuals(_selectedSkill);
        }
        if (_editing)
        {
            UpdateEditorValidation();
        }
    }

    public async Task RefreshFromNavigationAsync()
    {
        if (_editing) return;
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
            catch
            {
                _allSkills = Array.Empty<SkillListItem>();
            }
            ShowStatus("读取技能或 Codex 配置失败：" + exception.Message, InfoBarSeverity.Error);
        }

        UpdateFilterCounts();
        RebuildCatalogCards();

        if (_isDetailView && priorPath is not null)
        {
            var next = _allSkills.FirstOrDefault(item => string.Equals(item.DirectoryPath, priorPath, StringComparison.OrdinalIgnoreCase));
            if (next is not null)
            {
                await LoadDetailAsync(next);
            }
            else
            {
                SetDetailViewMode(false);
                _selectedSkill = null;
            }
        }
    }

    private void UpdateFilterCounts()
    {
        var counts = SkillPagePresentation.CountFilters(_allSkills);
        SkillCountText.Text = counts.All.ToString();
        FilterAllItem.Text = $"全部 ({counts.All})";
        FilterEnabledItem.Text = $"已启用 ({counts.Enabled})";
        FilterDisabledItem.Text = $"已禁用 ({counts.Disabled})";
        FilterAttentionItem.Text = $"存在问题 ({counts.Attention})";
    }

    private void RebuildCatalogCards()
    {
        var query = SearchBox.Text;
        var matches = SkillPagePresentation.FilterSkills(_allSkills, _activeFilter, query);
        _catalogCards.Clear();
        foreach (var item in matches)
        {
            _catalogCards.Add(CreateCardViewModel(item));
        }

        UpdateCatalogEmptyState(matches.Count);
        UpdateSkillCountDisplay(matches.Count);
    }

    private void UpdateSkillCountDisplay(int visibleCount)
    {
        var total = _allSkills.Count;
        var hasFilter = _activeFilter != SkillFilterKind.All || !string.IsNullOrWhiteSpace(SearchBox.Text);
        SkillCountText.Text = hasFilter ? $"{visibleCount} / {total}" : total.ToString();
    }

    private void UpdateCatalogEmptyState(int visibleCount)
    {
        if (visibleCount > 0)
        {
            CatalogEmptyPanel.Visibility = Visibility.Collapsed;
            SkillsGrid.Visibility = Visibility.Visible;
            return;
        }

        SkillsGrid.Visibility = Visibility.Collapsed;
        CatalogEmptyPanel.Visibility = Visibility.Visible;
        if (_allSkills.Count == 0)
        {
            CatalogEmptyIcon.Glyph = "\uE8A5";
            CatalogEmptyTitle.Text = "还没有用户级技能";
            CatalogEmptyHint.Text = $"技能存放在 {_skillStore.SkillRootPath}，每个技能包含带 YAML front matter 的 SKILL.md。";
            CatalogEmptyNewButton.Visibility = Visibility.Visible;
            CatalogEmptyImportButton.Visibility = Visibility.Visible;
            CatalogResetFilterButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            CatalogEmptyIcon.Glyph = "\uE721";
            CatalogEmptyTitle.Text = "没有找到匹配的技能";
            CatalogEmptyHint.Text = "尝试调整搜索关键词，或切换到其他状态筛选。";
            CatalogEmptyNewButton.Visibility = Visibility.Collapsed;
            CatalogEmptyImportButton.Visibility = Visibility.Collapsed;
            CatalogResetFilterButton.Visibility = Visibility.Visible;
        }
    }

    private SkillCardViewModel CreateCardViewModel(SkillListItem item)
    {
        var kind = SkillPagePresentation.ClassifyStatus(item);
        var visuals = ResolveBadgeVisuals(kind);
        var cardWidth = SkillPagePresentation.CalculateGridCardWidth(GetCatalogGridAvailableWidth());
        return new SkillCardViewModel(item, _configSnapshot is not null, "暂无技能说明。", visuals, cardWidth);
    }

    private SkillBadgeVisuals ResolveBadgeVisuals(SkillStatusKind kind) => kind switch
    {
        SkillStatusKind.Enabled => new(
            ResolveThemeBrush("SystemFillColorSuccessBackgroundBrush", "LayerFillColorDefaultBrush"),
            ResolveThemeBrush("SystemFillColorSuccessBrush", "TextFillColorPrimaryBrush"),
            ResolveThemeBrush("SystemFillColorSuccessBrush", "AccentFillColorDefaultBrush")),
        SkillStatusKind.Warning => new(
            ResolveThemeBrush("SystemFillColorCautionBackgroundBrush", "LayerFillColorDefaultBrush"),
            ResolveThemeBrush("SystemFillColorCautionBrush", "TextFillColorPrimaryBrush"),
            ResolveThemeBrush("SystemFillColorCautionBrush", "AccentFillColorDefaultBrush")),
        SkillStatusKind.Error => new(
            ResolveThemeBrush("SystemFillColorCriticalBackgroundBrush", "LayerFillColorDefaultBrush"),
            ResolveThemeBrush("SystemFillColorCriticalBrush", "TextFillColorPrimaryBrush"),
            ResolveThemeBrush("SystemFillColorCriticalBrush", "AccentFillColorDefaultBrush")),
        SkillStatusKind.Disabled => new(
            ResolveThemeBrush("LayerFillColorDefaultBrush", "CardBackgroundFillColorSecondaryBrush"),
            ResolveThemeBrush("TextFillColorSecondaryBrush", "TextFillColorPrimaryBrush"),
            ResolveThemeBrush("TextFillColorTertiaryBrush", "TextFillColorSecondaryBrush")),
        _ => new(
            ResolveThemeBrush("LayerFillColorDefaultBrush", "CardBackgroundFillColorSecondaryBrush"),
            ResolveThemeBrush("TextFillColorPrimaryBrush", "TextFillColorSecondaryBrush"),
            ResolveThemeBrush("AccentFillColorDefaultBrush", "TextFillColorSecondaryBrush")),
    };

    private Brush ResolveThemeBrush(string primaryKey, string fallbackKey)
    {
        if (Resources.TryGetValue(primaryKey, out var local) && local is Brush localBrush) return localBrush;
        if (Application.Current?.Resources.TryGetValue(primaryKey, out var app) == true && app is Brush appBrush) return appBrush;
        if (Application.Current?.Resources.TryGetValue(fallbackKey, out var fallback) == true && fallback is Brush fallbackBrush) return fallbackBrush;
        return (Brush)Application.Current!.Resources["TextFillColorPrimaryBrush"];
    }

    private double GetCatalogGridAvailableWidth()
    {
        var width = CatalogView.ActualWidth > 0 ? CatalogView.ActualWidth : PageRoot.ActualWidth;
        return width > 0 ? width : 960;
    }

    // ==================== Responsive Layout ====================

    private void PageRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_initialized) return;
        if (e.NewSize.Width > 0)
        {
            _requestedPageWidth = e.NewSize.Width;
        }
        ScheduleLayoutUpdate();
    }

    private void SkillsWrapGrid_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _skillsWrapGrid = sender as ItemsWrapGrid;
        _appliedGridItemWidth = 0;
        ScheduleLayoutUpdate();
    }

    private void SkillsGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_initialized) return;
        if (e.NewSize.Width > 0)
        {
            _requestedGridWidth = e.NewSize.Width;
            ScheduleLayoutUpdate();
        }
    }

    private void ScheduleLayoutUpdate()
    {
        if (_layoutUpdateScheduled) return;
        _layoutUpdateScheduled = true;
        if (!DispatcherQueue.TryEnqueue(CommitResponsiveLayout))
            _layoutUpdateScheduled = false;
    }

    private void CommitResponsiveLayout()
    {
        _layoutUpdateScheduled = false;
        try
        {
            var pageWidth = PageRoot.ActualWidth > 0 ? PageRoot.ActualWidth : _requestedPageWidth;
            if (pageWidth > 0)
            {
                var compactHeader = pageWidth < CompactHeaderThreshold;
                if (_appliedCompactHeader != compactHeader)
                {
                    CatalogHeaderGrid.ColumnDefinitions[1].Width = compactHeader ? new GridLength(0) : GridLength.Auto;
                    Grid.SetRow(CatalogHeaderActions, compactHeader ? 1 : 0);
                    Grid.SetColumn(CatalogHeaderActions, compactHeader ? 0 : 1);
                    CatalogHeaderActions.HorizontalAlignment = compactHeader ? HorizontalAlignment.Left : HorizontalAlignment.Right;
                    _appliedCompactHeader = compactHeader;
                }

                var compactFilterBar = pageWidth < CompactFilterBarThreshold;
                if (_appliedCompactFilterBar != compactFilterBar)
                {
                    FilterBar.Visibility = compactFilterBar ? Visibility.Collapsed : Visibility.Visible;
                    FilterCombo.Visibility = compactFilterBar ? Visibility.Visible : Visibility.Collapsed;
                    _appliedCompactFilterBar = compactFilterBar;
                }

                var compactFilterWrap = pageWidth < CompactFilterWrapThreshold;
                if (_appliedCompactFilterWrap != compactFilterWrap)
                {
                    CatalogToolbarGrid.ColumnDefinitions[1].Width = compactFilterWrap ? new GridLength(0) : GridLength.Auto;
                    Grid.SetRow(FilterControlsPanel, compactFilterWrap ? 1 : 0);
                    Grid.SetColumn(FilterControlsPanel, compactFilterWrap ? 0 : 1);
                    Grid.SetRow(CatalogHintText, compactFilterWrap ? 2 : 1);
                    _appliedCompactFilterWrap = compactFilterWrap;
                }

                var compactDetail = pageWidth < CompactDetailThreshold;
                if (_appliedCompactDetail != compactDetail)
                {
                    DetailHeaderGrid.ColumnDefinitions[1].Width = compactDetail ? new GridLength(0) : GridLength.Auto;
                    Grid.SetRow(DetailActionsPanel, compactDetail ? 1 : 0);
                    Grid.SetColumn(DetailActionsPanel, compactDetail ? 0 : 1);
                    DetailActionsPanel.HorizontalAlignment = compactDetail ? HorizontalAlignment.Left : HorizontalAlignment.Right;
                    UpdateDetailActionButtonsVisibility();

                    DetailSummaryGrid.ColumnDefinitions[1].Width = compactDetail ? new GridLength(0) : GridLength.Auto;
                    Grid.SetRow(CodexConfigCard, compactDetail ? 1 : 0);
                    Grid.SetColumn(CodexConfigCard, compactDetail ? 0 : 1);
                    CodexConfigCard.MinWidth = compactDetail ? 0 : 270;
                    CodexConfigCard.HorizontalAlignment = compactDetail ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;

                    BrowseWorkspace.ColumnDefinitions[0].Width = compactDetail ? new GridLength(0) : new GridLength(260);
                    FilesSidebarCard.Visibility = compactDetail ? Visibility.Collapsed : Visibility.Visible;
                    CompactResourceBar.Visibility = compactDetail ? Visibility.Visible : Visibility.Collapsed;
                    Grid.SetColumn(PreviewCard, compactDetail ? 0 : 1);
                    Grid.SetColumnSpan(PreviewCard, compactDetail ? 2 : 1);

                    _appliedCompactDetail = compactDetail;
                }
            }

            var wrapGrid = _skillsWrapGrid ?? SkillsGrid.ItemsPanelRoot as ItemsWrapGrid;
            var gridWidth = SkillsGrid.ActualWidth > 0 ? SkillsGrid.ActualWidth : _requestedGridWidth;
            if (gridWidth > 0 && wrapGrid is not null)
            {
                var columns = SkillPagePresentation.CalculateGridColumns(gridWidth);
                var slotWidth = SkillPagePresentation.CalculateGridSlotWidth(gridWidth);
                if (Math.Abs(_appliedGridItemWidth - slotWidth) >= 1 || wrapGrid.MaximumRowsOrColumns != columns)
                {
                    wrapGrid.MaximumRowsOrColumns = columns;
                    wrapGrid.ItemWidth = slotWidth;
                    _appliedGridItemWidth = slotWidth;
                }
            }
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"技能页面响应式布局更新失败: {exception.Message}");
        }
    }

    // ==================== Search & Filter ====================

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_initialized) return;
        RebuildCatalogCards();
    }

    private void FilterBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_initialized || _updatingFilter || sender.SelectedItem is not SelectorBarItem item) return;
        var next = (item.Tag as string) switch
        {
            "enabled" => SkillFilterKind.Enabled,
            "disabled" => SkillFilterKind.Disabled,
            "attention" => SkillFilterKind.Attention,
            _ => SkillFilterKind.All,
        };
        SetActiveFilter(next);
    }

    private void FilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _updatingFilter) return;
        var next = FilterCombo.SelectedIndex switch
        {
            1 => SkillFilterKind.Enabled,
            2 => SkillFilterKind.Disabled,
            3 => SkillFilterKind.Attention,
            _ => SkillFilterKind.All,
        };
        SetActiveFilter(next);
    }

    private void SetActiveFilter(SkillFilterKind filter)
    {
        _activeFilter = filter;
        _updatingFilter = true;
        try
        {
            FilterCombo.SelectedIndex = (int)filter;
            FilterBar.SelectedItem = filter switch
            {
                SkillFilterKind.Enabled => FilterEnabledItem,
                SkillFilterKind.Disabled => FilterDisabledItem,
                SkillFilterKind.Attention => FilterAttentionItem,
                _ => FilterAllItem,
            };
        }
        finally
        {
            _updatingFilter = false;
        }
        RebuildCatalogCards();
    }

    private void ResetFiltersButton_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = string.Empty;
        SetActiveFilter(SkillFilterKind.All);
    }

    // ==================== Navigation (Level 1 <-> Level 2) ====================

    private void SetDetailViewMode(bool isDetail)
    {
        _isDetailView = isDetail;
        CatalogHeaderGrid.Visibility = isDetail ? Visibility.Collapsed : Visibility.Visible;
        CatalogView.Visibility = isDetail ? Visibility.Collapsed : Visibility.Visible;
        DetailHeaderGrid.Visibility = isDetail ? Visibility.Visible : Visibility.Collapsed;
        DetailView.Visibility = isDetail ? Visibility.Visible : Visibility.Collapsed;
        if (!isDetail)
        {
            ScheduleLayoutUpdate();
        }
    }

    private async void SkillsGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not SkillCardViewModel card) return;
        await OpenSkillDetailAsync(card.Item);
    }

    internal async Task OpenSkillDetailAsync(SkillListItem skill)
    {
        var current = _allSkills.FirstOrDefault(item => string.Equals(item.DirectoryPath, skill.DirectoryPath, StringComparison.OrdinalIgnoreCase)) ?? skill;
        SetEditing(false);
        SetDetailViewMode(true);
        await LoadDetailAsync(current);
    }

    private async void BackToCatalogButton_Click(object sender, RoutedEventArgs e)
    {
        await NavigateBackToCatalogAsync();
    }

    internal async Task NavigateBackToCatalogAsync()
    {
        if (!_isDetailView) return;
        if (_editing && !await ConfirmLeaveEditorAsync()) return;
        SetEditing(false);
        _selectedSkill = null;
        _selectedResource = null;
        SetDetailViewMode(false);
    }

    private async void PageRoot_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_dialogOpen) return;
        if (e.Key == VirtualKey.Escape && _isDetailView && !_editing)
        {
            e.Handled = true;
            await NavigateBackToCatalogAsync();
        }
    }

    private async Task LoadDetailAsync(SkillListItem skill)
    {
        var version = ++_selectionVersion;
        _selectedSkill = skill;
        _selectedResource = null;
        _previewCopyText = string.Empty;

        SkillTitleText.Text = skill.Title;
        SkillDescriptionText.Text = string.IsNullOrWhiteSpace(skill.Description) ? "暂无技能说明。" : skill.Description;
        SkillPathText.Text = skill.DirectoryPath;
        EditButton.IsEnabled = skill.CanEditManifest;
        UpdateDetailStatusVisuals(skill);
        UpdateDetailDiagnosticBanner(skill);
        UpdateDetailCodexControls(skill);

        try
        {
            string? manifest = null;
            if (skill.CanEditManifest)
            {
                manifest = await _skillStore.ReadManifestAsync(skill);
                if (version != _selectionVersion) return;
                _originalManifest = manifest;

                var presentation = SkillMarkdownPresentation.Parse(skill.DirectoryName, manifest);
                if (!string.IsNullOrWhiteSpace(presentation.Name))
                {
                    SkillTitleText.Text = skill.DisplayName ?? presentation.Name;
                }
                if (!string.IsNullOrWhiteSpace(presentation.Description))
                {
                    SkillDescriptionText.Text = skill.DisplayName is not null && !string.IsNullOrWhiteSpace(skill.Description)
                        ? skill.Description
                        : presentation.Description;
                }
                ApplyVersionBadge(presentation.Version ?? skill.Version);
            }
            else
            {
                _originalManifest = string.Empty;
                ApplyVersionBadge(skill.Version);
            }

            var files = await _skillStore.ListFilesAsync(skill);
            if (version != _selectionVersion) return;

            var fileCount = files.Count(static entry => !entry.IsDirectory);
            SkillResourceCountText.Text = $"共 {fileCount} 个文件";
            FilesSidebarCountText.Text = fileCount.ToString();

            var builtRows = SkillPagePresentation.BuildResourceRows(files)
                .Select(static row => new SkillResourceItemViewModel(row))
                .ToArray();
            _resourceRows = builtRows;
            _selectableResourceRows = builtRows.Where(static row => row.IsSelectable).ToArray();

            SkillResourceItemViewModel? initial;
            _updatingSelection = true;
            try
            {
                FilesList.ItemsSource = _resourceRows;
                ResourceSelector.ItemsSource = _selectableResourceRows;

                initial = _selectableResourceRows.FirstOrDefault(static row => row.Row.IsManifest)
                    ?? _selectableResourceRows.FirstOrDefault();
                FilesList.SelectedItem = initial;
                ResourceSelector.SelectedItem = initial;
                _selectedResource = initial;
            }
            finally
            {
                _updatingSelection = false;
            }

            if (initial is not null)
            {
                await RenderResourcePreviewAsync(skill, initial);
            }
            else
            {
                ShowEmptyOrErrorPreview(skill);
            }
        }
        catch (Exception exception)
        {
            if (version != _selectionVersion) return;
            _resourceRows = Array.Empty<SkillResourceItemViewModel>();
            _selectableResourceRows = Array.Empty<SkillResourceItemViewModel>();
            FilesList.ItemsSource = null;
            ResourceSelector.ItemsSource = null;
            ShowUnsupportedPreview("SKILL.md", skill.Error ?? exception.Message, ProjectFileVisuals.UnavailableGlyph, canOpenExternally: false);
        }
    }

    private void ApplyVersionBadge(string? version)
    {
        var formatted = SkillPagePresentation.FormatVersionBadge(version);
        if (string.IsNullOrEmpty(formatted))
        {
            SkillVersionText.Text = string.Empty;
            SkillVersionBadge.Visibility = Visibility.Collapsed;
        }
        else
        {
            SkillVersionText.Text = formatted;
            SkillVersionBadge.Visibility = Visibility.Visible;
        }
    }

    private void UpdateDetailStatusVisuals(SkillListItem skill)
    {
        var kind = SkillPagePresentation.ClassifyStatus(skill);
        var visuals = ResolveBadgeVisuals(kind);
        DetailStatusBadge.Background = visuals.Background;
        DetailStatusIcon.Glyph = SkillPagePresentation.ResolveStatusGlyph(kind);
        DetailStatusIcon.Foreground = visuals.Foreground;
        DetailStatusText.Text = skill.ShortStatusBadge;
        DetailStatusText.Foreground = visuals.Foreground;
    }

    private void UpdateDetailDiagnosticBanner(SkillListItem skill)
    {
        if (!skill.IsValid)
        {
            DetailDiagnosticBar.Severity = InfoBarSeverity.Error;
            DetailDiagnosticBar.Title = "技能清单存在问题";
            DetailDiagnosticBar.Message = skill.CanEditManifest
                ? $"{skill.Error} 可直接点击右上角“编辑 SKILL.md”进行修复。"
                : (skill.Error ?? "缺少或无法读取 SKILL.md。");
            DetailDiagnosticBar.IsOpen = true;
            return;
        }

        if (!skill.DirectoryNameMatches)
        {
            DetailDiagnosticBar.Severity = InfoBarSeverity.Warning;
            DetailDiagnosticBar.Title = "目录名与技能名称不一致";
            DetailDiagnosticBar.Message = $"文件夹名为“{skill.DirectoryName}”，但 SKILL.md 中的 name 为“{skill.Name}”。请调整文件夹名或编辑 front matter 保持一致。";
            DetailDiagnosticBar.IsOpen = true;
            return;
        }

        if (_configSnapshot is null || skill.CodexStatus is CodexSkillEnablementStatus.Conflict or CodexSkillEnablementStatus.InvalidConfiguration)
        {
            DetailDiagnosticBar.Severity = InfoBarSeverity.Warning;
            DetailDiagnosticBar.Title = "Codex 配置需要注意";
            DetailDiagnosticBar.Message = skill.ResolveCodexStatusText(_configSnapshot is not null);
            DetailDiagnosticBar.IsOpen = true;
            return;
        }

        DetailDiagnosticBar.IsOpen = false;
    }

    private void UpdateDetailCodexControls(SkillListItem skill)
    {
        _updatingSelection = true;
        try
        {
            CodexEnablementSwitch.IsOn = skill.CodexEnabled == true;
            CodexEnablementSwitch.IsEnabled = !_editing && skill.IsValid && _configSnapshot is not null &&
                skill.CodexStatus is CodexSkillEnablementStatus.Enabled or CodexSkillEnablementStatus.Disabled or CodexSkillEnablementStatus.Unconfigured;
            CodexStatusText.Text = skill.ResolveCodexStatusText(_configSnapshot is not null);
        }
        finally
        {
            _updatingSelection = false;
        }
    }

    // ==================== Resource List & Preview ====================

    private void FilesList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is SkillResourceItemViewModel row)
        {
            args.ItemContainer.IsEnabled = row.IsSelectable;
            args.ItemContainer.IsHitTestVisible = row.IsSelectable;
        }
    }

    private async void FilesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingSelection || _restoringResourceSelection || _selectedSkill is null) return;
        if (FilesList.SelectedItem is not SkillResourceItemViewModel row) return;

        if (!row.IsSelectable)
        {
            _restoringResourceSelection = true;
            try
            {
                FilesList.SelectedItem = _selectedResource;
            }
            finally
            {
                _restoringResourceSelection = false;
            }
            return;
        }

        _selectedResource = row;
        _updatingSelection = true;
        try
        {
            ResourceSelector.SelectedItem = row;
        }
        finally
        {
            _updatingSelection = false;
        }
        await RenderResourcePreviewAsync(_selectedSkill, row);
    }

    private async void ResourceSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingSelection || _restoringResourceSelection || _selectedSkill is null) return;
        if (ResourceSelector.SelectedItem is not SkillResourceItemViewModel row || !row.IsSelectable) return;

        _selectedResource = row;
        _updatingSelection = true;
        try
        {
            FilesList.SelectedItem = row;
        }
        finally
        {
            _updatingSelection = false;
        }
        await RenderResourcePreviewAsync(_selectedSkill, row);
    }

    private async Task RenderResourcePreviewAsync(SkillListItem skill, SkillResourceItemViewModel resource)
    {
        var resourceVersion = ++_resourceVersion;
        var entry = resource.Entry;

        PreviewFileIcon.Glyph = resource.Glyph;
        PreviewTitle.Text = entry.RelativePath;
        PreviewFileSizeText.Text = resource.SizeText;
        OpenResourceButton.Visibility = Visibility.Collapsed;
        CopyPreviewContentButton.Visibility = Visibility.Collapsed;
        _previewCopyText = string.Empty;

        if (resource.Row.IsManifest)
        {
            if (skill.IsValid)
            {
                var presentation = SkillMarkdownPresentation.Parse(skill.DirectoryName, _originalManifest);
                ShowMarkdownPreview(presentation.Body, _originalManifest);
            }
            else
            {
                ShowTextPreview(_originalManifest);
            }
            return;
        }

        if (ProjectFileAccessPolicy.IsTextFile(entry.Name))
        {
            try
            {
                var content = await _skillStore.ReadTextFileAsync(skill, entry.RelativePath);
                if (resourceVersion != _resourceVersion || !ReferenceEquals(skill, _selectedSkill)) return;

                if (ProjectFileAccessPolicy.IsMarkdownFile(entry.Name))
                {
                    ShowMarkdownPreview(content, content);
                }
                else
                {
                    ShowTextPreview(content);
                }
            }
            catch (Exception exception)
            {
                if (resourceVersion != _resourceVersion || !ReferenceEquals(skill, _selectedSkill)) return;
                ShowUnsupportedPreview(entry.RelativePath, exception.Message, ProjectFileVisuals.UnavailableGlyph, canOpenExternally: false);
            }
            return;
        }

        var canOpen = ProjectFileAccessPolicy.CanOpenExternally(entry.Name);
        var hint = canOpen
            ? "此文件类型不支持直接在技能工作台内预览，可点击“使用默认应用打开”。"
            : "出于安全边界限制，网关不会直接执行或预览此类型文件；如需查看请在资源管理器中定位。";
        ShowUnsupportedPreview(entry.RelativePath, hint, resource.Glyph, canOpen);
    }

    private void ShowMarkdownPreview(string markdownBody, string copySourceText)
    {
        PreviewUnsupportedPanel.Visibility = Visibility.Collapsed;
        PreviewScroll.Visibility = Visibility.Visible;
        PreviewTextBlock.Visibility = Visibility.Collapsed;
        PreviewMarkdownHost.Visibility = Visibility.Visible;

        ReviewMarkdownRenderer.Render(
            PreviewMarkdownBlock,
            markdownBody,
            subduedSeparators: true,
            copySourceText: copySourceText);

        _previewCopyText = copySourceText;
        CopyPreviewContentButton.Visibility = string.IsNullOrEmpty(copySourceText) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowTextPreview(string content)
    {
        PreviewUnsupportedPanel.Visibility = Visibility.Collapsed;
        PreviewScroll.Visibility = Visibility.Visible;
        PreviewMarkdownHost.Visibility = Visibility.Collapsed;
        PreviewTextBlock.Visibility = Visibility.Visible;
        PreviewTextBlock.Text = content;

        _previewCopyText = content;
        CopyPreviewContentButton.Visibility = string.IsNullOrEmpty(content) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowEmptyOrErrorPreview(SkillListItem skill)
    {
        PreviewFileIcon.Glyph = ProjectFileVisuals.UnavailableGlyph;
        PreviewTitle.Text = "SKILL.md";
        PreviewFileSizeText.Text = string.Empty;
        CopyPreviewContentButton.Visibility = Visibility.Collapsed;
        OpenResourceButton.Visibility = Visibility.Collapsed;
        ShowUnsupportedPreview("缺少 SKILL.md", skill.Error ?? "技能目录中没有可预览的文件。", ProjectFileVisuals.UnavailableGlyph, canOpenExternally: false);
    }

    private void ShowUnsupportedPreview(string title, string hint, string glyph, bool canOpenExternally)
    {
        PreviewScroll.Visibility = Visibility.Collapsed;
        PreviewMarkdownHost.Visibility = Visibility.Collapsed;
        PreviewTextBlock.Visibility = Visibility.Collapsed;
        PreviewUnsupportedPanel.Visibility = Visibility.Visible;
        PreviewUnsupportedIcon.Glyph = glyph;
        PreviewUnsupportedTitle.Text = title;
        PreviewUnsupportedHint.Text = hint;
        PreviewUnsupportedOpenButton.Visibility = canOpenExternally ? Visibility.Visible : Visibility.Collapsed;
        OpenResourceButton.Visibility = canOpenExternally ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OpenResourceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedSkill is null || _selectedResource is not { IsDirectory: false } resource) return;
        var entry = resource.Entry;
        try
        {
            var path = await _skillStore.ResolveExternalResourcePathAsync(_selectedSkill, entry.RelativePath);
            var message = await _shellService.OpenFileAsync(path, entry.Name);
            ShowStatus(message ?? $"已用默认应用打开 {entry.Name}。", message is null ? InfoBarSeverity.Informational : InfoBarSeverity.Warning);
        }
        catch (Exception exception)
        {
            ShowStatus("无法打开该文件：" + exception.Message, InfoBarSeverity.Warning);
        }
    }

    // ==================== Codex Enablement ====================

    private void CardCodexToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle || toggle.Tag is not SkillCardViewModel cardAtEvent) return;
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (toggle.Tag is not SkillCardViewModel card || !ReferenceEquals(card, cardAtEvent)) return;
            var desired = toggle.IsOn;
            if ((card.Item.CodexEnabled == true) == desired) return;
            await ApplyCodexToggleAsync(card.Item, desired, card);
        });
    }

    private void CodexEnablementSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updatingSelection || _selectedSkill is not { } skillAtEvent || _configSnapshot is null || !skillAtEvent.IsValid) return;
        var desired = CodexEnablementSwitch.IsOn;
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (_selectedSkill is null || !string.Equals(_selectedSkill.DirectoryPath, skillAtEvent.DirectoryPath, StringComparison.OrdinalIgnoreCase))
                return;
            if ((_selectedSkill.CodexEnabled == true) == desired) return;
            await ApplyCodexToggleAsync(_selectedSkill, desired, cardViewModel: null);
        });
    }

    private async Task ApplyCodexToggleAsync(SkillListItem skill, bool enabled, SkillCardViewModel? cardViewModel)
    {
        if (_configSnapshot is null || !skill.IsValid) return;
        if (_codexToggleInFlight)
        {
            if (cardViewModel is not null)
            {
                cardViewModel.IsCodexEnabled = skill.CodexEnabled == true;
            }
            else if (_selectedSkill is not null)
            {
                UpdateDetailCodexControls(_selectedSkill);
            }
            return;
        }
        _codexToggleInFlight = true;
        if (cardViewModel is not null) cardViewModel.IsToggleBusy = true;
        CodexEnablementSwitch.IsEnabled = false;

        try
        {
            _configSnapshot = await _configStore.SetEnabledAsync(
                skill.DirectoryPath,
                Path.Combine(skill.DirectoryPath, "SKILL.md"),
                enabled,
                _configSnapshot.Hash);
            _allSkills = await _skillStore.ListAsync(_configSnapshot.Text);
            UpdateFilterCounts();

            var updated = _allSkills.FirstOrDefault(item => string.Equals(item.DirectoryPath, skill.DirectoryPath, StringComparison.OrdinalIgnoreCase));
            RebuildCatalogCards();

            if (_isDetailView && updated is not null &&
                string.Equals(_selectedSkill?.DirectoryPath, updated.DirectoryPath, StringComparison.OrdinalIgnoreCase))
            {
                _selectedSkill = updated;
                UpdateDetailStatusVisuals(updated);
                UpdateDetailDiagnosticBanner(updated);
                UpdateDetailCodexControls(updated);
            }

            ShowStatus("Codex 配置已保存，请重启 Codex 使修改生效。", InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            if (cardViewModel is not null)
            {
                cardViewModel.IsCodexEnabled = skill.CodexEnabled == true;
            }
            ShowStatus("Codex 配置更新失败（技能文件未改动）：" + exception.Message, InfoBarSeverity.Error);
            await RefreshAsync();
        }
        finally
        {
            _codexToggleInFlight = false;
            if (cardViewModel is not null) cardViewModel.IsToggleBusy = false;
            if (_selectedSkill is not null) UpdateDetailCodexControls(_selectedSkill);
        }
    }

    // ==================== Editing SKILL.md ====================

    private void EditButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedSkill is not { CanEditManifest: true }) return;
        EnterEditMode();
    }

    internal void EnterEditModeForAcceptance() => EnterEditMode();

    private void EnterEditMode()
    {
        if (_selectedSkill is not { CanEditManifest: true }) return;
        EditorTextBox.Text = _originalManifest;
        _editorBaselineText = EditorTextBox.Text;
        EditPreviewToggleButton.IsChecked = false;
        EditorTextBox.Visibility = Visibility.Visible;
        EditPreviewScroll.Visibility = Visibility.Collapsed;
        SetEditing(true);
        UpdateEditorDirtyAndValidation();
        EditorTextBox.Focus(FocusState.Programmatic);
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_editing || _dialogOpen) return;
        SaveButton.IsEnabled = false;
        await SaveCurrentManifestAsync();
        SaveButton.IsEnabled = true;
    }

    internal async Task<bool> SaveCurrentManifestAsync()
    {
        var skill = _selectedSkill;
        if (skill is null || !skill.CanEditManifest) return false;
        try
        {
            var normalizedContent = NormalizeEditorLineEndings(EditorTextBox.Text, _originalManifest);
            var updated = await _skillStore.SaveManifestAsync(skill, normalizedContent, skill.ManifestHash);
            _originalManifest = await _skillStore.ReadManifestAsync(updated);
            var selected = updated with { CodexStatus = skill.CodexStatus, CodexEnabled = skill.CodexEnabled };
            _allSkills = _allSkills.Select(item => string.Equals(item.DirectoryPath, updated.DirectoryPath, StringComparison.OrdinalIgnoreCase) ? selected : item).ToArray();
            UpdateFilterCounts();
            RebuildCatalogCards();
            SetEditing(false);
            await LoadDetailAsync(selected);
            ShowStatus("SKILL.md 已保存，Codex 会读取最新内容。", InfoBarSeverity.Success);
            return true;
        }
        catch (Exception exception)
        {
            ShowStatus("保存失败（编辑内容已保留）：" + exception.Message, InfoBarSeverity.Error);
            return false;
        }
    }

    private static string NormalizeEditorLineEndings(string text, string original)
    {
        var lineEnding = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lf = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return lineEnding == "\r\n" ? lf.Replace("\n", "\r\n", StringComparison.Ordinal) : lf;
    }

    private async void CancelEditButton_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmLeaveEditorAsync()) return;
        SetEditing(false);
        EditorTextBox.Text = _originalManifest;
        _editorBaselineText = EditorTextBox.Text;
    }

    private async Task<bool> ConfirmLeaveEditorAsync()
    {
        if (!_editing || string.Equals(EditorTextBox.Text, _editorBaselineText, StringComparison.Ordinal)) return true;
        if (_dialogOpen) return false;
        var dialog = new ContentDialog
        {
            Title = "SKILL.md 有未保存的修改",
            Content = "是否保存当前修改后再继续？",
            PrimaryButtonText = "保存并继续",
            SecondaryButtonText = "放弃修改",
            CloseButtonText = "继续编辑",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        ContentDialogResult result;
        _dialogOpen = true;
        try
        {
            result = await dialog.ShowAsync();
        }
        finally
        {
            _dialogOpen = false;
        }
        if (result == ContentDialogResult.Primary) return await SaveCurrentManifestAsync();
        return result == ContentDialogResult.Secondary;
    }

    private void SetEditing(bool editing)
    {
        _editing = editing;
        BrowseWorkspace.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
        EditWorkspace.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        EditPreviewToggleButton.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        CancelEditButton.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        UpdateDetailActionButtonsVisibility();

        if (!editing)
        {
            DirtyBadge.Visibility = Visibility.Collapsed;
        }
        if (_selectedSkill is not null)
        {
            UpdateDetailCodexControls(_selectedSkill);
        }
    }

    private void UpdateDetailActionButtonsVisibility()
    {
        if (_editing)
        {
            EditButton.Visibility = Visibility.Collapsed;
            OpenSkillFolderButton.Visibility = Visibility.Collapsed;
            ExportButton.Visibility = Visibility.Collapsed;
            DeleteButton.Visibility = Visibility.Collapsed;
            MoreActionsButton.Visibility = Visibility.Collapsed;
            return;
        }

        var compact = (_requestedPageWidth > 0 ? _requestedPageWidth : PageRoot.ActualWidth) < CompactDetailThreshold;
        EditButton.Visibility = Visibility.Visible;
        OpenSkillFolderButton.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        ExportButton.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        DeleteButton.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        MoreActionsButton.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
    }

    private void EditorTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_editing) return;
        UpdateEditorDirtyAndValidation();
        if (EditPreviewToggleButton.IsChecked == true)
        {
            RenderEditPreview();
        }
    }

    private void UpdateEditorDirtyAndValidation()
    {
        var dirty = !string.Equals(EditorTextBox.Text, _editorBaselineText, StringComparison.Ordinal);
        DirtyBadge.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        UpdateEditorValidation();
    }

    private void UpdateEditorValidation()
    {
        if (_selectedSkill is null) return;
        var parsed = SkillManifestParser.Parse(_selectedSkill.DirectoryName, EditorTextBox.Text);
        if (parsed.IsValid && parsed.DirectoryNameMatches)
        {
            EditorValidationBadge.Background = ResolveThemeBrush("SystemFillColorSuccessBackgroundBrush", "LayerFillColorDefaultBrush");
            EditorValidationIcon.Glyph = "\uE73E";
            EditorValidationIcon.Foreground = ResolveThemeBrush("SystemFillColorSuccessBrush", "TextFillColorPrimaryBrush");
            EditorValidationText.Foreground = ResolveThemeBrush("SystemFillColorSuccessBrush", "TextFillColorPrimaryBrush");
            EditorValidationText.Text = "Front matter 有效";
        }
        else if (parsed.IsValid)
        {
            EditorValidationBadge.Background = ResolveThemeBrush("SystemFillColorCautionBackgroundBrush", "LayerFillColorDefaultBrush");
            EditorValidationIcon.Glyph = "\uE7BA";
            EditorValidationIcon.Foreground = ResolveThemeBrush("SystemFillColorCautionBrush", "TextFillColorPrimaryBrush");
            EditorValidationText.Foreground = ResolveThemeBrush("SystemFillColorCautionBrush", "TextFillColorPrimaryBrush");
            EditorValidationText.Text = $"name（{parsed.Name}）与文件夹名（{_selectedSkill.DirectoryName}）不一致";
        }
        else
        {
            EditorValidationBadge.Background = ResolveThemeBrush("SystemFillColorCriticalBackgroundBrush", "LayerFillColorDefaultBrush");
            EditorValidationIcon.Glyph = "\uEA39";
            EditorValidationIcon.Foreground = ResolveThemeBrush("SystemFillColorCriticalBrush", "TextFillColorPrimaryBrush");
            EditorValidationText.Foreground = ResolveThemeBrush("SystemFillColorCriticalBrush", "TextFillColorPrimaryBrush");
            EditorValidationText.Text = parsed.Error ?? "YAML front matter 无效";
        }
    }

    private void EditPreviewToggleButton_Changed(object sender, RoutedEventArgs e)
    {
        if (!_editing) return;
        var preview = EditPreviewToggleButton.IsChecked == true;
        EditorTextBox.Visibility = preview ? Visibility.Collapsed : Visibility.Visible;
        EditPreviewScroll.Visibility = preview ? Visibility.Visible : Visibility.Collapsed;
        if (preview)
        {
            RenderEditPreview();
        }
    }

    private void RenderEditPreview()
    {
        if (_selectedSkill is null) return;
        var presentation = SkillMarkdownPresentation.Parse(_selectedSkill.DirectoryName, EditorTextBox.Text);
        ReviewMarkdownRenderer.Render(
            EditPreviewMarkdownBlock,
            presentation.Body,
            subduedSeparators: true,
            copySourceText: EditorTextBox.Text);
    }

    private void EditorWrapToggle_Changed(object sender, RoutedEventArgs e)
    {
        EditorTextBox.TextWrapping = EditorWrapToggle.IsChecked == true ? TextWrapping.Wrap : TextWrapping.NoWrap;
    }

    // ==================== CRUD & Shell Actions ====================

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void NewButton_Click(object sender, RoutedEventArgs e)
    {
        if (_dialogOpen) return;
        if (_editing && !await ConfirmLeaveEditorAsync()) return;

        var name = new TextBox
        {
            Header = "技能名称（文件夹名）",
            PlaceholderText = "例如 code-review",
            MaxLength = 64,
        };
        var nameValidation = new TextBlock
        {
            FontSize = 12,
            Foreground = ResolveThemeBrush("SystemFillColorCriticalBrush", "TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        var description = new TextBox
        {
            Header = "技能说明",
            PlaceholderText = "说明这个技能的用途和使用时机",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 96,
        };
        var body = new StackPanel
        {
            Spacing = 8,
            MinWidth = 420,
            Children =
            {
                new TextBlock
                {
                    Text = "文件夹名称将作为技能标识，请使用小写字母、数字和连字符（-）。",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = ResolveThemeBrush("TextFillColorSecondaryBrush", "TextFillColorPrimaryBrush"),
                },
                name,
                nameValidation,
                description,
            },
        };
        var dialog = new ContentDialog
        {
            Title = "新建技能",
            Content = body,
            PrimaryButtonText = "创建",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            XamlRoot = XamlRoot,
        };

        void UpdateCreateValidation()
        {
            var rawName = name.Text;
            var hasName = !string.IsNullOrWhiteSpace(rawName);
            var validName = SkillPagePresentation.IsValidSkillSlug(rawName);
            var hasDescription = !string.IsNullOrWhiteSpace(description.Text);

            if (hasName && !validName)
            {
                nameValidation.Text = "名称只能包含小写字母、数字和连字符（例如 code-review），且不能以连字符开头或结尾。";
                nameValidation.Visibility = Visibility.Visible;
            }
            else
            {
                nameValidation.Visibility = Visibility.Collapsed;
            }

            dialog.IsPrimaryButtonEnabled = validName && hasDescription;
        }

        name.TextChanged += (_, _) => UpdateCreateValidation();
        description.TextChanged += (_, _) => UpdateCreateValidation();

        ContentDialogResult result;
        _dialogOpen = true;
        try
        {
            result = await dialog.ShowAsync();
        }
        finally
        {
            _dialogOpen = false;
        }
        if (result != ContentDialogResult.Primary) return;

        try
        {
            var created = await _skillStore.CreateAsync(name.Text, description.Text);
            await RefreshAsync();
            await OpenSkillDetailAsync(created);
            ShowStatus("已创建技能及 SKILL.md。", InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowStatus("创建失败：" + exception.Message, InfoBarSeverity.Error);
        }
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
            await OpenSkillDetailAsync(imported);
            ShowStatus($"已导入技能 {imported.Title}。", InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowStatus("导入失败（未覆盖现有技能）：" + exception.Message, InfoBarSeverity.Error);
        }
    }

    private async void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedSkill is null) return;
        await ExportSkillAsync(_selectedSkill);
    }

    private async Task ExportSkillAsync(SkillListItem skill)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, ((App)Application.Current).MainWindowHandle);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;
            await _skillStore.ExportAsync(skill, folder.Path);
            ShowStatus($"技能已导出到 {Path.Combine(folder.Path, skill.DirectoryName)}。", InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowStatus("导出失败：" + exception.Message, InfoBarSeverity.Error);
        }
    }

    private async void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedSkill is null) return;
        await DeleteSkillAsync(_selectedSkill);
    }

    private async Task DeleteSkillAsync(SkillListItem skill)
    {
        if (_dialogOpen) return;
        if (_editing && !await ConfirmLeaveEditorAsync()) return;

        var dialog = new ContentDialog
        {
            Title = "将技能移至 Windows 回收站？",
            Content = $"技能“{skill.Title}”的文件夹将被移至回收站：\n{skill.DirectoryPath}",
            PrimaryButtonText = "移至回收站",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        ContentDialogResult result;
        _dialogOpen = true;
        try
        {
            result = await dialog.ShowAsync();
        }
        finally
        {
            _dialogOpen = false;
        }
        if (result != ContentDialogResult.Primary) return;

        try
        {
            var deletedTitle = skill.Title;
            await _skillStore.DeleteAsync(skill);
            if (string.Equals(_selectedSkill?.DirectoryPath, skill.DirectoryPath, StringComparison.OrdinalIgnoreCase))
            {
                _selectedSkill = null;
                SetEditing(false);
                SetDetailViewMode(false);
            }
            await RefreshAsync();
            ShowStatus($"{deletedTitle} 已移至 Windows 回收站。", InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowStatus("移至回收站失败（原文件夹未改动）：" + exception.Message, InfoBarSeverity.Error);
        }
    }

    private async void OpenRootButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var root = _skillStore.PrepareRootForUserAction();
            if (!Directory.Exists(root)) Directory.CreateDirectory(root);
            await Launcher.LaunchFolderAsync(await Windows.Storage.StorageFolder.GetFolderFromPathAsync(root));
        }
        catch (Exception exception)
        {
            ShowStatus("无法打开技能目录：" + exception.Message, InfoBarSeverity.Error);
        }
    }

    private async void OpenSkillFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedSkill is null) return;
        var message = await _shellService.OpenFolderAsync(_selectedSkill.DirectoryPath);
        if (message is not null) ShowStatus(message, InfoBarSeverity.Warning);
    }

    private void CopyRootButton_Click(object sender, RoutedEventArgs e)
    {
        CopyTextToClipboard(_skillStore.SkillRootPath, "已复制用户技能目录路径。");
    }

    private void CopySkillPathButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedSkill is null) return;
        CopyTextToClipboard(_selectedSkill.DirectoryPath, "已复制技能目录路径。");
    }

    private void CopyPreviewContentButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_previewCopyText)) return;
        CopyTextToClipboard(_previewCopyText, "已复制文件内容。");
    }

    private void CopyTextToClipboard(string text, string confirmation)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            ShowStatus(confirmation, InfoBarSeverity.Informational);
        }
        catch (Exception exception)
        {
            ShowStatus("复制失败：" + exception.Message, InfoBarSeverity.Warning);
        }
    }

    // ==================== Card Context Menu Handlers ====================

    private async void CardOpenDetailMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SkillCardViewModel card })
        {
            await OpenSkillDetailAsync(card.Item);
        }
    }

    private async void CardEditMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SkillCardViewModel card })
        {
            await OpenSkillDetailAsync(card.Item);
            EnterEditMode();
        }
    }

    private async void CardOpenFolderMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SkillCardViewModel card })
        {
            var message = await _shellService.OpenFolderAsync(card.Item.DirectoryPath);
            if (message is not null) ShowStatus(message, InfoBarSeverity.Warning);
        }
    }

    private async void CardExportMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SkillCardViewModel card })
        {
            await ExportSkillAsync(card.Item);
        }
    }

    private async void CardDeleteMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SkillCardViewModel card })
        {
            await DeleteSkillAsync(card.Item);
        }
    }

    private void ShowStatus(string message, InfoBarSeverity severity)
    {
        StatusBar.Message = message;
        StatusBar.Severity = severity;
        StatusBar.IsOpen = true;
    }
}
