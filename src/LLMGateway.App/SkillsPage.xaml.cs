using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using LLMGateway.App.Markdown;
using LLMGateway.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.ViewManagement;

namespace LLMGateway.App;

public sealed partial class SkillsPage : Page
{
    private static readonly TimeSpan StatusToastDuration = TimeSpan.FromSeconds(3);
    private const double CompactHeaderThreshold = 540;
    private const double CompactFilterBarThreshold = 780;
    private const double CompactFilterWrapThreshold = 480;
    private const double CompactDetailThreshold = 660;
    private const double CompactDetailSummaryThreshold = 780;

    private readonly LocalSkillStore _legacySkillStore = new();
    private LocalSkillStore _skillStore = new();
    private readonly CodexSkillConfigFileStore _codexStore = new();
    private readonly AntigravitySkillConfigFileStore _antigravityStore = new();
    private readonly DshSkillConfigFileStore _dshStore = new();
    private readonly ProjectFileShellService _shellService = new();
    private readonly ObservableCollection<SkillCardViewModel> _catalogCards = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _statusToastTimer;

    private IReadOnlyList<SkillListItem> _allSkills = Array.Empty<SkillListItem>();
    private IReadOnlyList<SkillResourceItemViewModel> _resourceRows = Array.Empty<SkillResourceItemViewModel>();
    private IReadOnlyList<SkillResourceItemViewModel> _selectableResourceRows = Array.Empty<SkillResourceItemViewModel>();
    private SkillListItem? _selectedSkill;
    private SkillResourceItemViewModel? _selectedResource;
    private CodexSkillConfigSnapshot? _codexSnapshot;
    private AntigravitySkillConfigSnapshot? _antigravitySnapshot;
    private DshSkillRootSnapshot? _dshSnapshot;
    private string _originalManifest = string.Empty;
    private string _editorBaselineText = string.Empty;
    private string _previewCopyText = string.Empty;

    private bool _isDetailView;
    private bool _initialized;
    private bool _editing;
    private bool _updatingFilter;
    private bool _updatingSelection;
    private bool _restoringResourceSelection;
    private bool _harnessToggleInFlight;
    private bool _pageLoaded;
    private bool _dialogOpen;
    private int _selectionVersion;
    private int _resourceVersion;
    private SkillFilterKind _activeFilter = SkillFilterKind.All;
    private SkillHarnessFilterKind _activeHarnessFilter = SkillHarnessFilterKind.All;

    private bool _layoutUpdateScheduled;
    private double _requestedPageWidth;
    private double _requestedGridWidth;
    private double _appliedGridItemWidth;
    private bool? _appliedCompactHeader;
    private bool? _appliedCompactFilterBar;
    private bool? _appliedCompactFilterWrap;
    private bool? _appliedCompactDetail;
    private bool? _appliedCompactDetailSummary;
    private ItemsWrapGrid? _skillsWrapGrid;
    private Storyboard? _refreshSpinStoryboard;

    public SkillsPage()
    {
        InitializeComponent();
        _statusToastTimer = DispatcherQueue.CreateTimer();
        _statusToastTimer.Interval = StatusToastDuration;
        _statusToastTimer.IsRepeating = false;
        _statusToastTimer.Tick += StatusToastTimer_Tick;
        _initialized = true;
        // XAML initializes properties before later named controls exist; wire interactive filter events afterward.
        HarnessFilterCombo.SelectedIndex = 0;
        FilterCombo.SelectedIndex = 0;
        SearchBox.TextChanged += SearchBox_TextChanged;
        HarnessFilterCombo.SelectionChanged += HarnessFilterCombo_SelectionChanged;
        FilterBar.SelectionChanged += FilterBar_SelectionChanged;
        FilterCombo.SelectionChanged += FilterCombo_SelectionChanged;
        SkillsGrid.ItemsSource = _catalogCards;
        SkillRootText.Text = _skillStore.SkillRootPath;
        ActualThemeChanged += Page_ActualThemeChanged;
    }

    private void Page_Loaded(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_pageLoaded) return;
        _pageLoaded = true;
        await RefreshAsync();
    }, nameof(Page_Loaded), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        _layoutUpdateScheduled = false;
        StopRefreshSpin();
        HideStatusToast();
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
        if (_refreshing) return;
        _refreshing = true;
        StartRefreshSpin();
        try { await RefreshCoreAsync(); }
        finally
        {
            _refreshing = false;
            StopRefreshSpin();
            UpdateAntigravityModeBar();
        }
    }

    private async Task RefreshCoreAsync()
    {
        if (_editing && !await ConfirmLeaveEditorAsync()) return;
        SetEditing(false);
        var priorPath = _selectedSkill?.DirectoryPath;
        var errors = new List<string>();
        await ReadLibraryStateAsync(errors);
        UpdateCatalogManageAlertDot();
        var rootPath = _skillStore.SkillRootPath;
        SkillRootText.Text = rootPath;

        if (!InCustomMode && !LibraryRecoveryRequired && _libraryStateError is null)
        {
            _codexSnapshot = await TryReadHarnessAsync("Codex", () => _codexStore.ReadAsync(), errors);
            _antigravitySnapshot = await TryReadHarnessAsync("Antigravity", () => _antigravityStore.ReadAsync(rootPath), errors);
            _dshSnapshot = await TryReadHarnessAsync("DSH", () => _dshStore.ReadAsync(rootPath), errors);
            if (_dshSnapshot is { IsAvailable: false, Error: { } dshError })
                errors.Add($"DSH：{dshError}");
        }

        try
        {
            _allSkills = await ReloadSkillsFromSnapshotsAsync();
        }
        catch (Exception exception)
        {
            _allSkills = Array.Empty<SkillListItem>();
            errors.Add($"读取技能目录失败：{exception.Message}");
            if (InCustomMode) LibraryStateText.Text = exception.Message;
        }

        if (errors.Count > 0)
        {
            ShowStatus(string.Join("；", errors), InfoBarSeverity.Warning);
        }

        UpdateAntigravityModeBar();
        UpdateFilterCounts();
        RebuildCatalogCards(animateReload: true);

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

    private async Task<T?> TryReadHarnessAsync<T>(string harnessLabel, Func<Task<T>> reader, List<string> errors) where T : class
    {
        try
        {
            return await reader();
        }
        catch (Exception exception)
        {
            errors.Add($"{harnessLabel}：{exception.Message}");
            return null;
        }
    }

    private async Task<IReadOnlyList<SkillListItem>> ReloadSkillsFromSnapshotsAsync()
    {
        if (_libraryStateError is not null || LibraryRecoveryRequired) return [];
        if (_librarySnapshot is { State.Root: not null } snapshot)
            return await LibraryCoordinator.ReadCatalogAsync(snapshot, _skillStore);
        var items = await _skillStore.ListAsync(_codexSnapshot?.Text, _antigravitySnapshot, _dshSnapshot);
        return items.Select(item =>
        {
            var next = item;
            if (_codexSnapshot is null)
            {
                next = next with
                {
                    CodexStatus = CodexSkillEnablementStatus.InvalidConfiguration,
                    CodexEnabled = null,
                };
            }
            if (_antigravitySnapshot is null)
            {
                next = next with
                {
                    Antigravity = new HarnessSkillEnablement(
                        HarnessSkillEnablementStatus.InvalidConfiguration,
                        null,
                        false,
                        "无法读取 Antigravity skills.json，状态未知。"),
                };
            }
            return next;
        }).ToArray();
    }

    private void UpdateFilterCounts()
    {
        var counts = SkillPagePresentation.CountFilters(_allSkills, _activeHarnessFilter);
        SkillCountText.Text = counts.All.ToString();
        FilterAllItem.Text = $"全部 ({counts.All})";
        FilterEnabledItem.Text = $"已启用 ({counts.Enabled})";
        FilterDisabledItem.Text = $"已禁用 ({counts.Disabled})";
        FilterAttentionItem.Text = $"存在问题 ({counts.Attention})";
    }

    private void RebuildCatalogCards(bool animateReload = false)
    {
        var query = SearchBox.Text;
        var matches = SkillPagePresentation.FilterSkills(_allSkills, _activeFilter, _activeHarnessFilter, query);
        var pillTheme = ResolvePillTheme();
        var cardWidth = SkillPagePresentation.CalculateGridCardWidth(GetCatalogGridAvailableWidth());
        var hasCodexConfig = IsHarnessSnapshotReady(SkillHarnessKind.Codex);
        var hasAntigravityConfig = IsHarnessSnapshotReady(SkillHarnessKind.Antigravity);
        var hasDshConfig = IsHarnessSnapshotReady(SkillHarnessKind.Dsh);

        var targetKeys = new HashSet<string>(matches.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var item in matches)
            targetKeys.Add(item.DirectoryPath);

        for (var i = _catalogCards.Count - 1; i >= 0; i--)
        {
            if (!targetKeys.Contains(_catalogCards[i].Item.DirectoryPath))
                _catalogCards.RemoveAt(i);
        }

        var existingByPath = new Dictionary<string, SkillCardViewModel>(_catalogCards.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var existing in _catalogCards)
            existingByPath[existing.Item.DirectoryPath] = existing;

        for (var targetIndex = 0; targetIndex < matches.Count; targetIndex++)
        {
            var item = matches[targetIndex];
            var kind = SkillPagePresentation.ClassifyStatus(item);
            var visuals = ResolveBadgeVisuals(kind);

            if (existingByPath.TryGetValue(item.DirectoryPath, out var existing))
            {
                var currentIndex = _catalogCards.IndexOf(existing);
                if (currentIndex != targetIndex)
                    _catalogCards.Move(currentIndex, targetIndex);
                existing.UpdateFrom(
                    item,
                    hasCodexConfig,
                    hasAntigravityConfig,
                    hasDshConfig,
                    "暂无技能说明。",
                    visuals,
                    pillTheme,
                    cardWidth);
            }
            else
            {
                var created = new SkillCardViewModel(
                    item,
                    hasCodexConfig,
                    hasAntigravityConfig,
                    hasDshConfig,
                    "暂无技能说明。",
                    visuals,
                    pillTheme,
                    cardWidth);
                _catalogCards.Insert(targetIndex, created);
                existingByPath[item.DirectoryPath] = created;
            }
        }

        UpdateCatalogEmptyState(matches.Count);
        UpdateSkillCountDisplay(matches.Count);
        if (animateReload && _catalogCards.Count > 0)
            PlayCatalogReloadAnimation();
    }

    private static bool AreAnimationsEnabled()
    {
        try
        {
            return new UISettings().AnimationsEnabled;
        }
        catch
        {
            return false;
        }
    }

    private void StartRefreshSpin()
    {
        if (!AreAnimationsEnabled()) return;
        if (_refreshSpinStoryboard is null)
        {
            var animation = new DoubleAnimation
            {
                From = 0,
                To = 360,
                Duration = TimeSpan.FromMilliseconds(750),
                RepeatBehavior = RepeatBehavior.Forever,
            };
            Storyboard.SetTarget(animation, RefreshButtonRotate);
            Storyboard.SetTargetProperty(animation, "Angle");
            _refreshSpinStoryboard = new Storyboard();
            _refreshSpinStoryboard.Children.Add(animation);
        }
        _refreshSpinStoryboard.Begin();
    }

    private void StopRefreshSpin()
    {
        _refreshSpinStoryboard?.Stop();
        RefreshButtonRotate.Angle = 0;
    }

    private void PlayCatalogReloadAnimation()
    {
        if (!AreAnimationsEnabled()) return;
        if (SkillsGrid.ItemsPanelRoot is not { IsLoaded: true } panel) return;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(panel, true);
            var visual = ElementCompositionPreview.GetElementVisual(panel);
            var compositor = visual.Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1.0f));
            var duration = TimeSpan.FromMilliseconds(200);

            var opacityAnimation = compositor.CreateScalarKeyFrameAnimation();
            opacityAnimation.InsertKeyFrame(0f, 0.88f);
            opacityAnimation.InsertKeyFrame(1f, 1f, easing);
            opacityAnimation.Duration = duration;

            var translationAnimation = compositor.CreateVector3KeyFrameAnimation();
            translationAnimation.InsertKeyFrame(0f, new Vector3(0f, 4f, 0f));
            translationAnimation.InsertKeyFrame(1f, Vector3.Zero, easing);
            translationAnimation.Duration = duration;

            visual.StartAnimation("Opacity", opacityAnimation);
            visual.StartAnimation("Translation", translationAnimation);
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException)
        {
            // Keep catalog usable when composition animations are unavailable.
        }
    }

    private void CatalogManageToggleButton_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        var expanded = CatalogManageToggleButton.IsChecked == true;
        CatalogManageChevron.Glyph = expanded ? "\uE70E" : "\uE70D";
        CatalogManagePanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        if (!expanded || !AreAnimationsEnabled()) return;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(CatalogManagePanel, true);
            var visual = ElementCompositionPreview.GetElementVisual(CatalogManagePanel);
            var compositor = visual.Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1.0f));
            var duration = TimeSpan.FromMilliseconds(180);

            var opacityAnimation = compositor.CreateScalarKeyFrameAnimation();
            opacityAnimation.InsertKeyFrame(0f, 0f);
            opacityAnimation.InsertKeyFrame(1f, 1f, easing);
            opacityAnimation.Duration = duration;

            var translationAnimation = compositor.CreateVector3KeyFrameAnimation();
            translationAnimation.InsertKeyFrame(0f, new Vector3(0f, -6f, 0f));
            translationAnimation.InsertKeyFrame(1f, Vector3.Zero, easing);
            translationAnimation.Duration = duration;

            visual.StartAnimation("Opacity", opacityAnimation);
            visual.StartAnimation("Translation", translationAnimation);
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException)
        {
            // Visibility already updated.
        }
    }

    private void UpdateCatalogManageAlertDot()
    {
        var showAlert = LibraryRecoveryRequired ||
                        _libraryStateError is not null ||
                        _antigravitySnapshot?.CanMigrateToPerSkillEntries == true;
        CatalogManageAlertDot.Visibility = showAlert ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSkillCountDisplay(int visibleCount)
    {
        var total = _allSkills.Count;
        var hasFilter = _activeFilter != SkillFilterKind.All ||
                        _activeHarnessFilter != SkillHarnessFilterKind.All ||
                        !string.IsNullOrWhiteSpace(SearchBox.Text);
        SkillCountText.Text = hasFilter ? $"{visibleCount} / {total}" : total.ToString();
    }

    private void UpdateCatalogEmptyState(int visibleCount)
    {
        if (visibleCount > 0)
        {
            CatalogEmptyPanel.Visibility = Visibility.Collapsed;
            return;
        }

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

    private SkillHarnessPillTheme ResolvePillTheme() => new(
        EnabledBackground: ResolveThemeBrush("SystemFillColorSuccessBackgroundBrush", "LayerFillColorDefaultBrush"),
        EnabledForeground: ResolveThemeBrush("SystemFillColorSuccessBrush", "TextFillColorPrimaryBrush"),
        EnabledBorder: ResolveThemeBrush("SystemFillColorSuccessBrush", "CardStrokeColorDefaultBrush"),
        DisabledBackground: ResolveThemeBrush("LayerFillColorDefaultBrush", "CardBackgroundFillColorSecondaryBrush"),
        DisabledForeground: ResolveThemeBrush("TextFillColorSecondaryBrush", "TextFillColorPrimaryBrush"),
        DisabledBorder: ResolveThemeBrush("CardStrokeColorDefaultBrush", "ControlStrokeColorDefaultBrush"),
        WarningBackground: ResolveThemeBrush("SystemFillColorCautionBackgroundBrush", "LayerFillColorDefaultBrush"),
        WarningForeground: ResolveThemeBrush("SystemFillColorCautionBrush", "TextFillColorPrimaryBrush"),
        WarningBorder: ResolveThemeBrush("SystemFillColorCautionBrush", "CardStrokeColorDefaultBrush"));

    private SkillBadgeVisuals ResolveBadgeVisuals(SkillStatusKind kind) => kind switch
    {
        SkillStatusKind.Enabled => new(
            ResolveThemeBrush("SystemFillColorSuccessBackgroundBrush", "LayerFillColorDefaultBrush"),
            ResolveThemeBrush("SystemFillColorSuccessBrush", "TextFillColorPrimaryBrush"),
            ResolveThemeBrush("SystemFillColorSuccessBrush", "AccentFillColorDefaultBrush")),
        SkillStatusKind.Partial => new(
            ResolveThemeBrush("SystemFillColorNeutralBackgroundBrush", "LayerFillColorDefaultBrush"),
            ResolveThemeBrush("TextFillColorPrimaryBrush", "TextFillColorSecondaryBrush"),
            ResolveThemeBrush("AccentFillColorDefaultBrush", "TextFillColorSecondaryBrush")),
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
                    _appliedCompactFilterWrap = compactFilterWrap;
                }

                var compactDetail = pageWidth < CompactDetailThreshold;
                if (_appliedCompactDetail != compactDetail)
                {
                    DetailHeaderGrid.ColumnDefinitions[1].Width = compactDetail ? new GridLength(0) : GridLength.Auto;
                    Grid.SetRow(DetailActionsPanel, compactDetail ? 1 : 0);
                    Grid.SetColumn(DetailActionsPanel, compactDetail ? 0 : 1);
                    DetailActionsPanel.HorizontalAlignment = compactDetail ? HorizontalAlignment.Left : HorizontalAlignment.Right;
                    DetailActionsPanel.Orientation = compactDetail ? Orientation.Vertical : Orientation.Horizontal;
                    DetailBreadcrumbPanel.RowSpacing = compactDetail ? 8 : 0;
                    DetailBreadcrumbSeparator.Visibility = compactDetail ? Visibility.Collapsed : Visibility.Visible;
                    Grid.SetRow(SkillTitleText, compactDetail ? 1 : 0);
                    Grid.SetColumn(SkillTitleText, compactDetail ? 0 : 2);
                    Grid.SetColumnSpan(SkillTitleText, compactDetail ? 5 : 1);
                    SkillTitleText.TextWrapping = compactDetail ? TextWrapping.Wrap : TextWrapping.NoWrap;
                    SkillTitleText.TextTrimming = compactDetail ? TextTrimming.None : TextTrimming.CharacterEllipsis;
                    Grid.SetRow(SkillVersionBadge, compactDetail ? 2 : 0);
                    Grid.SetColumn(SkillVersionBadge, compactDetail ? 0 : 3);
                    SkillVersionBadge.HorizontalAlignment = compactDetail ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
                    Grid.SetRow(DetailStatusBadge, compactDetail ? 2 : 0);
                    Grid.SetColumn(DetailStatusBadge, compactDetail ? 2 : 4);
                    DetailStatusBadge.HorizontalAlignment = compactDetail ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
                    UpdateDetailActionButtonsVisibility();

                    BrowseWorkspace.ColumnDefinitions[0].Width = compactDetail ? new GridLength(0) : new GridLength(260);
                    FilesSidebarCard.Visibility = compactDetail ? Visibility.Collapsed : Visibility.Visible;
                    CompactResourceBar.Visibility = compactDetail ? Visibility.Visible : Visibility.Collapsed;
                    Grid.SetColumn(PreviewCard, compactDetail ? 0 : 1);
                    Grid.SetColumnSpan(PreviewCard, compactDetail ? 2 : 1);

                    _appliedCompactDetail = compactDetail;
                }

                var compactDetailSummary = pageWidth < CompactDetailSummaryThreshold;
                if (_appliedCompactDetailSummary != compactDetailSummary)
                {
                    DetailSummaryGrid.ColumnDefinitions[1].Width = compactDetailSummary ? new GridLength(0) : GridLength.Auto;
                    Grid.SetRow(HarnessConfigCard, compactDetailSummary ? 1 : 0);
                    Grid.SetColumn(HarnessConfigCard, compactDetailSummary ? 0 : 1);
                    HarnessConfigCard.MinWidth = compactDetailSummary ? 0 : 340;
                    HarnessConfigCard.MaxWidth = compactDetailSummary ? double.PositiveInfinity : 430;
                    HarnessConfigCard.HorizontalAlignment = compactDetailSummary ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
                    _appliedCompactDetailSummary = compactDetailSummary;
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

    private void HarnessFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _updatingFilter) return;
        _activeHarnessFilter = HarnessFilterCombo.SelectedIndex switch
        {
            1 => SkillHarnessFilterKind.Codex,
            2 => SkillHarnessFilterKind.Antigravity,
            3 => SkillHarnessFilterKind.Dsh,
            _ => SkillHarnessFilterKind.All,
        };
        UpdateFilterCounts();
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
        _updatingFilter = true;
        try
        {
            _activeHarnessFilter = SkillHarnessFilterKind.All;
            HarnessFilterCombo.SelectedIndex = 0;
        }
        finally
        {
            _updatingFilter = false;
        }
        UpdateFilterCounts();
        SetActiveFilter(SkillFilterKind.All);
    }

    // ==================== Navigation (Level 1 <-> Level 2) ====================

    private void SetDetailViewMode(bool isDetail)
    {
        _isDetailView = isDetail;
        CatalogView.Visibility = isDetail ? Visibility.Collapsed : Visibility.Visible;
        DetailHeaderGrid.Visibility = isDetail ? Visibility.Visible : Visibility.Collapsed;
        DetailView.Visibility = isDetail ? Visibility.Visible : Visibility.Collapsed;
        if (!isDetail)
        {
            ScheduleLayoutUpdate();
        }
    }

    private void SkillsGrid_ItemClick(object sender, ItemClickEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (e.ClickedItem is not SkillCardViewModel card) return;
        await OpenSkillDetailAsync(card.Item);
    }, nameof(SkillsGrid_ItemClick), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    internal async Task OpenSkillDetailAsync(SkillListItem skill)
    {
        var current = _allSkills.FirstOrDefault(item => string.Equals(item.DirectoryPath, skill.DirectoryPath, StringComparison.OrdinalIgnoreCase)) ?? skill;
        SetEditing(false);
        SetDetailViewMode(true);
        await LoadDetailAsync(current);
    }

    private void BackToCatalogButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await NavigateBackToCatalogAsync();
    }, nameof(BackToCatalogButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    internal async Task NavigateBackToCatalogAsync()
    {
        if (!_isDetailView) return;
        if (_editing && !await ConfirmLeaveEditorAsync()) return;
        SetEditing(false);
        _selectedSkill = null;
        _selectedResource = null;
        SetDetailViewMode(false);
    }

    private void PageRoot_KeyDown(object sender, KeyRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_dialogOpen) return;
        if (e.Key == VirtualKey.Escape && _isDetailView && !_editing)
        {
            e.Handled = true;
            await NavigateBackToCatalogAsync();
        }
    }, nameof(PageRoot_KeyDown), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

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
        UpdateDetailHarnessControls(skill);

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

        var issues = new List<string>();
        foreach (var (harness, status) in new[] { (SkillHarnessKind.Codex, skill.Codex), (SkillHarnessKind.Antigravity, skill.Antigravity), (SkillHarnessKind.Dsh, skill.Dsh) })
        {
            var ready = IsHarnessSnapshotReady(harness);
            if (!ready || status.Status is HarnessSkillEnablementStatus.Shadowed or HarnessSkillEnablementStatus.Conflict or HarnessSkillEnablementStatus.InvalidConfiguration)
                issues.Add($"{harness}：{skill.ResolveHarnessStatusText(harness, ready)}");
        }

        if (issues.Count > 0)
        {
            DetailDiagnosticBar.Severity = InfoBarSeverity.Warning;
            DetailDiagnosticBar.Title = "Harness 配置需要注意";
            DetailDiagnosticBar.Message = string.Join("\n", issues);
            DetailDiagnosticBar.IsOpen = true;
            return;
        }

        DetailDiagnosticBar.IsOpen = false;
    }

    private void UpdateDetailHarnessControls(SkillListItem skill)
    {
        _updatingSelection = true;
        try
        {
            CodexEnablementSwitch.IsOn = skill.CodexEnabled == true;
            CodexEnablementSwitch.IsEnabled = !_editing && !_harnessToggleInFlight && skill.IsValid && IsHarnessSnapshotReady(SkillHarnessKind.Codex) && skill.Codex.CanToggle;
            CodexStatusText.Text = skill.ResolveHarnessStatusText(SkillHarnessKind.Codex, IsHarnessSnapshotReady(SkillHarnessKind.Codex));

            AntigravityEnablementSwitch.IsOn = skill.Antigravity.Enabled == true;
            AntigravityEnablementSwitch.IsEnabled = !_editing && !_harnessToggleInFlight && skill.IsValid && IsHarnessSnapshotReady(SkillHarnessKind.Antigravity) && skill.Antigravity.CanToggle;
            AntigravityStatusText.Text = skill.ResolveHarnessStatusText(SkillHarnessKind.Antigravity, IsHarnessSnapshotReady(SkillHarnessKind.Antigravity));

            DshEnablementSwitch.IsOn = skill.Dsh.Enabled == true;
            DshEnablementSwitch.IsEnabled = !_editing && !_harnessToggleInFlight && skill.IsValid && IsHarnessSnapshotReady(SkillHarnessKind.Dsh) && skill.Dsh.CanToggle;
            DshStatusText.Text = skill.ResolveHarnessStatusText(SkillHarnessKind.Dsh, IsHarnessSnapshotReady(SkillHarnessKind.Dsh));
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

    private void FilesList_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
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
    }, nameof(FilesList_SelectionChanged), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void ResourceSelector_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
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
    }, nameof(ResourceSelector_SelectionChanged), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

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

    private void OpenResourceButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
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
    }, nameof(OpenResourceButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    // ==================== Three-Harness Enablement ====================

    private void CardCodexPill_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await HandleCardHarnessPillClickAsync(sender, SkillHarnessKind.Codex);
    }, nameof(CardCodexPill_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void CardAntigravityPill_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await HandleCardHarnessPillClickAsync(sender, SkillHarnessKind.Antigravity);
    }, nameof(CardAntigravityPill_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void CardDshPill_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await HandleCardHarnessPillClickAsync(sender, SkillHarnessKind.Dsh);
    }, nameof(CardDshPill_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private async Task HandleCardHarnessPillClickAsync(object sender, SkillHarnessKind harness)
    {
        if (sender is not Button { Tag: SkillCardViewModel card }) return;
        var chip = card.GetChip(harness);
        if (!chip.IsInteractive) return;
        await ApplyHarnessToggleAsync(harness, card.Item, !chip.IsEnabled, card);
    }

    private void CodexEnablementSwitch_Toggled(object sender, RoutedEventArgs e) =>
        QueueDetailSwitchToggle(CodexEnablementSwitch, SkillHarnessKind.Codex);

    private void AntigravityEnablementSwitch_Toggled(object sender, RoutedEventArgs e) =>
        QueueDetailSwitchToggle(AntigravityEnablementSwitch, SkillHarnessKind.Antigravity);

    private void DshEnablementSwitch_Toggled(object sender, RoutedEventArgs e) =>
        QueueDetailSwitchToggle(DshEnablementSwitch, SkillHarnessKind.Dsh);

    private void QueueDetailSwitchToggle(ToggleSwitch toggle, SkillHarnessKind harness)
    {
        if (_updatingSelection || _selectedSkill is not { } skillAtEvent || !skillAtEvent.IsValid) return;
        var desired = toggle.IsOn;
        DispatcherQueue.TryEnqueue(() => _ = UiAsyncEventGuard.RunSafeAsync(async () => {
            if (_selectedSkill is null || !string.Equals(_selectedSkill.DirectoryPath, skillAtEvent.DirectoryPath, StringComparison.OrdinalIgnoreCase))
                return;
            var currentEnabled = GetHarnessEnabledFlag(_selectedSkill, harness) == true;
            if (currentEnabled == desired) return;
            await ApplyHarnessToggleAsync(harness, _selectedSkill, desired, cardViewModel: null);

        }, "SkillsPage.HarnessToggle", _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error)));
    }

    private static bool? GetHarnessEnabledFlag(SkillListItem skill, SkillHarnessKind harness) => harness switch
    {
        SkillHarnessKind.Codex => skill.CodexEnabled,
        SkillHarnessKind.Antigravity => skill.Antigravity.Enabled,
        SkillHarnessKind.Dsh => skill.Dsh.Enabled,
        _ => null,
    };

    private async Task ApplyHarnessToggleAsync(
        SkillHarnessKind harness,
        SkillListItem skill,
        bool enabled,
        SkillCardViewModel? cardViewModel)
    {
        if (!skill.IsValid || LibraryWritesBlocked)
        {
            if (_selectedSkill is not null) UpdateDetailHarnessControls(_selectedSkill);
            return;
        }
        if (_harnessToggleInFlight)
        {
            if (cardViewModel is not null)
            {
                cardViewModel.GetChip(harness).SetDisplayEnabled(GetHarnessEnabledFlag(skill, harness));
            }
            else if (_selectedSkill is not null)
            {
                UpdateDetailHarnessControls(_selectedSkill);
            }
            return;
        }

        if (!IsHarnessSnapshotReady(harness)) return;

        _harnessToggleInFlight = true;
        if (cardViewModel is not null) cardViewModel.GetChip(harness).IsBusy = true;
        CodexEnablementSwitch.IsEnabled = false;
        AntigravityEnablementSwitch.IsEnabled = false;
        DshEnablementSwitch.IsEnabled = false;
        AntigravityModeActionButton.IsEnabled = false;

        try
        {
            if (InCustomMode)
            {
                await LibraryCoordinator.SetEnabledAsync(skill.LibraryRevision!, skill, harness, enabled);
                await RefreshAsync();
                return;
            }
            if (skill.LibraryRevision is not null) throw new IOException("技能库模式已改变，请刷新后再试。");
            switch (harness)
            {
                case SkillHarnessKind.Codex:
                    _codexSnapshot = await _codexStore.SetEnabledAsync(
                        skill.DirectoryPath,
                        Path.Combine(skill.DirectoryPath, "SKILL.md"),
                        enabled,
                        _codexSnapshot!.Hash);
                    break;

                case SkillHarnessKind.Antigravity:
                    _antigravitySnapshot = await _antigravityStore.SetEnabledAsync(
                        _skillStore.SkillRootPath,
                        skill.DirectoryPath,
                        skill.DirectoryName,
                        enabled,
                        _antigravitySnapshot!.Hash);
                    break;

                case SkillHarnessKind.Dsh:
                    _dshSnapshot = await _dshStore.SetEnabledAsync(
                        _skillStore.SkillRootPath,
                        skill.DirectoryPath,
                        skill.Name!,
                        enabled,
                        _dshSnapshot!.Hash);
                    break;
            }

            _allSkills = await ReloadSkillsFromSnapshotsAsync();
            UpdateFilterCounts();

            var updated = _allSkills.FirstOrDefault(item => string.Equals(item.DirectoryPath, skill.DirectoryPath, StringComparison.OrdinalIgnoreCase));
            RebuildCatalogCards();

            if (_isDetailView && updated is not null &&
                string.Equals(_selectedSkill?.DirectoryPath, updated.DirectoryPath, StringComparison.OrdinalIgnoreCase))
            {
                _selectedSkill = updated;
                UpdateDetailStatusVisuals(updated);
                UpdateDetailDiagnosticBanner(updated);
                UpdateDetailHarnessControls(updated);
            }

            var message = harness switch
            {
                SkillHarnessKind.Codex => "Codex 配置已保存，请重启 Codex 使修改生效。",
                SkillHarnessKind.Antigravity when _antigravitySnapshot?.IsGlobalSkillsLinked == true && !enabled =>
                    "已写入 Antigravity exclude（整目录联接模式下部分界面仍可能显示；可在列表顶部切换为逐技能映射）。",
                SkillHarnessKind.Antigravity when _antigravitySnapshot?.IsGlobalSkillsLinked == false =>
                    "Antigravity 逐技能 entries 已更新，重启或新开对话后生效。",
                SkillHarnessKind.Antigravity => "Antigravity skills.json 已保存，下一轮对话起生效。",
                SkillHarnessKind.Dsh => "DSH 技能状态已更新，DSH 会自动热重载。",
                _ => "配置已保存。",
            };
            var severity = harness == SkillHarnessKind.Antigravity && _antigravitySnapshot?.IsGlobalSkillsLinked == true && !enabled
                ? InfoBarSeverity.Warning
                : InfoBarSeverity.Success;
            ShowStatus(message, severity);
            UpdateAntigravityModeBar();
        }
        catch (Exception exception)
        {
            if (cardViewModel is not null)
            {
                cardViewModel.GetChip(harness).SetDisplayEnabled(GetHarnessEnabledFlag(skill, harness));
            }
            ShowStatus("Harness 配置更新失败（原技能文件未改动）：" + exception.Message, InfoBarSeverity.Error);
            await RefreshAsync();
        }
        finally
        {
            _harnessToggleInFlight = false;
            if (cardViewModel is not null) cardViewModel.GetChip(harness).IsBusy = false;
            if (_selectedSkill is not null) UpdateDetailHarnessControls(_selectedSkill);
            UpdateAntigravityModeBar();
        }
    }

    private bool IsHarnessSnapshotReady(SkillHarnessKind harness) => InCustomMode || (harness switch
    {
        SkillHarnessKind.Codex => _codexSnapshot is not null,
        SkillHarnessKind.Antigravity => _antigravitySnapshot is not null,
        SkillHarnessKind.Dsh => _dshSnapshot is { IsAvailable: true },
        _ => false,
    });

    private void UpdateAntigravityModeBar()
    {
        UpdateCatalogManageAlertDot();
        if (InCustomMode || LibraryRecoveryRequired || _libraryStateError is not null || _antigravitySnapshot is null)
        {
            AntigravityModeBar.IsOpen = false;
            AntigravityModeSurface.Visibility = Visibility.Collapsed;
            return;
        }

        if (_antigravitySnapshot.CanMigrateToPerSkillEntries)
        {
            AntigravityModeBar.Severity = InfoBarSeverity.Warning;
            AntigravityModeBar.Title = "Antigravity 当前为整目录联接";
            AntigravityModeBar.Message = "~/.gemini/config/skills 整目录指向 ~/.agents/skills；仅写 exclude 可能仍会在 Antigravity 界面显示已关闭技能。切换为逐技能映射后将直接增删 skills.json 条目，不删除技能文件，且可随时恢复。";
            AntigravityModeActionButton.Content = "切换为逐技能映射";
            AntigravityModeActionButton.IsEnabled = !_libraryOperation && !_refreshing && !_harnessToggleInFlight;
            AntigravityModeBar.IsOpen = true;
            AntigravityModeSurface.Visibility = Visibility.Visible;
            return;
        }

        if (_antigravitySnapshot.CanRestoreGlobalSkillsLink)
        {
            AntigravityModeBar.Severity = InfoBarSeverity.Informational;
            AntigravityModeBar.Title = "Antigravity 已使用逐技能映射";
            AntigravityModeBar.Message = "开关直接增删 ~/.gemini/config/skills.json 条目；今后新放入 ~/.agents/skills 的技能需在此开启后才会在 Antigravity 显示。";
            AntigravityModeActionButton.Content = "恢复整目录联接";
            AntigravityModeActionButton.IsEnabled = !_libraryOperation && !_refreshing && !_harnessToggleInFlight;
            AntigravityModeBar.IsOpen = true;
            AntigravityModeSurface.Visibility = Visibility.Visible;
            return;
        }

        AntigravityModeBar.IsOpen = false;
        AntigravityModeSurface.Visibility = Visibility.Collapsed;
    }

    private void AntigravityModeActionButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_libraryOperation || _refreshing || _libraryFileAction || _dialogOpen || _harnessToggleInFlight || InCustomMode) return;
        if (_antigravitySnapshot is null) return;

        if (_antigravitySnapshot.CanMigrateToPerSkillEntries)
        {
            await MigrateAntigravityToPerSkillAsync();
        }
        else if (_antigravitySnapshot.CanRestoreGlobalSkillsLink)
        {
            await RestoreAntigravityGlobalLinkAsync();
        }
    }, nameof(AntigravityModeActionButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    internal async Task MigrateAntigravityToPerSkillAsync(bool skipConfirmation = false)
    {
        if (LibraryWritesBlocked || _antigravitySnapshot is null || InCustomMode) return;
        _libraryOperation = true;
        AntigravityModeActionButton.IsEnabled = false;
        try
        {
            var rootPath = _skillStore.SkillRootPath;
            var preview = await _antigravityStore.PreviewMigrateToPerSkillEntriesAsync(rootPath);
            if (!skipConfirmation)
            {
                var summary =
                    $"将把 {preview.TargetSkillsRoot} 的整目录联接切换为 skills.json 逐技能 entries 映射：\n\n" +
                    $"• 将新增 {preview.AddedEntryPaths.Count} 条启用条目\n" +
                    $"• 保持关闭 {preview.ExcludedSkills.Count} 个技能" +
                    (preview.ExcludedSkills.Count > 0 ? $"（{string.Join("、", preview.ExcludedSkills)}）" : string.Empty) + "\n" +
                    $"• 保留既有规则 {preview.PreservedEntryCount} 条（含 inherits 与非共享路径）\n" +
                    (preview.RemovedExcludes.Count > 0 ? $"• 清理不再需要的顶层 exclude {preview.RemovedExcludes.Count} 项\n" : string.Empty) +
                    "\n操作会先写入并校验 skills.json，再仅解除 ~/.gemini/config/skills 的联接壳，不会删除 ~/.agents/skills 中的任何技能文件。切换后可随时一键恢复整目录联接。\n" +
                    "注意：切换后新放入 ~/.agents/skills 的技能需在网关内开启 Antigravity 开关才会显示。";
                var result = await ShowLibraryDialogAsync("切换为 Antigravity 逐技能映射？", summary, "切换为逐技能映射");
                if (result != ContentDialogResult.Primary) return;
            }

            await _antigravityStore.MigrateToPerSkillEntriesAsync(rootPath, preview.ExpectedHash);
            await RefreshAsync();
            ShowStatus("已切换为 Antigravity 逐技能映射，请重启或新开 Antigravity 对话以生效。", InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            await RefreshAsync();
            ShowStatus("切换 Antigravity 逐技能映射失败（原文件已保留）：" + exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _libraryOperation = false;
            UpdateAntigravityModeBar();
        }
    }

    internal async Task RestoreAntigravityGlobalLinkAsync(bool skipConfirmation = false)
    {
        if (LibraryWritesBlocked || _antigravitySnapshot is null || InCustomMode) return;
        _libraryOperation = true;
        AntigravityModeActionButton.IsEnabled = false;
        try
        {
            var rootPath = _skillStore.SkillRootPath;
            var expectedHash = _antigravitySnapshot.Hash;
            if (!skipConfirmation)
            {
                var summary =
                    $"将把 {rootPath} 重新通过整目录联接挂载到 ~/.gemini/config/skills：\n\n" +
                    "• 仅当 ~/.gemini/config/skills 为空普通目录或不存在时才会执行\n" +
                    "• 移除指向 ~/.agents/skills 的普通逐技能 entries（保留 inherits 和非共享条目）\n" +
                    "• 将当前已关闭的共享技能写入顶层 exclude 以保持开关状态";
                var result = await ShowLibraryDialogAsync("恢复 Antigravity 整目录联接？", summary, "恢复整目录联接");
                if (result != ContentDialogResult.Primary) return;
            }

            await _antigravityStore.RestoreGlobalSkillsLinkAsync(rootPath, expectedHash);
            await RefreshAsync();
            ShowStatus("已恢复 Antigravity 整目录联接，请重启或新开 Antigravity 对话以生效。", InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            await RefreshAsync();
            ShowStatus("恢复 Antigravity 整目录联接失败：" + exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _libraryOperation = false;
            UpdateAntigravityModeBar();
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

    private void SaveButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (LibraryWritesBlocked) return;
        if (!_editing || _dialogOpen) return;
        SaveButton.IsEnabled = false;
        await SaveCurrentManifestAsync();
        SaveButton.IsEnabled = true;
    }, nameof(SaveButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    internal async Task<bool> SaveCurrentManifestAsync()
    {
        var skill = _selectedSkill;
        if (skill is null || !skill.CanEditManifest) return false;
        try
        {
            var normalizedContent = NormalizeEditorLineEndings(EditorTextBox.Text, _originalManifest);
            var updated = await EditLibraryFilesAsync(store => store.SaveManifestAsync(skill, normalizedContent, skill.ManifestHash));
            _originalManifest = await _skillStore.ReadManifestAsync(updated);
            _allSkills = await ReloadSkillsFromSnapshotsAsync();
            var selected = _allSkills.FirstOrDefault(item => string.Equals(item.DirectoryPath, updated.DirectoryPath, StringComparison.OrdinalIgnoreCase))
                ?? (updated with
                {
                    CodexStatus = skill.CodexStatus,
                    CodexEnabled = skill.CodexEnabled,
                    Antigravity = skill.Antigravity,
                    Dsh = skill.Dsh,
                });
            UpdateFilterCounts();
            RebuildCatalogCards();
            SetEditing(false);
            await LoadDetailAsync(selected);
            ShowStatus("SKILL.md 已保存，各客户端将读取最新内容。", InfoBarSeverity.Success);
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

    private void CancelEditButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (!await ConfirmLeaveEditorAsync()) return;
        SetEditing(false);
        EditorTextBox.Text = _originalManifest;
        _editorBaselineText = EditorTextBox.Text;
    }, nameof(CancelEditButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    internal async Task<bool> ConfirmLeaveEditorAsync()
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
            result = await GatewayDialog.ShowAsync(dialog);
        }
        finally
        {
            _dialogOpen = false;
        }
        if (result == ContentDialogResult.Primary) return await SaveCurrentManifestAsync();
        if (result != ContentDialogResult.Secondary) return false;

        SetEditing(false);
        EditorTextBox.Text = _originalManifest;
        _editorBaselineText = EditorTextBox.Text;
        return true;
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
            UpdateDetailHarnessControls(_selectedSkill);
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

        var compact = (PageRoot.ActualWidth > 0 ? PageRoot.ActualWidth : _requestedPageWidth) < CompactDetailThreshold;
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

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await RefreshAsync();
    }, nameof(RefreshButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void NewButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (LibraryWritesBlocked) return;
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
            result = await GatewayDialog.ShowAsync(dialog);
        }
        finally
        {
            _dialogOpen = false;
        }
        if (result != ContentDialogResult.Primary) return;

        try
        {
            var created = await EditLibraryFilesAsync(store => store.CreateAsync(name.Text, description.Text));
            await RefreshAsync();
            await OpenSkillDetailAsync(created);
            ShowStatus("已创建技能及 SKILL.md。", InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowStatus("创建失败：" + exception.Message, InfoBarSeverity.Error);
        }
    }, nameof(NewButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void ImportButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (LibraryWritesBlocked) return;
        if (_editing && !await ConfirmLeaveEditorAsync()) return;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, ((App)Application.Current).MainWindowHandle);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;
            var imported = await EditLibraryFilesAsync(store => store.ImportAsync(folder.Path));
            await RefreshAsync();
            await OpenSkillDetailAsync(imported);
            ShowStatus($"已导入技能 {imported.Title}。", InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowStatus("导入失败（未覆盖现有技能）：" + exception.Message, InfoBarSeverity.Error);
        }
    }, nameof(ImportButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void ExportButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_selectedSkill is null) return;
        await ExportSkillAsync(_selectedSkill);
    }, nameof(ExportButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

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

    private void DeleteButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_selectedSkill is null) return;
        await DeleteSkillAsync(_selectedSkill);
    }, nameof(DeleteButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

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
            result = await GatewayDialog.ShowAsync(dialog);
        }
        finally
        {
            _dialogOpen = false;
        }
        if (result != ContentDialogResult.Primary) return;

        try
        {
            var deletedTitle = skill.Title;
            if (LibraryWritesBlocked) return;
            if (InCustomMode)
                await LibraryCoordinator.DeleteAsync(skill.LibraryRevision!, _skillStore, skill);
            else
                await EditLibraryFilesAsync(async store =>
                {
                    await store.DeleteAsync(skill);
                    return true;
                });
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
            await RefreshAsync();
            ShowStatus("移至回收站失败，请检查当前入口状态：" + exception.Message, InfoBarSeverity.Error);
        }
    }

    private void OpenRootButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (LibraryWritesBlocked) return;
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
    }, nameof(OpenRootButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void OpenSkillFolderButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_selectedSkill is null) return;
        var message = await _shellService.OpenFolderAsync(_selectedSkill.DirectoryPath);
        if (message is not null) ShowStatus(message, InfoBarSeverity.Warning);
    }, nameof(OpenSkillFolderButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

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

    private void CardOpenDetailMenuItem_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is FrameworkElement { Tag: SkillCardViewModel card })
        {
            await OpenSkillDetailAsync(card.Item);
        }
    }, nameof(CardOpenDetailMenuItem_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void CardEditMenuItem_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is FrameworkElement { Tag: SkillCardViewModel card })
        {
            await OpenSkillDetailAsync(card.Item);
            EnterEditMode();
        }
    }, nameof(CardEditMenuItem_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void CardOpenFolderMenuItem_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is FrameworkElement { Tag: SkillCardViewModel card })
        {
            var message = await _shellService.OpenFolderAsync(card.Item.DirectoryPath);
            if (message is not null) ShowStatus(message, InfoBarSeverity.Warning);
        }
    }, nameof(CardOpenFolderMenuItem_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void CardExportMenuItem_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is FrameworkElement { Tag: SkillCardViewModel card })
        {
            await ExportSkillAsync(card.Item);
        }
    }, nameof(CardExportMenuItem_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void CardDeleteMenuItem_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is FrameworkElement { Tag: SkillCardViewModel card })
        {
            await DeleteSkillAsync(card.Item);
        }
    }, nameof(CardDeleteMenuItem_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void ShowStatus(string message, InfoBarSeverity severity)
    {
        StatusToast.Message = message;
        StatusToast.Severity = severity;
        StatusToast.IsOpen = true;
        SkillsStatusToastSurface.Visibility = Visibility.Visible;
        _statusToastTimer.Stop();
        _statusToastTimer.Start();
    }

    private void StatusToast_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (!sender.IsOpen) HideStatusToast();
    }

    private void StatusToastTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => UiAsyncEventGuard.RunSafe(() =>
    {
        HideStatusToast();
    }, nameof(StatusToastTimer_Tick));

    private void HideStatusToast()
    {
        _statusToastTimer.Stop();
        StatusToast.IsOpen = false;
        SkillsStatusToastSurface.Visibility = Visibility.Collapsed;
    }
}
