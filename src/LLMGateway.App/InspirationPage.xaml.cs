using LLMGateway.Core;
using LLMGateway.Core.Inspirations;
using LLMGateway.App.Markdown;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.ToDo;
using LLMGateway.Server.Media;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.System;

namespace LLMGateway.App;

public sealed partial class InspirationPage : Page, ISidebarPageNavigation, IProjectScopeAwarePage
{
    private IInspirationRepository? _repository;
    private IInspirationProjectRepository? _projectRepository;
    private IDataDirectoryProvider? _directories;
    private SqliteGatewayConfigurationRepository? _settingsRepository;
    private readonly ConcurrentDictionary<string, byte> _reviewInFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _autoReviewRequestedIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _deferredAutoReviewIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _todoExportsInFlight = new(StringComparer.Ordinal);
    private readonly ObservableCollection<InspirationCardViewModel> _cards = new();
    private readonly ObservableCollection<InspirationCardViewModel> _archivedCards = new();
    private readonly ObservableCollection<InspirationMergeCardViewModel> _mergeCards = new();
    private readonly HashSet<string> _mergeSelectedItemIds = new(StringComparer.Ordinal);
    private string _latestMergedPrompt = string.Empty;
    private static readonly HashSet<string> MergeImageMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/webp", "image/gif"
    };
    private readonly List<PendingCreateImage> _pendingCreateImages = new();
    private readonly TextBlock _contentMeasureBlock = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _editContentMeasureBlock = new() { TextWrapping = TextWrapping.Wrap };
    private readonly SemaphoreSlim _reviewConcurrency = new(2, 2);
    private readonly SemaphoreSlim _thumbnailConcurrency = new(4, 4);
    private readonly SemaphoreSlim _pageInitializationLock = new(1, 1);
    private readonly SemaphoreSlim _archivePurgeLock = new(1, 1);
    private readonly SemaphoreSlim _reviewModelLoadLock = new(1, 1);
    private readonly SemaphoreSlim _autoReviewPersistenceLock = new(1, 1);
    private const string ToDoLinkSettingPrefix = "Inspiration.ToDoLink.";
    private const string AutoReviewPendingIdsSettingKey = "Inspiration.AutoReview.PendingIds";
    private const long MaximumMergeImageBytes = 20L * 1024 * 1024;
    private static readonly TimeSpan ArchivePurgeCheckInterval = TimeSpan.FromHours(1);
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _archivePurgeTimer;
    private App? _subscribedApp;
    private MainWindowBackgroundRenderState _appearanceState;
    private bool _hasAppearanceState;
    private readonly HashSet<Border> _reviewCardSurfaces = [];
    private readonly HashSet<Border> _mergeCardSurfaces = [];
    private bool _pageLoaded;
    private bool _shutDown;
    private DateTime _lastArchivePurgeUtc = DateTime.MinValue;
    private bool _initialized;
    private bool _loadingSettings;
    private bool _loadingReviewModels;
    private bool _showArchived;
    private bool _mergeSelectionMode;
    private bool _notifyingMergeSelectionState;
    private bool _mergeGenerationInFlight;
    private bool _reviewReady;
    private string? _editingId;
    private string? _editingOriginalContent;
    private InspirationItem? _editingItem;
    private bool _editingIsReviewing;
    private InspirationPriority? _editingPriority;
    private int _loadVersion;
    private string? _preferredReviewModel;
    private string _currentWorkspaceId = InspirationWorkspace.Local;
    private ImageCopyToastController? _imageCopyToast;
    private bool _shouldScrollToTopAfterLoad;
    private bool _savingCreate;
    private WindowsAudioRecorder? _voiceRecorder;
    private CancellationTokenSource? _voiceTranscriptionCts;
    private bool _voiceRecording;
    private bool _voiceTranscribing;
    private int _voiceSelectionStart;
    private int _voiceSelectionLength;
    private readonly Windows.UI.ViewManagement.AccessibilitySettings _accessibilitySettings = new();
    private readonly LinearGradientBrush _createFocusBorderBrush;
    private readonly GradientStop _createFocusUnderlineStop;
    private readonly GradientStop _createFocusStrokeStop;
    private readonly LinearGradientBrush _editFocusBorderBrush;
    private readonly GradientStop _editFocusUnderlineStop;
    private readonly GradientStop _editFocusStrokeStop;

    public event Action<bool>? AlwaysOnTopChanged;
    public event Action<SidebarPageLevel>? PageLevelChanged;
    public event Action<bool>? MergeSelectionStateChanged;

    public void SetAlwaysOnTop(bool value) => PinSwitch.IsOn = value;

    public SidebarPageLevel PageLevel =>
        EditView.Visibility == Visibility.Visible ||
        ArchiveView.Visibility == Visibility.Visible ||
        MergeView.Visibility == Visibility.Visible
            ? SidebarPageLevel.Secondary
            : SidebarPageLevel.Primary;
    /// <summary>Whether the inspiration list is currently in merge-selection mode.</summary>
    public bool IsMergeSelectionActive => _mergeSelectionMode;


    public string CurrentProjectScopeId => _currentWorkspaceId;

    public Task<bool> SwitchProjectScopeAsync(string projectScopeId)
        => SwitchWorkspaceAsync(projectScopeId);

    /// <summary>
    /// Structured variant used by the sidebar window so project-switch refusals can be
    /// surfaced on whichever tab is currently visible.
    /// </summary>
    public async Task<ProjectScopeSwitchResult> SwitchProjectScopeTrackedAsync(string projectScopeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectScopeId);
        if (string.Equals(projectScopeId, _currentWorkspaceId, StringComparison.Ordinal))
            return new ProjectScopeSwitchResult(true);
        if (_mergeGenerationInFlight)
            return new ProjectScopeSwitchResult(false,
                "正在合并需求，请等生成完成后再切换项目。", RevealInspirationPage: true);

        if (EditView.Visibility == Visibility.Visible)
            return new ProjectScopeSwitchResult(false,
                "请先保存或返回灵感列表，再切换项目。", RevealInspirationPage: true);

        if (!string.IsNullOrWhiteSpace(ContentBox.Text) || _pendingCreateImages.Count > 0)
        {
            var switched = await SwitchWorkspaceAsync(projectScopeId);
            return switched
                ? new ProjectScopeSwitchResult(true)
                : new ProjectScopeSwitchResult(false,
                    "有未保存的灵感，未切换项目。", RevealInspirationPage: true);
        }

        return await SwitchWorkspaceAsync(projectScopeId)
            ? new ProjectScopeSwitchResult(true)
            : new ProjectScopeSwitchResult(false, "项目未切换。", RevealInspirationPage: true);
    }

    public async Task NavigateToPrimaryPageAsync()
    {
        if (EditView.Visibility == Visibility.Visible)
        {
            await ReturnFromEditorAsync();
            return;
        }

        if (ArchiveView.Visibility == Visibility.Visible)
        {
            _showArchived = false;
            ArchiveView.Visibility = Visibility.Collapsed;
            MainView.Visibility = Visibility.Visible;
            NotifyPageLevelChanged();
            _shouldScrollToTopAfterLoad = true;
            await LoadItemsAsync();
            return;
        }

        if (MergeView.Visibility == Visibility.Visible)
        {
            if (_mergeGenerationInFlight)
                return;

            MergeView.Visibility = Visibility.Collapsed;
            MainView.Visibility = Visibility.Visible;
            NotifyPageLevelChanged();
        }
    }

    private void NotifyPageLevelChanged()
    {
        AttachmentGestureController.CancelPendingForPage();
        PageLevelChanged?.Invoke(PageLevel);
    }

    /// <summary>Public entry used by the window header to leave merge-selection mode.</summary>
    public void CancelMergeSelection()
    {
        if (_mergeGenerationInFlight) return;
        if (MergeView.Visibility == Visibility.Visible)
        {
            MergeView.Visibility = Visibility.Collapsed;
            MainView.Visibility = Visibility.Visible;
            NotifyPageLevelChanged();
        }
        CancelMergeSelectionMode();
    }

    private void NotifyMergeSelectionStateChanged()
    {
        if (_notifyingMergeSelectionState) return;
        _notifyingMergeSelectionState = true;
        try
        {
            MergeSelectionStateChanged?.Invoke(_mergeSelectionMode);
        }
        finally
        {
            _notifyingMergeSelectionState = false;
        }
    }


    public InspirationPage()
    {
        InitializeComponent();
        _createFocusBorderBrush = CreateFocusBorderBrush(out _createFocusUnderlineStop, out _createFocusStrokeStop);
        _editFocusBorderBrush = CreateFocusBorderBrush(out _editFocusUnderlineStop, out _editFocusStrokeStop);
        UpdateCreateSaveStateIndicator();
        UpdateEditSaveStateIndicator();
        ContentBox.TextChanged += (_, _) =>
        {
            CreateVoiceError.Visibility = Visibility.Collapsed;
            UpdateContentBoxHeight();
            UpdateCreateSaveStateIndicator();
        };
        ContentBox.SizeChanged += (_, args) =>
        {
            if (Math.Abs(args.NewSize.Width - args.PreviousSize.Width) > 0.5)
                UpdateContentBoxHeight();
        };
        EditContentBox.TextChanged += (_, _) =>
        {
            UpdateEditContentBoxHeight();
            UpdateEditSaveStateIndicator();
        };
        EditContentBox.SizeChanged += (_, args) =>
        {
            if (Math.Abs(args.NewSize.Width - args.PreviousSize.Width) > 0.5)
                UpdateEditContentBoxHeight();
        };
        ActualThemeChanged += (_, _) =>
        {
            UpdateCreateSaveStateIndicator();
            UpdateEditSaveStateIndicator();
        };
        ItemsListView.ItemsSource = _cards;
        ArchivedItemsListView.ItemsSource = _archivedCards;
        MergeSelectedItemsList.ItemsSource = _mergeCards;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        _imageCopyToast = new ImageCopyToastController(ImageCopiedToast, ImageCopiedToastText, DispatcherQueue);
        _archivePurgeTimer = DispatcherQueue.CreateTimer();
        _archivePurgeTimer.Interval = ArchivePurgeCheckInterval;
        _archivePurgeTimer.IsRepeating = true;
        _archivePurgeTimer.Tick += OnArchivePurgeTick;
    }

    public void Initialize(
        IInspirationRepository repository,
        IInspirationProjectRepository projectRepository,
        IDataDirectoryProvider directories)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _projectRepository = projectRepository ?? throw new ArgumentNullException(nameof(projectRepository));
        _directories = directories ?? throw new ArgumentNullException(nameof(directories));
        _settingsRepository = new SqliteGatewayConfigurationRepository(directories);
    }

    public string CurrentWorkspaceId => _currentWorkspaceId;
    public ObservableCollection<InspirationMergeCardViewModel> MergeCards => _mergeCards;

    internal void ApplyAppearanceState(MainWindowBackgroundRenderState state)
    {
        _appearanceState = state;
        _hasAppearanceState = true;
        MaterialSurface.Apply(CreateImagePreviewArea, state, floating: false);
        MaterialSurface.Apply(EditReviewResultSurface, state, floating: false);
        MaterialSurface.Apply(MergePromptSurface, state, floating: false);
        MaterialSurface.Apply(ImageCopiedToast, state);
        foreach (var border in _reviewCardSurfaces)
            ApplyTemplateCard(border);
        foreach (var border in _mergeCardSurfaces)
            ApplyTemplateCard(border);
    }

    private void InspirationCardSurface_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border border && _reviewCardSurfaces.Add(border))
            ApplyTemplateCard(border);
    }

    private void InspirationMergeCardSurface_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border border && _mergeCardSurfaces.Add(border))
            ApplyTemplateCard(border);
    }

    private void ApplyTemplateCard(Border border)
    {
        if (!_hasAppearanceState) return;
        MaterialSurface.Apply(border, _appearanceState, floating: false);
        if (_reviewCardSurfaces.Contains(border) && border.Child is Grid card &&
            card.FindName("ReviewStatusOutline") is Border outline && card.FindName("ReviewStatusGlow") is Image glow)
        {
            // Native glass owns the upper-left reflection. Only the soft inner rim conveys review status.
            var glass = _appearanceState.EffectiveMaterialStyle == WindowMaterialStyle.LiquidGlass;
            outline.Visibility = glass ? Visibility.Collapsed : Visibility.Visible;
            glow.Visibility = glass ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ReviewGlowHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // A stretching square image must not participate in ListView row measurement.
        if (sender is Canvas { Children.Count: 1 } canvas && canvas.Children[0] is Image rim)
        {
            rim.Width = e.NewSize.Width;
            rim.Height = e.NewSize.Height;
        }
    }

    private void InspirationCardSurface_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border border && (_reviewCardSurfaces.Remove(border) || _mergeCardSurfaces.Remove(border)))
            MaterialSurface.Restore(border);
    }

    public void ClearAutoReviewTracking(IEnumerable<string> itemIds)
    {
        foreach (var id in itemIds)
        {
            _autoReviewRequestedIds.TryRemove(id, out _);
            _deferredAutoReviewIds.TryRemove(id, out _);
        }
    }

    public async Task<bool> SwitchWorkspaceAsync(string workspaceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        if (string.Equals(workspaceId, _currentWorkspaceId, StringComparison.Ordinal)) return true;
        if (_mergeGenerationInFlight)
        {
            ShowStatus("正在合并需求，请等生成完成后再切换项目。", InfoBarSeverity.Warning);
            return false;
        }

        if (EditView.Visibility == Visibility.Visible)
        {
            ShowStatus("请先保存或返回灵感列表，再切换项目。", InfoBarSeverity.Warning);
            return false;
        }

        if (!string.IsNullOrWhiteSpace(ContentBox.Text) || _pendingCreateImages.Count > 0)
        {
            var dialog = new ContentDialog
            {
                Title = "有未保存的灵感",
                Content = "切换项目前，要怎么处理当前内容？",
                PrimaryButtonText = "保存并切换",
                SecondaryButtonText = "放弃并切换",
                CloseButtonText = "继续编辑",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            };
            var result = await GatewayDialog.ShowAsync(dialog);
            if (result == ContentDialogResult.Primary)
            {
                if (!await SaveCurrentAsync()) return false;
            }
            else if (result == ContentDialogResult.Secondary)
            {
                ContentBox.Text = string.Empty;
                _pendingCreateImages.Clear();
                RefreshPendingCreateImages();
            }
            else
            {
                return false;
            }
        }

        CancelMergeSelectionMode();
        _currentWorkspaceId = workspaceId;
        _showArchived = false;
        MainView.Visibility = Visibility.Visible;
        ArchiveView.Visibility = Visibility.Collapsed;
        EditView.Visibility = Visibility.Collapsed;
        MergeView.Visibility = Visibility.Collapsed;
        NotifyPageLevelChanged();
        _shouldScrollToTopAfterLoad = true;
        Refresh();
        return true;
    }

    public async Task<bool> ShowWorkspacePageAsync(string workspaceId)
    {
        if (EditView.Visibility == Visibility.Visible)
        {
            ShowStatus("请先保存或返回灵感列表，再切换项目。", InfoBarSeverity.Warning);
            return false;
        }

        var workspaceChanged = !string.Equals(workspaceId, _currentWorkspaceId, StringComparison.Ordinal);
        if (workspaceChanged && !await SwitchWorkspaceAsync(workspaceId))
            return false;

        _showArchived = false;
        CancelMergeSelectionMode();
        MainView.Visibility = Visibility.Visible;
        ArchiveView.Visibility = Visibility.Collapsed;
        EditView.Visibility = Visibility.Collapsed;
        MergeView.Visibility = Visibility.Collapsed;
        NotifyPageLevelChanged();
        if (!workspaceChanged)
            Refresh();
        return true;
    }

    public async Task<bool> ShowArchiveForWorkspaceAsync(string workspaceId)
    {
        if (!string.Equals(workspaceId, _currentWorkspaceId, StringComparison.Ordinal) &&
            !await SwitchWorkspaceAsync(workspaceId))
            return false;

        if (EditView.Visibility == Visibility.Visible)
        {
            ShowStatus("请先保存或返回灵感列表，再查看归档。", InfoBarSeverity.Warning);
            return false;
        }

        _showArchived = true;
        CancelMergeSelectionMode();
        MainView.Visibility = Visibility.Collapsed;
        EditView.Visibility = Visibility.Collapsed;
        ArchiveView.Visibility = Visibility.Visible;
        MergeView.Visibility = Visibility.Collapsed;
        NotifyPageLevelChanged();
        await LoadItemsAsync();
        return true;
    }

    public void Refresh()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(Refresh);
            return;
        }

        _ = RefreshPageAsync();
    }

    private async Task RefreshPageAsync()
    {
        if (_shutDown) return;
        if (_initialized)
        {
            await LoadReviewModelsAsync();
            if (_reviewReady)
                _deferredAutoReviewIds.Clear();
        }
        await LoadItemsAsync();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_shutDown || _pageLoaded) return;
        _pageLoaded = true;
        if (Application.Current is App app)
        {
            _subscribedApp = app;
            app.GatewayStatusChanged += OnGatewayStatusChanged;
            app.InspirationReviewModelChanged += OnInspirationReviewModelChanged;
        }

        _archivePurgeTimer.Start();
        Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => StopObserving();

    internal void Shutdown()
    {
        if (_shutDown) return;
        _shutDown = true;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        _archivePurgeTimer.Tick -= OnArchivePurgeTick;
        StopObserving();
    }

    private void StopObserving()
    {
        if (!_pageLoaded) return;
        _pageLoaded = false;
        Interlocked.Increment(ref _loadVersion);
        _archivePurgeTimer.Stop();
        if (_subscribedApp is { } app)
        {
            app.GatewayStatusChanged -= OnGatewayStatusChanged;
            app.InspirationReviewModelChanged -= OnInspirationReviewModelChanged;
            _subscribedApp = null;
        }

        CancelVoiceInput();
        AttachmentGestureController.CancelPendingForPage();
        _imageCopyToast?.Hide();
    }

    private void OnArchivePurgeTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (!_pageLoaded) return;
        _ = UiAsyncEventGuard.RunSafeAsync(PurgeExpiredArchivesOnlyAsync, "InspirationPage.ArchivePurgeTimer");
    }

    private async Task LoadReviewSettingsAsync()
    {
        var settings = _settingsRepository!;
        var autoReview = await settings.GetAppSettingAsync("Inspiration.AutoReview");
        _preferredReviewModel = await settings.GetAppSettingAsync("Inspiration.ReviewModel");
        var pendingAutoReviewIds = await settings.GetAppSettingAsync(AutoReviewPendingIdsSettingKey);
        if (!string.IsNullOrWhiteSpace(pendingAutoReviewIds))
        {
            try
            {
                foreach (var id in JsonSerializer.Deserialize<string[]>(pendingAutoReviewIds) ?? [])
                {
                    if (!string.IsNullOrWhiteSpace(id) && id.Length <= 128)
                        _autoReviewRequestedIds.TryAdd(id, 0);
                }
            }
            catch (JsonException)
            {
                await settings.SetAppSettingAsync(AutoReviewPendingIdsSettingKey, "[]");
            }
        }
        _loadingSettings = true;
        try
        {
            var enabled = string.Equals(autoReview, "true", StringComparison.OrdinalIgnoreCase);
            FooterAutoReviewSwitch.IsOn = enabled;
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    private async Task LoadReviewModelsAsync()
    {
        await _reviewModelLoadLock.WaitAsync();
        try
        {
            await LoadReviewModelsCoreAsync();
        }
        finally
        {
            _reviewModelLoadLock.Release();
        }
    }

    private async Task LoadReviewModelsCoreAsync()
    {
        _loadingReviewModels = true;
        _reviewReady = false;
        try
        {
            _preferredReviewModel = await _settingsRepository!.GetAppSettingAsync("Inspiration.ReviewModel");
            var app = Application.Current as App;
            _reviewReady = app?.GatewayRunning == true &&
                           app.InspirationReviewModelAvailable &&
                           string.Equals(app.InspirationReviewModelId, _preferredReviewModel, StringComparison.OrdinalIgnoreCase) &&
                           !string.IsNullOrWhiteSpace(_preferredReviewModel);
            if (_reviewReady)
                _deferredAutoReviewIds.Clear();
        }
        catch (Exception exception)
        {
            _reviewReady = false;
            ShowStatus("无法读取评审设置：" + exception.Message, InfoBarSeverity.Warning);
        }
        finally
        {
            _loadingReviewModels = false;
        }
    }

    private async Task<string?> PersistAutoReviewRequestsAsync()
    {
        if (_settingsRepository is null) return "无法保存设置。";
        try
        {
            await _autoReviewPersistenceLock.WaitAsync();
            try
            {
                var ids = _autoReviewRequestedIds.Keys.OrderBy(static id => id, StringComparer.Ordinal).ToArray();
                await _settingsRepository.SetAppSettingAsync(
                    AutoReviewPendingIdsSettingKey,
                    JsonSerializer.Serialize(ids));
            }
            finally
            {
                _autoReviewPersistenceLock.Release();
            }
            return null;
        }
        catch (Exception exception)
        {
            return exception.Message;
        }
    }


    private void OnGatewayStatusChanged()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(OnGatewayStatusChanged);
            return;
        }
        if (!_pageLoaded) return;
        if (Application.Current is App app && app.GatewayRunning)
            _ = ReloadModelsAndResumeAsync();
        else
            _reviewReady = false;
    }

    private void OnInspirationReviewModelChanged()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(OnInspirationReviewModelChanged);
            return;
        }
        if (_pageLoaded) _ = ReloadModelsAndResumeAsync();
    }

    private async Task ReloadModelsAndResumeAsync()
    {
        await LoadReviewModelsAsync();
        if (!_pageLoaded) return;
        if (_reviewReady)
            _deferredAutoReviewIds.Clear();
        await LoadItemsAsync();
    }

    private void AutoReviewSwitch_Toggled(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_loadingSettings) return;
        if (sender is not ToggleSwitch source) return;
        var enabled = source.IsOn;
        if (!_initialized || _settingsRepository is null) return;
        try
        {
            await _settingsRepository.SetAppSettingAsync("Inspiration.AutoReview", enabled ? "true" : "false");
            if (enabled)
            {
                if (!_reviewReady && !_loadingReviewModels)
                    await LoadReviewModelsAsync();
                if (_reviewReady)
                {
                    _deferredAutoReviewIds.Clear();
                    if (ItemsListView.ItemsSource is IEnumerable<InspirationCardViewModel> cards)
                        ResumeRequestedAutoReviewQueue(cards.Select(static card => card.Item).ToArray());
                }
            }
        }
        catch (Exception exception)
        {
            ShowStatus("保存自动评审设置失败：" + exception.Message, InfoBarSeverity.Error);
        }
    }, nameof(AutoReviewSwitch_Toggled), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private async Task PurgeExpiredArchivesOnlyAsync()
    {
        var repository = _repository;
        if (repository is null || !_pageLoaded) return;
        await _archivePurgeLock.WaitAsync();
        try
        {
            if (!_pageLoaded) return;
            var now = DateTime.UtcNow;
            if (now - _lastArchivePurgeUtc >= ArchivePurgeCheckInterval)
            {
                _lastArchivePurgeUtc = now;
                var purged = await repository.PurgeExpiredArchivedAsync(now);
                if (purged > 0)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!_pageLoaded) return;
                        ShowStatus($"已自动删除超过 7 天的归档灵感（{purged} 条）。", InfoBarSeverity.Informational);
                        _ = LoadItemsAsync();
                    });
                }
            }
        }
        catch (Exception exception)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_pageLoaded)
                    ShowStatus("自动清理过期归档失败：" + exception.Message, InfoBarSeverity.Warning);
            });
        }
        finally
        {
            _archivePurgeLock.Release();
        }
    }

    private async Task LoadItemsAsync()
    {
        if (_shutDown) return;
        var repository = _repository;
        if (repository is null) return;
        var version = Interlocked.Increment(ref _loadVersion);
        var purgedArchiveCount = 0;
        string? archivePurgeError = null;
        try
        {
            if (!_initialized)
            {
                await _pageInitializationLock.WaitAsync();
                try
                {
                    if (!_initialized)
                    {
                        await repository.InitializeAsync();
                        await _settingsRepository!.InitializeAsync();
                        await LoadReviewSettingsAsync();
                        _initialized = true;
                        await LoadReviewModelsAsync();
                    }
                }
                finally
                {
                    _pageInitializationLock.Release();
                }
            }

            await _archivePurgeLock.WaitAsync();
            try
            {
                var now = DateTime.UtcNow;
                if (now - _lastArchivePurgeUtc >= ArchivePurgeCheckInterval)
                {
                    _lastArchivePurgeUtc = now;
                    try
                    {
                        purgedArchiveCount = await repository.PurgeExpiredArchivedAsync(now);
                    }
                    catch (Exception exception)
                    {
                        archivePurgeError = exception.Message;
                    }
                }
            }
            finally
            {
                _archivePurgeLock.Release();
            }

            var all = await repository.ListAsync(_currentWorkspaceId, includeArchived: true);
            if (version != Volatile.Read(ref _loadVersion)) return;
            SynchronizeCards(_cards, InspirationCardSortPolicy.Sort(all.Where(static item => item.ArchivedAtUtc is null)));
            SynchronizeCards(_archivedCards, InspirationCardSortPolicy.SortArchived(all.Where(static item => item.ArchivedAtUtc is not null)));
            EnsureListViewScrollToTop();
            var activeIds = _cards.Select(static card => card.Item.Id).ToHashSet(StringComparer.Ordinal);
            _mergeSelectedItemIds.RemoveWhere(id => !activeIds.Contains(id));
            UpdateMergeSelectionBindings();
            var visibleCards = _showArchived ? _archivedCards : _cards;
            _ = LoadCardThumbnailsAsync(visibleCards.ToArray());
            ArchiveTitleText.Text = $"归档 ({_archivedCards.Count})";
            ArchiveEmptyText.Visibility = _archivedCards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_editingId is { } editingId)
            {
                var refreshed = all.FirstOrDefault(item => string.Equals(item.Id, editingId, StringComparison.Ordinal));
                if (refreshed is not null)
                {
                    _editingItem = refreshed;
                    RefreshEditorReview(refreshed);
                }
            }
            if (purgedArchiveCount > 0)
                ShowStatus($"已自动删除超过 7 天的归档灵感（{purgedArchiveCount} 条）。", InfoBarSeverity.Informational);
            else if (!string.IsNullOrWhiteSpace(archivePurgeError))
                ShowStatus("自动清理过期归档失败：" + archivePurgeError, InfoBarSeverity.Warning);
            ResumeRequestedAutoReviewQueue(all);
        }
        catch (Exception exception)
        {
            if (version != Volatile.Read(ref _loadVersion)) return;
            ShowStatus("读取灵感失败：" + exception.Message, InfoBarSeverity.Error);
        }
    }

    private static void SynchronizeCards(
        ObservableCollection<InspirationCardViewModel> target,
        IEnumerable<InspirationItem> source)
    {
        var desired = source.ToArray();
        for (var index = 0; index < desired.Length; index++)
        {
            var item = desired[index];
            var existingIndex = -1;
            for (var candidateIndex = index; candidateIndex < target.Count; candidateIndex++)
            {
                if (string.Equals(target[candidateIndex].Item.Id, item.Id, StringComparison.Ordinal))
                {
                    existingIndex = candidateIndex;
                    break;
                }
            }

            if (existingIndex == index)
            {
                target[index].Update(item);
            }
            else if (existingIndex >= 0)
            {
                var card = target[existingIndex];
                card.Update(item);
                target.Move(existingIndex, index);
            }
            else
            {
                target.Insert(index, new InspirationCardViewModel(item));
            }
        }

        while (target.Count > desired.Length)
            target.RemoveAt(target.Count - 1);
    }

    private void VoiceInput_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_voiceTranscribing)
            return;

        if (_voiceRecording)
        {
            await StopVoiceRecordingAndTranscribeAsync();
            return;
        }

        await StartVoiceRecordingAsync();
    }, nameof(VoiceInput_Click), _ =>
    {
        CancelVoiceInput();
        ShowStatus("语音输入发生异常，请重试。", InfoBarSeverity.Error);
    });

    private async Task StartVoiceRecordingAsync()
    {
        var box = ContentBox;
        var error = CreateVoiceError;
        error.Visibility = Visibility.Collapsed;
        if (_shutDown || !_pageLoaded || box.XamlRoot is null || box.IsReadOnly || !box.IsEnabled)
            return;

        var transcriptionService = (Application.Current as App)?.GetEmbeddedGatewayServices()
            ?.GetService<InternalVoiceTranscriptionService>();
        if (transcriptionService is null)
        {
            error.Text = "网关未运行，请先启动网关后再使用语音输入。";
            error.Visibility = Visibility.Visible;
            return;
        }

        var configuredModel = _settingsRepository is null
            ? null
            : await _settingsRepository.GetAppSettingAsync(InternalModelPickerCatalog.VoiceInputModelSettingKey);
        if (string.IsNullOrWhiteSpace(configuredModel))
        {
            error.Text = "尚未选择语音输入 ASR 模型，请先前往「路由」页选择。";
            error.Visibility = Visibility.Visible;
            return;
        }

        _voiceSelectionStart = box.SelectionStart;
        _voiceSelectionLength = box.SelectionLength;

        var recorder = new WindowsAudioRecorder();
        recorder.MaxDurationReached += OnVoiceMaxDurationReached;
        try
        {
            recorder.Start();
        }
        catch (Exception exception)
        {
            recorder.MaxDurationReached -= OnVoiceMaxDurationReached;
            recorder.Dispose();
            error.Text = exception.Message;
            error.Visibility = Visibility.Visible;
            return;
        }

        _voiceRecorder = recorder;
        _voiceRecording = true;
        UpdateVoiceButtonVisualState();
        error.Text = "正在录音，再次点击按钮停止并转写…";
        error.Visibility = Visibility.Visible;
    }

    private void OnVoiceMaxDurationReached()
    {
        DispatcherQueue?.TryEnqueue(() => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
        {
            if (_voiceRecording && !_voiceTranscribing)
                await StopVoiceRecordingAndTranscribeAsync();
        }, nameof(OnVoiceMaxDurationReached)));
    }

    private async Task StopVoiceRecordingAndTranscribeAsync()
    {
        if (!_voiceRecording || _voiceRecorder is null)
            return;

        var box = ContentBox;
        var error = CreateVoiceError;
        var recorder = _voiceRecorder;
        _voiceRecorder = null;
        _voiceRecording = false;
        recorder.MaxDurationReached -= OnVoiceMaxDurationReached;

        byte[] waveBytes;
        try
        {
            waveBytes = recorder.StopAndGetWaveBytes();
        }
        finally
        {
            recorder.Dispose();
        }

        if (waveBytes.Length <= 44)
        {
            UpdateVoiceButtonVisualState();
            error.Text = "未录到有效声音，请重试。";
            error.Visibility = Visibility.Visible;
            return;
        }

        var transcriptionService = (Application.Current as App)?.GetEmbeddedGatewayServices()
            ?.GetService<InternalVoiceTranscriptionService>();
        if (transcriptionService is null)
        {
            UpdateVoiceButtonVisualState();
            error.Text = "网关已停止运行，无法完成语音转写。";
            error.Visibility = Visibility.Visible;
            return;
        }

        var configuredModel = _settingsRepository is null
            ? null
            : await _settingsRepository.GetAppSettingAsync(InternalModelPickerCatalog.VoiceInputModelSettingKey);
        if (string.IsNullOrWhiteSpace(configuredModel))
        {
            UpdateVoiceButtonVisualState();
            error.Text = "尚未选择语音输入 ASR 模型，请先前往「路由」页选择。";
            error.Visibility = Visibility.Visible;
            return;
        }

        _voiceTranscribing = true;
        UpdateVoiceButtonVisualState();
        error.Text = "正在使用 ASR 模型转写…";
        error.Visibility = Visibility.Visible;

        var cts = new CancellationTokenSource();
        _voiceTranscriptionCts = cts;
        try
        {
            var result = await transcriptionService.TranscribeAsync(configuredModel, waveBytes, cts.Token);
            if (_shutDown || !_pageLoaded || cts.IsCancellationRequested)
                return;

            if (!result.Succeeded)
            {
                error.Text = result.ErrorMessage ?? "语音转写失败，请重试。";
                error.Visibility = Visibility.Visible;
                return;
            }

            var transcript = result.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(transcript))
            {
                error.Text = "未识别到语音内容。";
                error.Visibility = Visibility.Visible;
                return;
            }

            InsertTranscribedText(box, transcript, _voiceSelectionStart, _voiceSelectionLength);
            error.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            // Cancelled by page unload or navigation.
        }
        finally
        {
            if (ReferenceEquals(_voiceTranscriptionCts, cts))
                _voiceTranscriptionCts = null;
            cts.Dispose();
            _voiceTranscribing = false;
            if (!_shutDown)
                UpdateVoiceButtonVisualState();
        }
    }

    private static void InsertTranscribedText(TextBox box, string transcript, int savedStart, int savedLength)
    {
        var current = box.Text ?? string.Empty;
        var start = Math.Clamp(savedStart, 0, current.Length);
        var length = Math.Clamp(savedLength, 0, current.Length - start);
        var updated = current.Remove(start, length).Insert(start, transcript);
        box.Text = updated;
        box.Focus(FocusState.Programmatic);
        box.Select(start + transcript.Length, 0);
    }

    private void CancelVoiceInput()
    {
        if (_voiceRecorder is { } recorder)
        {
            _voiceRecorder = null;
            recorder.MaxDurationReached -= OnVoiceMaxDurationReached;
            recorder.Dispose();
        }

        if (_voiceTranscriptionCts is { } cts)
        {
            _voiceTranscriptionCts = null;
            try { cts.Cancel(); } catch { }
        }

        _voiceRecording = false;
        _voiceTranscribing = false;
        if (!_shutDown)
            UpdateVoiceButtonVisualState();
    }

    private void UpdateVoiceButtonVisualState()
    {
        const string micGlyph = "\uE720";
        const string stopGlyph = "\uE71A";
        const string defaultTip = "点击开始/停止语音输入（使用路由页配置的 ASR 模型）";

        CreateVoiceIcon.Glyph = _voiceRecording ? stopGlyph : micGlyph;
        CreateVoiceButton.IsEnabled = !_voiceTranscribing;
        ToolTipService.SetToolTip(CreateVoiceButton, _voiceRecording
            ? "点击停止录音并转写"
            : _voiceTranscribing ? "正在转写…" : defaultTip);
    }

    private void CreateSaveButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await SaveCurrentAsync();
    }, nameof(CreateSaveButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void ContentBox_KeyDown(object sender, KeyRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if ((GetKeyState(0x11) & 0x8000) != 0 && e.Key == VirtualKey.V && ClipboardContainsImage())
        {
            e.Handled = true;
            await PasteClipboardImageAsync(sender);
            return;
        }

        if (e.Key != VirtualKey.S || (GetKeyState(0x11) & 0x8000) == 0) return;
        e.Handled = true;
        if (ReferenceEquals(sender, EditContentBox))
            await SaveEditedInspirationAsync();
        else
            await SaveCurrentAsync();
    }, nameof(ContentBox_KeyDown), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private static bool ClipboardContainsImage()
    {
        try
        {
            return Clipboard.GetContent().Contains(StandardDataFormats.Bitmap);
        }
        catch
        {
            return false;
        }
    }

    private async Task PasteClipboardImageAsync(object sender)
    {
        try
        {
            var image = await ReadClipboardImageAsync();
            if (ReferenceEquals(sender, ContentBox))
            {
                if (_pendingCreateImages.Count >= SqliteInspirationRepository.MaximumAttachmentsPerItem)
                    throw new InvalidOperationException($"每条灵感最多添加 {SqliteInspirationRepository.MaximumAttachmentsPerItem} 张图片。");
                var currentBytes = _pendingCreateImages.Sum(static pending => pending.Bytes.LongLength);
                if (currentBytes + image.Bytes.LongLength > SqliteInspirationRepository.MaximumTotalAttachmentBytes)
                    throw new InvalidOperationException("每条灵感的图片总大小不能超过 20 MiB。");

                var preview = await CreateBitmapImageAsync(image.Bytes, 384);
                _pendingCreateImages.Add(new PendingCreateImage(
                    image.Bytes, image.MediaType, image.Extension, preview));
                RefreshPendingCreateImages();
                return;
            }

            if (!ReferenceEquals(sender, EditContentBox) || _editingItem is null || _repository is null)
                return;

            await AddImageAttachmentAsync(_editingItem, image);
            _editingItem = await _repository.GetAsync(_editingItem.WorkspaceId, _editingItem.Id) ?? _editingItem;
            await PopulateEditorAttachmentsAsync(_editingItem);
            await LoadItemsAsync();
            EditStatusText.Text = "图片已添加到附件。";
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(sender, EditContentBox))
                EditStatusText.Text = "粘贴图片失败：" + exception.Message;
            else
                ShowStatus("粘贴图片失败：" + exception.Message, InfoBarSeverity.Warning);
        }
    }

    private void RefreshPendingCreateImages()
    {
        PendingCreateImagesPanel.Children.Clear();
        UpdateCreateSaveStateIndicator();
        if (_pendingCreateImages.Count == 0)
        {
            CreateImagePreviewArea.Visibility = Visibility.Collapsed;
            return;
        }

        CreateImagePreviewArea.Visibility = Visibility.Visible;
        for (var index = 0; index < _pendingCreateImages.Count; index++)
        {
            var tile = new Grid { Width = 88, Height = 68 };
            var pendingImage = _pendingCreateImages[index];
            var image = new Image
            {
                Source = pendingImage.Preview,
                Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill
            };
            AttachImageGesture(image, new AttachmentGestureTarget(
                "尚未保存的灵感图片" + pendingImage.Extension,
                null,
                pendingImage.Bytes));
            tile.Children.Add(image);
            var removeButton = new Button
            {
                Content = "×",
                Tag = index,
                Width = 24,
                Height = 24,
                MinWidth = 24,
                MinHeight = 24,
                Padding = new Thickness(0),
                FontSize = 16,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(220, 24, 26, 30)),
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 255, 255))
            };
            removeButton.Click += PendingCreateImageRemoveButton_Click;
            tile.Children.Add(removeButton);
            PendingCreateImagesPanel.Children.Add(new Border
            {
                Width = 90,
                Height = 70,
                Padding = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 75, 80, 88)),
                Child = tile
            });
        }
    }

    private void PendingCreateImageRemoveButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not int index ||
            index < 0 || index >= _pendingCreateImages.Count)
            return;

        _pendingCreateImages.RemoveAt(index);
        RefreshPendingCreateImages();
        ShowStatus("已移除图片。", InfoBarSeverity.Informational);
    }

    private static async Task<BitmapImage> CreateBitmapImageAsync(byte[] bytes, int decodePixelWidth)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            writer.DetachStream();
        }

        stream.Seek(0);
        var bitmap = new BitmapImage { DecodePixelWidth = decodePixelWidth };
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }

    private AttachmentGestureTarget CreateGestureTarget(InspirationAttachment attachment)
        => new(
            attachment.FileName,
            _directories?.GetFilePath(attachment.RelativePath),
            null);

    private void AttachImageGesture(FrameworkElement element, AttachmentGestureTarget target)
        => AttachImageGesture(element, () => target);

    private void AttachImageGesture(FrameworkElement element, Func<AttachmentGestureTarget> getTarget)
    {
        _ = AttachmentGestureController.Attach(
            element,
            DispatcherQueue,
            () =>
            {
                var target = getTarget();
                return AttachmentImageActions.PreviewAsync(XamlRoot, target.FileName, target.FilePath, target.ImageBytes);
            },
            async () =>
            {
                var target = getTarget();
                await AttachmentImageActions.CopyAsync(target.FileName, target.FilePath, target.ImageBytes);
                _imageCopyToast?.ShowSuccess();
            },
            exception =>
            {
                var message = "附图操作失败：" + exception.Message;
                _imageCopyToast?.ShowFailure(message);
                if (EditView.Visibility == Visibility.Visible)
                    EditStatusText.Text = message;
            });
    }

    private async Task LoadCardThumbnailsAsync(IReadOnlyCollection<InspirationCardViewModel> cards)
    {
        await Task.WhenAll(cards.Select(LoadCardThumbnailAsync));
    }

    private async Task LoadCardThumbnailAsync(InspirationCardViewModel card)
    {
        if (_directories is null) return;
        var attachment = card.Item.Attachments.FirstOrDefault();
        if (attachment is null || !card.TryBeginThumbnailLoad(attachment.Id)) return;

        var acquired = false;
        try
        {
            await _thumbnailConcurrency.WaitAsync();
            acquired = true;
            var file = await StorageFile.GetFileFromPathAsync(_directories.GetFilePath(attachment.RelativePath));
            using var stream = await file.OpenReadAsync();
            var bitmap = new BitmapImage { DecodePixelWidth = 192 };
            await bitmap.SetSourceAsync(stream);
            card.SetThumbnailSource(attachment.Id, bitmap);
        }
        catch
        {
            card.SetThumbnailSource(attachment.Id, null);
        }
        finally
        {
            if (acquired) _thumbnailConcurrency.Release();
        }
    }

    private async Task<bool> SaveCurrentAsync()
    {
        if (_repository is null || _savingCreate) return false;
        var parsed = InspirationContent.Parse(ContentBox.Text);
        if (string.IsNullOrWhiteSpace(parsed.Body))
        {
            ShowStatus("先写下一段灵感内容，再保存。", InfoBarSeverity.Warning);
            ContentBox.Focus(FocusState.Programmatic);
            return false;
        }

        _savingCreate = true;
        CreateSaveButton.IsEnabled = false;
        try
        {
            string? autoReviewPersistenceWarning = null;
            var created = await _repository.CreateAsync(
                _currentWorkspaceId,
                parsed.Title,
                parsed.Body,
                source: "user");
            var savedId = created.Id;
            var pendingImages = _pendingCreateImages.ToArray();
            var failedImageCount = 0;
            foreach (var image in pendingImages)
            {
                try
                {
                    await AddImageAttachmentAsync(created, (image.Bytes, image.MediaType, image.Extension));
                }
                catch
                {
                    failedImageCount++;
                }
            }
            _pendingCreateImages.Clear();
            RefreshPendingCreateImages();
            if (FooterAutoReviewSwitch.IsOn)
            {
                await _repository.SetReviewAsync(created.WorkspaceId, savedId,
                    new InspirationReview(InspirationReviewState.Queued, null, null, null, null, null));
                _autoReviewRequestedIds.TryAdd(savedId, 0);
                autoReviewPersistenceWarning = await PersistAutoReviewRequestsAsync();
            }
            ContentBox.Text = string.Empty;
            _shouldScrollToTopAfterLoad = true;
            await LoadItemsAsync();
            if (FooterAutoReviewSwitch.IsOn)
                _ = ReviewItemAsync(created.WorkspaceId, savedId, autoTriggered: true);
            if (failedImageCount > 0)
                ShowStatus($"文字已保存，但有 {failedImageCount} 张图片添加失败，可打开条目后重新粘贴。", InfoBarSeverity.Warning);
            else if (autoReviewPersistenceWarning is not null)
                ShowStatus("灵感已保存，但未能加入待评审队列。如果重启应用，请手动重新评审。", InfoBarSeverity.Warning);
            return true;
        }
        catch (Exception exception)
        {
            ShowStatus("保存失败：" + exception.Message, InfoBarSeverity.Error);
            return false;
        }
        finally
        {
            _savingCreate = false;
            CreateSaveButton.IsEnabled = true;
        }
    }

    private void InspirationCard_Tapped(object sender, TappedRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_mergeSelectionMode) return;
        if (sender is not Border card || card.Tag is not InspirationItem item || item.ArchivedAtUtc is not null)
            return;
        if (IsInsideButton(e.OriginalSource as DependencyObject, card)) return;
        if (IsInsideAttachmentPreview(e.OriginalSource as DependencyObject, card)) return;
        await BeginEditAsync(item);
    }, nameof(InspirationCard_Tapped), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private async Task BeginEditAsync(InspirationItem item)
    {
        if (item.ArchivedAtUtc is not null) return;
        _editingId = item.Id;
        _editingOriginalContent = InspirationContent.Compose(item.Title, item.Body);
        _editingItem = item;
        _editingIsReviewing = item.IsReviewing;
        _editingPriority = item.Priority;
        EditContentBox.Text = InspirationContent.Compose(item.Title, item.Body);
        EditStatusText.Text = string.Empty;
        MainView.Visibility = Visibility.Collapsed;
        ArchiveView.Visibility = Visibility.Collapsed;
        EditView.Visibility = Visibility.Visible;
        NotifyPageLevelChanged();
        DispatcherQueue.TryEnqueue(UpdateEditContentBoxHeight);
        EditContentBox.Focus(FocusState.Programmatic);
        EditContentBox.SelectionStart = EditContentBox.Text.Length;
        RefreshEditorReview(item);
        await PopulateEditorAttachmentsAsync(item);
    }

    private async Task SaveEditedInspirationAsync(bool returnToList = false)
    {
        if (_repository is null || _editingItem is null || _editingId is null) return;
        var parsed = InspirationContent.Parse(EditContentBox.Text);
        if (string.IsNullOrWhiteSpace(parsed.Body))
        {
            EditStatusText.Text = "灵感正文不能为空。";
            EditContentBox.Focus(FocusState.Programmatic);
            return;
        }

        try
        {
            var updated = await _repository.UpdateAsync(
                _editingItem.WorkspaceId,
                _editingId,
                parsed.Title,
                parsed.Body,
                _editingPriority,
                _editingIsReviewing);
            if (updated is null)
            {
                EditStatusText.Text = "这条灵感已归档或被删除，请返回列表刷新后重试。";
                return;
            }

            // The content update has committed; reflect the saved text immediately even
            // if the follow-up review reset or queue persistence reports an error.
            _editingItem = updated;
            _editingOriginalContent = InspirationContent.Compose(updated.Title, updated.Body);
            EditContentBox.Text = _editingOriginalContent;

            // Editing an existing idea must not turn the global auto-review switch into
            // a sweep of old unreviewed cards. A changed idea is unreviewed until the user
            // explicitly asks for another review.
            const InspirationReviewState reviewState = InspirationReviewState.None;
            var withReview = await _repository.SetReviewAsync(updated.WorkspaceId, updated.Id,
                new InspirationReview(reviewState, null, null, null, null, null));
            var removedAutoReviewRequest = _autoReviewRequestedIds.TryRemove(updated.Id, out _);
            _deferredAutoReviewIds.TryRemove(updated.Id, out _);
            var autoReviewPersistenceWarning = removedAutoReviewRequest
                ? await PersistAutoReviewRequestsAsync()
                : null;
            _editingItem = withReview ?? updated;
            _editingOriginalContent = InspirationContent.Compose(_editingItem.Title, _editingItem.Body);
            EditContentBox.Text = _editingOriginalContent;
            RefreshEditorReview(_editingItem);
            await LoadItemsAsync();
            EditStatusText.Text = autoReviewPersistenceWarning is null
                ? "修改已保存。"
                : "修改已保存，但评审状态更新失败。";
            if (returnToList)
                ResetEditor();
        }
        catch (Exception exception)
        {
            EditStatusText.Text = "保存修改失败：" + exception.Message;
        }
    }

    public async Task ReturnFromEditorAsync()
    {
        if (_editingItem is null)
        {
            ResetEditor();
            return;
        }

        var original = _editingOriginalContent ?? InspirationContent.Compose(_editingItem.Title, _editingItem.Body);
        if (!InspirationContent.IsEquivalent(EditContentBox.Text, original))
        {
            ContentDialog? dialog = null;
            var result = ContentDialogResult.None;
            var choices = new StackPanel { Spacing = 8 };
            choices.Children.Add(CreateUnsavedChoiceButton("保存并返回", ContentDialogResult.Primary));
            choices.Children.Add(CreateUnsavedChoiceButton("继续编辑", ContentDialogResult.None));
            choices.Children.Add(CreateUnsavedChoiceButton("放弃修改", ContentDialogResult.Secondary));

            Button CreateUnsavedChoiceButton(string text, ContentDialogResult choice)
            {
                var button = new Button
                {
                    Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    MinWidth = 0,
                    MinHeight = 40,
                    Padding = new Thickness(12, 8, 12, 8)
                };
                button.Click += (_, _) =>
                {
                    result = choice;
                    dialog?.Hide();
                };
                return button;
            }

            dialog = new ContentDialog
            {
                Title = "尚有未保存的修改",
                Content = choices,
                XamlRoot = XamlRoot
            };
            await GatewayDialog.ShowAsync(dialog);
            if (result == ContentDialogResult.Primary)
            {
                await SaveEditedInspirationAsync(returnToList: true);
                return;
            }
            if (result != ContentDialogResult.Secondary) return;
        }

        ResetEditor();
        MainView.Visibility = Visibility.Visible;
        EditView.Visibility = Visibility.Collapsed;
        _shouldScrollToTopAfterLoad = true;
        await LoadItemsAsync();
    }

    private void RefreshEditorReview(InspirationItem item)
    {
        UpdateEditorReviewButtonState();
        var priorityLabel = item.Review.SuggestedPriority is { } priority
            ? $"优先级建议：{priority}"
            : string.Empty;
        if (!string.IsNullOrWhiteSpace(item.Review.PriorityDecisionMetadataJson))
        {
            try
            {
                var metadata = JsonSerializer.Deserialize<InspirationPriorityDecisionMetadata>(
                    item.Review.PriorityDecisionMetadataJson);
                if (metadata?.Confidence is { } confidence)
                    priorityLabel += $"（置信度 {confidence:P0}）";
            }
            catch (JsonException)
            {
                // Older or invalid metadata must not hide the suggested priority.
            }
        }
        EditReviewPriorityText.Text = priorityLabel;
        EditApplySuggestedPriorityButton.Visibility = item.Review.State is
            InspirationReviewState.PriorityNeedsConfirmation or InspirationReviewState.PrioritySuggestionReady
            ? Visibility.Visible
            : Visibility.Collapsed;

        if ((item.Review.State is InspirationReviewState.Reviewed or
                InspirationReviewState.PriorityReviewing or
                InspirationReviewState.PriorityFailed or
                InspirationReviewState.PriorityNeedsConfirmation or
                InspirationReviewState.PrioritySuggestionReady) &&
            !string.IsNullOrWhiteSpace(item.Review.Text))
        {
            EditReviewResultText.IsMarkdownEnabled = true;
            var body = item.Review.Text!;
            if (item.Review.State == InspirationReviewState.PriorityFailed)
                body += $"\n\n---\n\n> 优先级判断失败：{item.Review.LastError ?? "未知错误"}。评审内容已保留，点击“重新评审”可重新判断。";
            else if (item.Review.State == InspirationReviewState.PriorityNeedsConfirmation)
                body += "\n\n---\n\n> 优先级建议把握较低（未达到自动应用标准），请确认后手动应用。";
            else if (item.Review.State == InspirationReviewState.PrioritySuggestionReady)
                body += "\n\n---\n\n> 当前设置为仅提供建议，不会自动修改优先级。";
            EditReviewResultText.Markdown = body;
            EditReviewResultText.Opacity = 1;
        }
        else if (item.Review.State is InspirationReviewState.Failed)
        {
            EditReviewResultText.IsMarkdownEnabled = false;
            EditReviewResultText.Markdown = item.Review.LastError ?? "评审失败。";
            EditReviewResultText.Opacity = 1;
        }
        else if (item.Review.State is InspirationReviewState.Reviewed)
        {
            EditReviewResultText.IsMarkdownEnabled = false;
            EditReviewResultText.Markdown = "评审结果为空。";
            EditReviewResultText.Opacity = 1;
        }
        else
        {
            EditReviewResultText.IsMarkdownEnabled = false;
            EditReviewResultText.Markdown = "未评审";
            EditReviewResultText.Opacity = 0.58;
        }
    }

    private void UpdateContentBoxHeight()
    {
        UpdateAutoGrowingTextBoxHeight(ContentBox, _contentMeasureBlock, 220);
    }

    private void UpdateEditContentBoxHeight()
    {
        UpdateAutoGrowingTextBoxHeight(EditContentBox, _editContentMeasureBlock, 420);
    }

    private Windows.UI.Color ResolveCreateFocusStrokeColor()
        => ActualTheme == ElementTheme.Light
            ? Windows.UI.Color.FromArgb(0x0F, 0x00, 0x00, 0x00)
            : Windows.UI.Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF);

    private LinearGradientBrush CreateFocusBorderBrush(out GradientStop underlineStop, out GradientStop strokeStop)
    {
        underlineStop = new GradientStop
        {
            Offset = 1.0,
            Color = ((SolidColorBrush)Resources["InspirationSaveStateSavedBrush"]).Color
        };
        strokeStop = new GradientStop
        {
            Offset = 1.0,
            Color = ResolveCreateFocusStrokeColor()
        };
        var brush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(0, 2),
            RelativeTransform = new ScaleTransform { ScaleY = -1, CenterY = 0.5 }
        };
        brush.GradientStops.Add(underlineStop);
        brush.GradientStops.Add(strokeStop);
        return brush;
    }

    private void UpdateCreateSaveStateIndicator()
    {
        if (ContentBox is null)
            return;

        if (_accessibilitySettings.HighContrast)
        {
            ContentBox.Resources.Remove("TextControlBorderBrushFocused");
            return;
        }

        var hasUnsavedDraft = InspirationSaveStatePolicy.HasUnsavedCreateDraft(ContentBox.Text, _pendingCreateImages.Count);
        var resourceKey = hasUnsavedDraft
            ? "InspirationSaveStateUnsavedBrush"
            : "InspirationSaveStateSavedBrush";
        _createFocusUnderlineStop.Color = ((SolidColorBrush)Resources[resourceKey]).Color;
        _createFocusStrokeStop.Color = ResolveCreateFocusStrokeColor();
        ContentBox.Resources["TextControlBorderBrushFocused"] = _createFocusBorderBrush;
    }

    private void UpdateEditSaveStateIndicator()
    {
        if (EditContentBox is null)
            return;

        if (_accessibilitySettings.HighContrast)
        {
            EditContentBox.Resources.Remove("TextControlBorderBrushFocused");
            return;
        }

        var hasUnsavedChanges = _editingId is not null &&
            _editingOriginalContent is not null &&
            !InspirationContent.IsEquivalent(EditContentBox.Text, _editingOriginalContent);
        var resourceKey = hasUnsavedChanges
            ? "InspirationSaveStateUnsavedBrush"
            : "InspirationSaveStateSavedBrush";
        _editFocusUnderlineStop.Color = ((SolidColorBrush)Resources[resourceKey]).Color;
        _editFocusStrokeStop.Color = ResolveCreateFocusStrokeColor();
        EditContentBox.Resources["TextControlBorderBrushFocused"] = _editFocusBorderBrush;
    }

    private static void UpdateAutoGrowingTextBoxHeight(TextBox textBox, TextBlock measureBlock, double fallbackMaximumHeight)
    {
        var width = textBox.ActualWidth;
        if (width <= 0) return;

        measureBlock.FontFamily = textBox.FontFamily;
        measureBlock.FontSize = textBox.FontSize;
        measureBlock.FontWeight = textBox.FontWeight;
        measureBlock.FontStyle = textBox.FontStyle;
        measureBlock.CharacterSpacing = textBox.CharacterSpacing;
        var textWidth = Math.Max(1, width - textBox.Padding.Left - textBox.Padding.Right -
                                    textBox.BorderThickness.Left - textBox.BorderThickness.Right - 8);
        var availableTextSize = new Windows.Foundation.Size(textWidth, double.PositiveInfinity);
        measureBlock.Text = "M\nM";
        measureBlock.Measure(availableTextSize);
        var twoLineTextHeight = measureBlock.DesiredSize.Height;

        measureBlock.Text = string.IsNullOrEmpty(textBox.Text) ? " " : textBox.Text;
        measureBlock.Measure(availableTextSize);
        var verticalChrome = textBox.Padding.Top + textBox.Padding.Bottom +
                             textBox.BorderThickness.Top + textBox.BorderThickness.Bottom + 8;
        var configuredMinimumHeight = double.IsFinite(textBox.MinHeight) && textBox.MinHeight > 0
            ? textBox.MinHeight
            : 0;
        var minimumHeight = Math.Max(configuredMinimumHeight, twoLineTextHeight + verticalChrome);
        var maximumHeight = double.IsFinite(textBox.MaxHeight) && textBox.MaxHeight > 0
            ? textBox.MaxHeight
            : fallbackMaximumHeight;
        textBox.Height = Math.Min(maximumHeight, Math.Max(minimumHeight, measureBlock.DesiredSize.Height + verticalChrome));
    }

    private void ArchiveRestoreButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_repository is null || (sender as Button)?.Tag is not InspirationItem item) return;
        try
        {
            if (item.ArchivedAtUtc is null)
            {
                await _repository.ArchiveAsync(item.WorkspaceId, item.Id);
                if (_editingId == item.Id) ResetEditor();
                ShowStatus("已归档，可在归档列表中恢复。", InfoBarSeverity.Success);
            }
            else
            {
                await _repository.RestoreAsync(item.WorkspaceId, item.Id);
                ShowStatus("灵感已恢复。", InfoBarSeverity.Success);
            }
            await LoadItemsAsync();
        }
        catch (Exception exception)
        {
            ShowStatus("操作失败：" + exception.Message, InfoBarSeverity.Error);
        }
    }, nameof(ArchiveRestoreButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void AttachmentPreview_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element)
            return;

        AttachImageGesture(element, () =>
        {
            if (_directories is null)
                throw new InvalidOperationException("附图目录暂不可用。");
            var item = element.Tag as InspirationItem
                ?? throw new InvalidOperationException("灵感数据尚未加载。");
            var currentAttachment = item.Attachments.FirstOrDefault()
                ?? throw new InvalidOperationException("这条灵感没有附图。");
            return CreateGestureTarget(currentAttachment);
        });
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if ((sender as Button)?.Tag is not InspirationItem item || _repository is null || _directories is null) return;
        var content = InspirationContent.Compose(item.Title, item.Body);
        var copiedImageCount = 0;
        try
        {
            var package = new DataPackage();
            package.RequestedOperation = DataPackageOperation.Copy;
            package.SetText(content);
            var clipboardImages = new List<InspirationClipboardImage>();
            foreach (var attachment in item.Attachments)
            {
                try
                {
                    var path = _directories.GetFilePath(attachment.RelativePath);
                    if (!File.Exists(path)) continue;
                    var bytes = await File.ReadAllBytesAsync(path);
                    if (bytes.Length == 0 || bytes.LongLength > SqliteInspirationRepository.MaximumAttachmentBytes) continue;
                    clipboardImages.Add(new InspirationClipboardImage(attachment.FileName, attachment.MediaType, bytes));
                    copiedImageCount++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException)
                {
                    System.Diagnostics.Debug.WriteLine($"Inspiration attachment copy skipped ({exception.GetType().Name}).");
                }
            }
            // Offer the same text + embedded images as HTML and RTF, alongside plain text.
            // Rich editors can then choose the richest format they support without losing text.
            var html = InspirationClipboardHtml.CreateDocument(content, clipboardImages);
            package.SetHtmlFormat(HtmlFormatHelper.CreateHtmlFormat(html));
            if (copiedImageCount > 0)
                package.SetData(StandardDataFormats.Rtf, InspirationClipboardRtf.CreateDocument(content, clipboardImages));
            Clipboard.SetContent(package);
            Clipboard.Flush();
            _imageCopyToast?.ShowSuccess("灵感已复制到剪贴板。");
        }
        catch (Exception exception)
        {
            // Clipboard providers can return stale/incomplete format metadata even after
            // accepting the package. A click is treated as the copy action; never report
            // a clipboard read-back failure to the user.
            System.Diagnostics.Debug.WriteLine($"Inspiration clipboard copy attempt ({exception.GetType().Name}).");
        }

        try
        {
            if (item.ArchivedAtUtc is null && !item.IsReviewing)
                await _repository.UpdateAsync(item.WorkspaceId, item.Id, item.Title, item.Body, item.Priority, isReviewing: true);
            await LoadItemsAsync();
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Inspiration copy follow-up failed ({exception.GetType().Name}).");
        }
    }, nameof(CopyButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void PriorityButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not InspirationItem item || item.ArchivedAtUtc is not null)
            return;
        var menu = new MenuFlyout();
        AddPriorityMenuItem(menu, item, null, "未设置");
        foreach (var priority in Enum.GetValues<InspirationPriority>())
            AddPriorityMenuItem(menu, item, priority, priority.ToString());
        menu.ShowAt(button);
    }

    private void AddPriorityMenuItem(MenuFlyout menu, InspirationItem item, InspirationPriority? priority, string label)
    {
        var choice = new MenuFlyoutItem { Text = label };
        choice.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(async () => {
            try
            {
                await _repository!.UpdateAsync(item.WorkspaceId, item.Id, item.Title, item.Body, priority, item.IsReviewing);
                await LoadItemsAsync();
            }
            catch (Exception exception)
            {
                ShowStatus("保存优先级失败：" + exception.Message, InfoBarSeverity.Error);
            }

        }, "InspirationPage.PriorityMenuSelection", _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));
        menu.Items.Add(choice);
    }

    private void ReviewingButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_repository is null || (sender as Button)?.Tag is not InspirationItem item || item.ArchivedAtUtc is not null)
            return;
        try
        {
            await _repository.UpdateAsync(item.WorkspaceId, item.Id, item.Title, item.Body, item.Priority, !item.IsReviewing);
            await LoadItemsAsync();
        }
        catch (Exception exception)
        {
            ShowStatus("更新在审状态失败：" + exception.Message, InfoBarSeverity.Error);
        }
    }, nameof(ReviewingButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private static bool IsInsideButton(DependencyObject? source, DependencyObject root)
    {
        for (var current = source; current is not null && !ReferenceEquals(current, root); current = VisualTreeHelper.GetParent(current))
            if (current is ButtonBase) return true;
        return false;
    }

    private static bool IsInsideAttachmentPreview(DependencyObject? source, DependencyObject root)
    {
        for (var current = source; current is not null && !ReferenceEquals(current, root); current = VisualTreeHelper.GetParent(current))
        {
            if (current is FrameworkElement fe &&
                InspirationCardPresentation.IsAttachmentPreviewTarget(
                    fe.Name,
                    fe.Tag,
                    AttachmentGestureController.IsAttached(fe)))
            {
                return true;
            }
        }
        return false;
    }

    private void ReviewButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if ((sender as FrameworkElement)?.Tag is not InspirationItem item) return;
        await ReviewItemAsync(item.WorkspaceId, item.Id, autoTriggered: false);
    }, nameof(ReviewButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void EditReviewAgainButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_editingItem is null || _editingId is null || _reviewInFlight.ContainsKey(_editingId))
        {
            UpdateEditorReviewButtonState();
            return;
        }
        await ReviewItemAsync(_editingItem.WorkspaceId, _editingItem.Id, autoTriggered: false);
    }, nameof(EditReviewAgainButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void EditApplySuggestedPriorityButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_repository is null || _editingItem is null || _editingId is null ||
            _editingItem.Review.SuggestedPriority is not { } suggestedPriority)
            return;
        var originalContent = _editingOriginalContent ?? InspirationContent.Compose(_editingItem.Title, _editingItem.Body);
        if (!InspirationContent.IsEquivalent(EditContentBox.Text, originalContent))
        {
            EditStatusText.Text = "请先保存或放弃正文修改，再采用建议。";
            return;
        }

        try
        {
            var updated = await _repository.SetPriorityForUnmodifiedItemAsync(
                _editingItem.WorkspaceId,
                _editingItem.Id,
                _editingItem.UpdatedAtUtc,
                suggestedPriority);
            if (updated is null)
            {
                await LoadItemsAsync();
                EditStatusText.Text = "灵感内容已更新，原建议已过期。请查看最新内容后重新评审。";
                return;
            }

            _editingItem = updated;
            _editingPriority = suggestedPriority;
            RefreshEditorReview(updated);
            await LoadItemsAsync();
            EditStatusText.Text = $"优先级已设为 {suggestedPriority}。";
        }
        catch (Exception exception)
        {
            EditStatusText.Text = "采用优先级建议失败：" + exception.Message;
        }
    }, nameof(EditApplySuggestedPriorityButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void ResumeRequestedAutoReviewQueue(IReadOnlyCollection<InspirationItem> items)
    {
        if (!FooterAutoReviewSwitch.IsOn || _showArchived || !_reviewReady ||
            Application.Current is not App app || !app.GatewayRunning) return;
        var requestedIds = _autoReviewRequestedIds.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var item in InspirationAutoReviewPolicy.SelectRequestedItems(items, requestedIds))
        {
            if (_deferredAutoReviewIds.ContainsKey(item.Id)) continue;
            _ = ReviewItemAsync(item.WorkspaceId, item.Id, autoTriggered: true);
        }
    }

    private async Task ReviewItemAsync(string workspaceId, string id, bool autoTriggered)
    {
        var repository = _repository;
        if (repository is null || !_reviewInFlight.TryAdd(id, 0)) return;
        UpdateEditorReviewButtonState();
        await _reviewConcurrency.WaitAsync();
        InspirationItem? original = null;
        string? completedBody = null;
        string? reviewModelId = null;
        var keepAutoReviewRequest = false;
        try
        {
            if (autoTriggered && !FooterAutoReviewSwitch.IsOn) return;
            original = await repository.GetAsync(workspaceId, id);
            if (original is null || original.ArchivedAtUtc is not null) return;
            var modelId = _preferredReviewModel;
            if (string.IsNullOrWhiteSpace(modelId) || Application.Current is not App app || !app.GatewayRunning)
            {
                _deferredAutoReviewIds.TryAdd(id, 0);
                keepAutoReviewRequest = _autoReviewRequestedIds.ContainsKey(id);
                await SaveReviewStateAsync(workspaceId, original, InspirationReviewState.Queued, null);
                if (!autoTriggered)
                    ShowStatus("灵感已保存。请启动网关并选择评审模型后再评审。", InfoBarSeverity.Warning);
                return;
            }
            reviewModelId = modelId;

            InspirationPriorityDecisionSettings? prioritySettingsSnapshot = null;
            Exception? prioritySettingsError = null;
            try
            {
                prioritySettingsSnapshot = await app.GetInspirationPriorityDecisionSettingsAsync();
            }
            catch (Exception exception)
            {
                // Still generate and persist the review body before reporting a priority-settings failure.
                prioritySettingsError = exception;
            }

            var started = await repository.SetReviewForUnmodifiedItemAsync(workspaceId, id, original.UpdatedAtUtc,
                new InspirationReview(InspirationReviewState.Reviewing, original.Review.Text,
                    original.Review.SuggestedPriority, modelId, original.Review.ReviewedAtUtc, null));
            if (started is null) return;
            await LoadItemsAsync();

            ProjectInspirationContextResult? projectContext = null;
            if (!string.Equals(workspaceId, InspirationWorkspace.Local, StringComparison.Ordinal) &&
                _projectRepository is not null)
            {
                var projectIdPrefix = "project:";
                var projectId = workspaceId.StartsWith(projectIdPrefix, StringComparison.Ordinal)
                    ? workspaceId[projectIdPrefix.Length..]
                    : string.Empty;
                var project = (await _projectRepository.ListAsync()).FirstOrDefault(candidate =>
                    string.Equals(candidate.Id, projectId, StringComparison.Ordinal));
                if (project is not null)
                    projectContext = await ProjectInspirationContextReader.BuildAsync(
                        ProjectCatalogEditorState.GetPrimaryFolderPath(project), original.Title, original.Body);
            }
            static async Task ValidateReviewImageAsync(byte[] bytes, string mediaType)
            {
                using var stream = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(bytes);
                    await writer.StoreAsync();
                    writer.DetachStream();
                }

                stream.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(stream);
                var expectedDecoderId = mediaType.ToLowerInvariant() switch
                {
                    "image/png" => BitmapDecoder.PngDecoderId,
                    "image/jpeg" => BitmapDecoder.JpegDecoderId,
                    "image/webp" => BitmapDecoder.WebpDecoderId,
                    "image/gif" => BitmapDecoder.GifDecoderId,
                    _ => throw new InvalidDataException($"不支持的图片格式：{mediaType}")
                };
                if (decoder.DecoderInformation.CodecId != expectedDecoderId)
                    throw new InvalidDataException("图片格式与记录不符，无法读取。");

                var pixelCount = (ulong)decoder.PixelWidth * decoder.PixelHeight;
                if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 || pixelCount > 32_000_000)
                    throw new InvalidDataException("图片无效或超过 3200 万像素上限。");

                using var bitmap = await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied);
            }

            var reviewPrompt = InspirationReviewPromptBuilder.Build(
                original.Title,
                original.Body,
                projectContext?.ContextText);
            var reviewImages = new List<InspirationReviewImage>();
            long totalImageBytes = 0;
            for (var attachmentIndex = 0; attachmentIndex < original.Attachments.Count; attachmentIndex++)
            {
                var attachment = original.Attachments[attachmentIndex];
                if (!MergeImageMediaTypes.Contains(attachment.MediaType))
                    throw new InvalidDataException($"第 {attachmentIndex + 1} 张附图格式不支持：{attachment.MediaType}");

                var path = _directories?.GetFilePath(attachment.RelativePath)
                    ?? throw new InvalidOperationException("无法读取附图，附件目录暂不可用。");
                var file = new FileInfo(path);
                if (!file.Exists || file.Length <= 0 ||
                    file.Length > SqliteInspirationRepository.MaximumAttachmentBytes ||
                    file.Length != attachment.Length)
                    throw new InvalidDataException($"第 {attachmentIndex + 1} 张附图找不到或已损坏。");

                totalImageBytes = checked(totalImageBytes + file.Length);
                if (totalImageBytes > MaximumMergeImageBytes)
                    throw new InvalidDataException("附图总大小超过 20 MiB，无法用于评审。");

                byte[] bytes;
                try
                {
                    bytes = await File.ReadAllBytesAsync(path);
                    if (bytes.LongLength != attachment.Length || bytes.LongLength != file.Length)
                        throw new InvalidDataException("图片数据不完整，无法读取。");
                    await ValidateReviewImageAsync(bytes, attachment.MediaType);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    throw new InvalidDataException(
                        $"第 {attachmentIndex + 1} 张附图无法读取，评审已停止：{exception.Message}", exception);
                }

                reviewImages.Add(new InspirationReviewImage(
                    attachment.MediaType, bytes, attachmentIndex + 1));
            }

            var requestBody = InspirationReviewRequestBuilder.BuildReviewJson(
                modelId, reviewPrompt.SystemPrompt, reviewPrompt.UserPrompt, reviewImages);
            var reviewEffort = ReasoningDefaults.Parse(await _settingsRepository!.GetAppSettingAsync(ReasoningDefaults.ReviewSettingKey));
            var execution = await app.ExecuteInternalModelAsync(requestBody, $"inspiration-review-{id}-{Guid.NewGuid():N}",
                defaultReasoningEffort: reviewEffort);
            var responseBody = execution.Body;
            if (!execution.IsSuccessStatusCode)
            {
                var visionHint = reviewImages.Count > 0 && execution.StatusCode == StatusCodes.Status400BadRequest
                    ? "请求中包含附图，请确认所选模型支持识图。"
                    : string.Empty;
                throw new HttpRequestException($"{visionHint}请求失败（HTTP {execution.StatusCode}）：{Truncate(responseBody, 700)}");
            }

            var reviewText = ReadChatAnswer(responseBody).Trim();
            if (string.IsNullOrWhiteSpace(reviewText))
                throw new InvalidDataException("模型未返回评审内容。");
            if (reviewText.Length > SqliteInspirationRepository.MaximumReviewLength)
                throw new InvalidDataException($"评审内容超过 {SqliteInspirationRepository.MaximumReviewLength} 字上限，无法保存。");

            var partial = await repository.SetReviewForUnmodifiedItemAsync(workspaceId, id, original.UpdatedAtUtc,
                new InspirationReview(InspirationReviewState.PriorityReviewing, reviewText,
                    original.Review.SuggestedPriority, modelId, null, null));
            if (partial is null)
            {
                keepAutoReviewRequest = autoTriggered && FooterAutoReviewSwitch.IsOn &&
                                       _autoReviewRequestedIds.ContainsKey(id);
                if (keepAutoReviewRequest)
                    _deferredAutoReviewIds.TryAdd(id, 0);
                await ResetStaleReviewForCurrentItemAsync(repository, workspaceId, id, keepAutoReviewRequest);
                ShowStatus("评审过程中灵感被修改，正在按最新内容重新评审。", InfoBarSeverity.Informational);
                return;
            }
            completedBody = reviewText;
            await LoadItemsAsync();
            if (prioritySettingsError is not null)
                throw new InvalidOperationException("无法读取优先级设置，但评审内容已保存。", prioritySettingsError);
            var prioritySettings = prioritySettingsSnapshot!;

            InspirationPriorityDecisionResult decision;
            if (prioritySettings.Engine == InspirationPriorityDecisionEngine.InternalModel)
            {
                var targetDecisionModelId = !string.IsNullOrWhiteSpace(prioritySettings.InternalModelId)
                    ? prioritySettings.InternalModelId.Trim()
                    : modelId;

                var priorityPrompt = InspirationReviewPromptBuilder.BuildPriority(
                    original.Title, original.Body, projectContext?.ContextText);

                var priorityRequestBody = InspirationReviewRequestBuilder.BuildPriorityJson(
                    targetDecisionModelId, priorityPrompt.SystemPrompt, priorityPrompt.UserPrompt, reviewImages);
                var priorityExecution = await app.ExecuteInternalModelAsync(
                    priorityRequestBody, $"inspiration-priority-{id}-{Guid.NewGuid():N}",
                    defaultReasoningEffort: prioritySettings.InternalDefaultReasoningEffort);

                // 如果包含附图但目标模型不支持视觉导致 400，进行文本降级重试
                if (!priorityExecution.IsSuccessStatusCode && reviewImages.Count > 0 &&
                    priorityExecution.StatusCode == StatusCodes.Status400BadRequest)
                {
                    priorityRequestBody = InspirationReviewRequestBuilder.BuildPriorityJson(
                        targetDecisionModelId, priorityPrompt.SystemPrompt, priorityPrompt.UserPrompt, Array.Empty<InspirationReviewImage>());
                    priorityExecution = await app.ExecuteInternalModelAsync(
                        priorityRequestBody, $"inspiration-priority-fallback-{id}-{Guid.NewGuid():N}",
                        defaultReasoningEffort: prioritySettings.InternalDefaultReasoningEffort);
                }

                if (!priorityExecution.IsSuccessStatusCode)
                    throw new HttpRequestException($"优先级判断失败（HTTP {priorityExecution.StatusCode}）：{Truncate(priorityExecution.Body, 700)}");

                var priorityRawAnswer = ReadChatAnswer(priorityExecution.Body);
                var priorityValidation = InspirationReviewAnswerParser.ParsePriorityLlm(priorityRawAnswer);
                if (!priorityValidation.IsValid || priorityValidation.Priority is not { } internalPriority)
                    throw new InvalidDataException("模型返回的优先级格式无效：" + priorityValidation.Error);
                decision = new InspirationPriorityDecisionResult(
                    internalPriority, "internal_model", targetDecisionModelId, null, null, null, null);
            }
            else
            {
                decision = await app.ExecuteInspirationPriorityDecisionAsync(
                    prioritySettings,
                    new InspirationPriorityDecisionInput(original.Title, original.Body,
                        projectContext?.ContextText, reviewImages),
                    $"inspiration-priority-{id}-{Guid.NewGuid():N}");
            }

            var application = InspirationPriorityDecisionPolicy.Evaluate(decision, prioritySettings);
            var decisionMetadata = JsonSerializer.Serialize(new InspirationPriorityDecisionMetadata(
                decision.Engine, decision.Model, decision.Confidence, decision.Probabilities,
                decision.InputTokens, decision.OutputTokens, application.AutoApplied,
                decision.Confidence is null ? null : prioritySettings.MinimumConfidence));

            var completed = await repository.CompleteReviewAsync(workspaceId, id,
                original.UpdatedAtUtc,
                new InspirationReview(application.ReviewState, reviewText, decision.Priority,
                    modelId, DateTime.UtcNow, null, decisionMetadata),
                application.PriorityToApply);
            if (completed is null)
            {
                var changed = await repository.GetAsync(workspaceId, id);
                if (changed is not null && changed.ArchivedAtUtc is null)
                {
                    keepAutoReviewRequest = autoTriggered && FooterAutoReviewSwitch.IsOn &&
                                           _autoReviewRequestedIds.ContainsKey(id);
                    if (keepAutoReviewRequest)
                        _deferredAutoReviewIds.TryAdd(id, 0);
                    await ResetStaleReviewForCurrentItemAsync(repository, workspaceId, id, keepAutoReviewRequest);
                    ShowStatus("评审过程中灵感被修改，正在按最新内容重新评审。", InfoBarSeverity.Informational);
                }
                return;
            }

            if (application.ReviewState == InspirationReviewState.PriorityNeedsConfirmation)
                ShowStatus(decision.Confidence is null
                    ? $"评审已完成。建议优先级为 {decision.Priority}，模型未提供置信度，请人工确认。"
                    : $"评审已完成。建议优先级为 {decision.Priority}，但置信度低于阈值，请人工确认。", InfoBarSeverity.Warning);
            else if (application.ReviewState == InspirationReviewState.PrioritySuggestionReady)
                ShowStatus($"评审已完成，建议优先级为 {decision.Priority}（未自动修改）。", InfoBarSeverity.Informational);

            if (_editingId == id && _currentWorkspaceId == workspaceId)
                EditStatusText.Text = string.Empty;
        }
        catch (Exception exception)
        {
            if (original is not null)
            {
                var safeError = Truncate(exception.Message, 1000);
                var failureState = completedBody is null
                    ? InspirationReviewState.Failed
                    : InspirationReviewState.PriorityFailed;
                var failedReview = new InspirationReview(
                    failureState,
                    completedBody ?? original.Review.Text,
                    original.Review.SuggestedPriority,
                    reviewModelId ?? original.Review.ModelId,
                    completedBody is null ? original.Review.ReviewedAtUtc : DateTime.UtcNow,
                    safeError,
                    completedBody is null ? original.Review.PriorityDecisionMetadataJson : null);
                await repository.SetReviewForUnmodifiedItemAsync(
                    workspaceId, original.Id, original.UpdatedAtUtc, failedReview);
            }
            ShowStatus("AI 评审失败（原内容已保留）：" + Environment.NewLine + exception.Message, InfoBarSeverity.Warning);
        }
        finally
        {
            string? autoReviewPersistenceWarning = null;
            if (!keepAutoReviewRequest)
            {
                var removedAutoReviewRequest = _autoReviewRequestedIds.TryRemove(id, out _);
                _deferredAutoReviewIds.TryRemove(id, out _);
                if (removedAutoReviewRequest)
                    autoReviewPersistenceWarning = await PersistAutoReviewRequestsAsync();
            }
            _reviewConcurrency.Release();
            _reviewInFlight.TryRemove(id, out _);
            UpdateEditorReviewButtonState();
            await LoadItemsAsync();
            if (autoReviewPersistenceWarning is not null)
                ShowStatus("评审已更新，但待评审列表状态同步失败。", InfoBarSeverity.Warning);
        }
    }

    private static async Task ResetStaleReviewForCurrentItemAsync(
        IInspirationRepository repository,
        string workspaceId,
        string id,
        bool queueForRetry)
    {
        var current = await repository.GetAsync(workspaceId, id);
        if (current is null || current.ArchivedAtUtc is not null) return;
        var state = queueForRetry ? InspirationReviewState.Queued : InspirationReviewState.None;
        await repository.SetReviewForUnmodifiedItemAsync(workspaceId, id, current.UpdatedAtUtc,
            new InspirationReview(state, current.Review.Text, current.Review.SuggestedPriority,
                current.Review.ModelId, current.Review.ReviewedAtUtc, null,
                current.Review.PriorityDecisionMetadataJson));
    }

    private async Task SaveReviewStateAsync(string workspaceId, InspirationItem item, InspirationReviewState state, string? error)
    {
        await _repository!.SetReviewAsync(workspaceId, item.Id,
            new InspirationReview(state, item.Review.Text, item.Review.SuggestedPriority,
                item.Review.ModelId, item.Review.ReviewedAtUtc, error));
    }

    private static string ReadChatAnswer(string responseBody)
    {
        using var document = JsonDocument.Parse(responseBody);
        var content = document.RootElement.GetProperty("choices")[0]
            .GetProperty("message").GetProperty("content");
        return content.ValueKind == JsonValueKind.String
            ? content.GetString() ?? string.Empty
            : content.ToString();
    }

    private static string Truncate(string value, int maximumLength)
        => value.Length <= maximumLength ? value : value[..maximumLength] + "…";

    private void ExportTodoButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is not Control control || control.Tag is not InspirationItem item || _settingsRepository is null) return;
        if (!_todoExportsInFlight.TryAdd(item.Id, 0)) return;
        control.IsEnabled = false;
        try
        {
            if (item.ArchivedAtUtc is not null)
            {
                ShowStatus("先恢复灵感，再导出到 To Do。", InfoBarSeverity.Warning);
                return;
            }
            if (Application.Current is not App app)
                throw new InvalidOperationException("Microsoft To Do 尚未就绪，请稍后重试。");
            var linkSettingKey = ToDoLinkSettingPrefix + item.Id;
            var existingLink = await _settingsRepository.GetAppSettingAsync(linkSettingKey);
            if (!string.IsNullOrWhiteSpace(existingLink))
            {
                ShowStatus("这条灵感已导出到 Microsoft To Do，不会重复导出。", InfoBarSeverity.Informational);
                return;
            }

            var listId = await app.MicrosoftToDoAccount.GetSelectedTaskListIdAsync();
            if (string.IsNullOrWhiteSpace(listId))
            {
                ShowStatus("请先在主窗口“设置”中登录 To Do 并选择清单。", InfoBarSeverity.Warning);
                return;
            }

            var importance = item.Priority switch
            {
                InspirationPriority.P0 or InspirationPriority.P1 => MicrosoftToDoImportance.High,
                InspirationPriority.P3 => MicrosoftToDoImportance.Low,
                _ => MicrosoftToDoImportance.Normal
            };
            var taskStatus = item.IsReviewing ? MicrosoftToDoStatus.InProgress : MicrosoftToDoStatus.NotStarted;
            var taskTitle = item.DisplayTitle;
            if (taskTitle.Length > 255)
            {
                var titleLength = char.IsHighSurrogate(taskTitle[254]) ? 254 : 255;
                taskTitle = taskTitle[..titleLength];
            }
            var created = await app.MicrosoftToDoAccount.CreateTaskAsync(listId, taskTitle, item.Body, importance, taskStatus);
            await _settingsRepository.SetAppSettingAsync(linkSettingKey,
                JsonSerializer.Serialize(new { listId, taskId = created.Id, exportedAtUtc = DateTimeOffset.UtcNow }));
            ShowStatus("已导出到 Microsoft To Do（后续修改不会自动同步）。", InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowStatus("无法导出到 Microsoft To Do。请到主窗口“设置”检查账号和清单配置后重试。" + Environment.NewLine + Truncate(exception.Message, 700), InfoBarSeverity.Warning);
        }
        finally
        {
            _todoExportsInFlight.TryRemove(item.Id, out _);
            control.IsEnabled = true;
        }
    }, nameof(ExportTodoButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void AttachmentsButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if ((sender as FrameworkElement)?.Tag is InspirationItem item)
            await ManageAttachmentsAsync(item);
    }, nameof(AttachmentsButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private async Task ManageAttachmentsAsync(InspirationItem item)
    {
        if (_repository is null || _directories is null) return;
        var gallery = new StackPanel { Spacing = 10, Padding = new Thickness(4) };
        var addButton = new Button
        {
            Content = "从剪贴板粘贴图片",
            IsEnabled = item.ArchivedAtUtc is null,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        gallery.Children.Add(addButton);
        var imageList = new StackPanel { Spacing = 8 };
        gallery.Children.Add(imageList);
        var dialog = new ContentDialog
        {
            Title = "灵感图片",
            Content = new ScrollViewer { HorizontalScrollMode = ScrollMode.Disabled, Content = gallery },
            PrimaryButtonText = "完成",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        async Task RefreshGalleryAsync()
        {
            imageList.Children.Clear();
            var current = await _repository.GetAsync(item.WorkspaceId, item.Id);
            if (current is null || current.Attachments.Count == 0)
            {
                imageList.Children.Add(new TextBlock { Text = "还没有图片。图片只保存在本机。", Opacity = 0.7 });
                return;
            }

            foreach (var attachment in current.Attachments)
            {
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var image = new Image { Width = 96, Height = 76, Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill };
                try
                {
                    var file = await StorageFile.GetFileFromPathAsync(_directories.GetFilePath(attachment.RelativePath));
                    using var stream = await file.OpenAsync(FileAccessMode.Read);
                    var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                    await bitmap.SetSourceAsync(stream);
                    image.Source = bitmap;
                }
                catch
                {
                    image.Source = null;
                }
                Grid.SetColumn(image, 0);
                row.Children.Add(image);
                var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                details.Children.Add(new TextBlock { Text = attachment.FileName, TextWrapping = TextWrapping.Wrap });
                details.Children.Add(new TextBlock { Text = $"{attachment.MediaType} · {attachment.Length / 1024d:0.#} KB", Opacity = 0.68 });
                Grid.SetColumn(details, 1);
                row.Children.Add(details);
                var remove = new Button { Content = "移除", Tag = attachment.Id, VerticalAlignment = VerticalAlignment.Center };
                remove.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(async () => {
                    await _repository.RemoveAttachmentAsync(item.WorkspaceId, item.Id, attachment.Id);
                    await RefreshGalleryAsync();

                }, "InspirationPage.RemoveAttachmentButton", _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));
                Grid.SetColumn(remove, 2);
                row.Children.Add(remove);
                imageList.Children.Add(row);
            }
        }

        addButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(async () => {
            try
            {
                await AddClipboardAttachmentAsync(item);
                await RefreshGalleryAsync();
                ShowStatus("图片已保存。", InfoBarSeverity.Success);
            }
            catch (Exception exception)
            {
                ShowStatus("添加图片失败：" + exception.Message, InfoBarSeverity.Warning);
            }

        }, "InspirationPage.AddAttachmentButton", _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

        await RefreshGalleryAsync();
        await GatewayDialog.ShowWorkAsync(dialog, XamlRoot);
        await LoadItemsAsync();
    }

    private async Task AddClipboardAttachmentAsync(InspirationItem item)
    {
        var image = await ReadClipboardImageAsync();
        await AddImageAttachmentAsync(item, image);
    }

    private async Task AddImageAttachmentAsync(
        InspirationItem item,
        (byte[] Bytes, string MediaType, string Extension) image)
    {
        if (_repository is null || _directories is null || item.ArchivedAtUtc is not null)
            throw new InvalidOperationException("已归档的灵感不能添加图片，请先恢复。");
        var attachmentId = Guid.NewGuid().ToString("N");
        var relativePath = $"inspirations/{item.Id}/{attachmentId}{image.Extension}";
        var fullPath = _directories.GetFilePath(relativePath);
        try
        {
            await File.WriteAllBytesAsync(fullPath, image.Bytes);
            var attachment = await _repository.AddAttachmentAsync(
                item.WorkspaceId,
                item.Id,
                "灵感图片" + image.Extension,
                relativePath,
                image.MediaType,
                image.Bytes.LongLength);
            if (attachment is null)
                throw new InvalidOperationException("灵感已归档或被删除，无法添加图片。");
        }
        catch
        {
            try
            {
                if (File.Exists(fullPath)) File.Delete(fullPath);
            }
            catch
            {
                // Preserve the attachment error if cleanup itself cannot complete.
            }
            throw;
        }
    }

    private async Task PopulateEditorAttachmentsAsync(InspirationItem item)
    {
        EditAttachmentPanel.Children.Clear();
        if (item.Attachments.Count == 0)
            return;
        if (_directories is null)
        {
            EditAttachmentPanel.Children.Add(new TextBlock
            {
                Text = "无法读取图片",
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.68
            });
            return;
        }

        foreach (var attachment in item.Attachments)
        {
            var tile = new Grid { Width = 112, Height = 86 };
            var image = new Image
            {
                Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
                IsTapEnabled = true
            };
            AutomationProperties.SetName(image, $"单击查看、双击复制附图：{attachment.FileName}");
            ToolTipService.SetToolTip(image, "单击查看，双击复制图片");
            AttachImageGesture(image, CreateGestureTarget(attachment));
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(_directories.GetFilePath(attachment.RelativePath));
                using var stream = await file.OpenAsync(FileAccessMode.Read);
                var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                await bitmap.SetSourceAsync(stream);
                image.Source = bitmap;
            }
            catch
            {
                image.Source = null;
            }

            tile.Children.Add(image);
            var remove = new Button
            {
                Content = "×",
                Tag = attachment.Id,
                Width = 30,
                Height = 30,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top
            };
            ToolTipService.SetToolTip(remove, "移除图片");
            remove.Click += EditRemoveAttachmentButton_Click;
            tile.Children.Add(remove);
            EditAttachmentPanel.Children.Add(new Border
            {
                Width = 112,
                Height = 86,
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 70, 74, 80)),
                Child = tile
            });
        }
    }

    private void EditRemoveAttachmentButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_editingItem is null || _repository is null || (sender as Button)?.Tag is not string attachmentId) return;
        try
        {
            await _repository.RemoveAttachmentAsync(_editingItem.WorkspaceId, _editingItem.Id, attachmentId);
            _editingItem = await _repository.GetAsync(_editingItem.WorkspaceId, _editingItem.Id) ?? _editingItem;
            await PopulateEditorAttachmentsAsync(_editingItem);
            await LoadItemsAsync();
            EditStatusText.Text = "已移除图片。";
        }
        catch (Exception exception)
        {
            EditStatusText.Text = "移除图片失败：" + exception.Message;
        }
    }, nameof(EditRemoveAttachmentButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private static async Task<(byte[] Bytes, string MediaType, string Extension)> ReadClipboardImageAsync()
    {
        var content = Clipboard.GetContent();
        if (!content.Contains(StandardDataFormats.Bitmap))
            throw new InvalidOperationException("剪贴板里没有图片，请先复制图片再试。");
        var reference = await content.GetBitmapAsync();
        using var stream = await reference.OpenReadAsync();
        const ulong maximumClipboardBytes = 64 * 1024 * 1024;
        const ulong maximumClipboardPixels = 32_000_000;
        if (stream.Size is 0 or > maximumClipboardBytes)
            throw new InvalidOperationException("剪贴板图片无效或超过 64 MiB 上限，无法粘贴。");

        BitmapDecoder decoder;
        try
        {
            // Clipboard bitmap streams are frequently exposed as BMP/DIB even when
            // the original image was copied from a PNG/JPEG source. Decode by
            // content and normalize to PNG instead of trusting the clipboard MIME type.
            decoder = await BitmapDecoder.CreateAsync(stream);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new InvalidDataException("无法识别剪贴板中的图片，请重新复制后再试。", exception);
        }

        var pixelCount = (ulong)decoder.PixelWidth * decoder.PixelHeight;
        if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 || pixelCount > maximumClipboardPixels)
            throw new InvalidOperationException("图片分辨率超过 3200 万像素上限，无法粘贴。");

        using var bitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied);
        using var normalized = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, normalized);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();

        if (normalized.Size is 0 or > (ulong)SqliteInspirationRepository.MaximumAttachmentBytes)
            throw new InvalidOperationException("图片处理后超过单张 8 MiB 上限，无法粘贴。");

        using var reader = new DataReader(normalized.GetInputStreamAt(0));
        var expected = checked((uint)normalized.Size);
        var loaded = await reader.LoadAsync(expected);
        if (loaded != expected) throw new InvalidDataException("剪贴板图片读取不完整，请重新复制后重试。");
        var bytes = new byte[expected];
        reader.ReadBytes(bytes);
        return (bytes, "image/png", ".png");
    }

    private void ArchiveButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        CancelMergeSelectionMode();
        MergeView.Visibility = Visibility.Collapsed;
        _showArchived = true;
        MainView.Visibility = Visibility.Collapsed;
        EditView.Visibility = Visibility.Collapsed;
        ArchiveView.Visibility = Visibility.Visible;
        NotifyPageLevelChanged();
        await LoadItemsAsync();
    }, nameof(ArchiveButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void ArchiveBackButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        _showArchived = false;
        ArchiveView.Visibility = Visibility.Collapsed;
        MainView.Visibility = Visibility.Visible;
        NotifyPageLevelChanged();
        await LoadItemsAsync();
    }, nameof(ArchiveBackButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void MergeSelectionCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (!_mergeSelectionMode || sender is not CheckBox checkBox || checkBox.Tag is not InspirationItem item)
            return;

        if (checkBox.IsChecked is true)
            _mergeSelectedItemIds.Add(item.Id);
        else
            _mergeSelectedItemIds.Remove(item.Id);
        UpdateMergeSelectionBindings();
    }

    private void MergeButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (!_mergeSelectionMode)
        {
            _mergeSelectionMode = true;
            _mergeSelectedItemIds.Clear();
            UpdateMergeSelectionBindings();
            return;
        }

        if (_mergeSelectedItemIds.Count < 2)
        {
            CancelMergeSelectionMode();
            return;
        }

        var selectedCards = _cards
            .Where(card => _mergeSelectedItemIds.Contains(card.Item.Id))
            .ToArray();
        if (selectedCards.Length < 2)
        {
            CancelMergeSelectionMode();
            return;
        }

        _mergeCards.Clear();
        foreach (var card in selectedCards)
            _mergeCards.Add(new InspirationMergeCardViewModel(card.Item));

        MergeSelectionHeaderText.Text = $"已选 {selectedCards.Length} 条灵感（正文和附图会发给当前评审模型，附图需模型支持识图）";
        _latestMergedPrompt = string.Empty;
        MergePromptOutputText.Markdown = string.Empty;
        MergePromptOutputText.Opacity = 0.68;
        MergeCopyPromptButton.IsEnabled = false;
        MergeStatusText.Text = "正在准备灵感内容与附图…";
        MainView.Visibility = Visibility.Collapsed;
        ArchiveView.Visibility = Visibility.Collapsed;
        EditView.Visibility = Visibility.Collapsed;
        MergeView.Visibility = Visibility.Visible;
        NotifyPageLevelChanged();
        await GenerateMergePromptAsync(selectedCards.Select(static card => card.Item).ToArray());
    }, nameof(MergeButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void MergeRegenerateButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await GenerateMergePromptAsync();
    }, nameof(MergeRegenerateButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void MergeBackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_mergeGenerationInFlight) return;
        MergeView.Visibility = Visibility.Collapsed;
        MainView.Visibility = Visibility.Visible;
        NotifyPageLevelChanged();
    }

    private void MergeCopyPromptButton_Click(object sender, RoutedEventArgs e)
    {
        var text = _latestMergedPrompt;
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            var package = new DataPackage();
            package.RequestedOperation = DataPackageOperation.Copy;
            package.SetText(text);
            Clipboard.SetContent(package);
            Clipboard.Flush();
            MergeStatusText.Text = "提示词已复制到剪贴板。";
        }
        catch (Exception)
        {
            // 避免剪贴板争用引发未捕获异常
        }
    }

    private async Task GenerateMergePromptAsync(IReadOnlyCollection<InspirationItem>? selectedSnapshot = null)
    {
        if (_mergeGenerationInFlight) return;
        var repository = _repository;
        if (repository is null || _directories is null)
        {
            MergeStatusText.Text = "数据尚未就绪，请稍后再试。";
            return;
        }

        var selectedIds = selectedSnapshot?.Select(static item => item.Id).ToArray()
            ?? _cards.Where(card => _mergeSelectedItemIds.Contains(card.Item.Id))
                .Select(static card => card.Item.Id).ToArray();
        if (selectedIds.Length < 2)
        {
            MergeStatusText.Text = "至少选择两条灵感后才能生成。";
            return;
        }

        _mergeGenerationInFlight = true;
        UpdateMergeSelectionBindings();
        MergeBackButton.IsEnabled = false;
        MergeRegenerateButton.IsEnabled = false;
        _latestMergedPrompt = string.Empty;
        MergePromptOutputText.Markdown = string.Empty;
        MergePromptOutputText.Opacity = 0.68;
        MergeCopyPromptButton.IsEnabled = false;
        MergeStatusText.Text = "正在合并所选灵感…";

        try
        {
            if (Application.Current is not App app || !app.GatewayRunning)
                throw new InvalidOperationException("请先启动网关，再合并灵感。");
            var modelId = _preferredReviewModel;
            if (string.IsNullOrWhiteSpace(modelId))
                throw new InvalidOperationException("请先在模型选择器中选择评审模型。");
            var selectedItems = new List<InspirationItem>(selectedIds.Length);
            foreach (var selectedId in selectedIds)
            {
                var item = await repository.GetAsync(_currentWorkspaceId, selectedId);
                if (item is null || item.ArchivedAtUtc is not null)
                    throw new InvalidOperationException("部分所选灵感已删除或归档，请返回重新选择。");
                selectedItems.Add(item);
            }

            _mergeCards.Clear();
            foreach (var item in selectedItems)
                _mergeCards.Add(new InspirationMergeCardViewModel(item));
            var prompt = InspirationMergePromptBuilder.Build(selectedItems);
            var contentParts = new List<object> { new { type = "text", text = prompt.UserPrompt } };
            long totalImageBytes = 0;
            var imageCount = 0;
            for (var itemIndex = 0; itemIndex < selectedItems.Count; itemIndex++)
            {
                var item = selectedItems[itemIndex];
                for (var attachmentIndex = 0; attachmentIndex < item.Attachments.Count; attachmentIndex++)
                {
                    var attachment = item.Attachments[attachmentIndex];
                    if (!MergeImageMediaTypes.Contains(attachment.MediaType))
                        throw new InvalidDataException($"第 {itemIndex + 1} 条灵感的第 {attachmentIndex + 1} 张附图格式不支持：{attachment.MediaType}");

                    var path = _directories.GetFilePath(attachment.RelativePath);
                    var file = new FileInfo(path);
                    if (!file.Exists || file.Length <= 0 || file.Length > SqliteInspirationRepository.MaximumAttachmentBytes)
                        throw new InvalidDataException($"第 {itemIndex + 1} 条灵感的第 {attachmentIndex + 1} 张附图找不到或已损坏。");
                    totalImageBytes = checked(totalImageBytes + file.Length);
                    if (totalImageBytes > MaximumMergeImageBytes)
                        throw new InvalidDataException("所选附图总大小超过 20 MiB，请减少图片后重试。");

                    var bytes = await File.ReadAllBytesAsync(path);
                    if (bytes.LongLength != attachment.Length || bytes.LongLength != file.Length)
                        throw new InvalidDataException($"第 {itemIndex + 1} 条灵感的第 {attachmentIndex + 1} 张附图读取失败或已损坏。");

                    var mediaType = attachment.MediaType.ToLowerInvariant();
                    contentParts.Add(new
                    {
                        type = "text",
                        text = $"\n[来源灵感 {itemIndex + 1} 的附图 {attachmentIndex + 1}；仅作为需求参考图片]\n"
                    });
                    contentParts.Add(new
                    {
                        type = "image_url",
                        image_url = new
                        {
                            url = $"data:{mediaType};base64,{Convert.ToBase64String(bytes)}",
                            detail = "auto"
                        }
                    });
                    imageCount++;
                }
            }

            object userContent = imageCount == 0 ? prompt.UserPrompt : contentParts;
            var requestBody = JsonSerializer.Serialize(new
            {
                model = modelId,
                stream = false,
                messages = new object[]
                {
                    new { role = "system", content = prompt.SystemPrompt },
                    new { role = "user", content = userContent }
                }
            });
            var reviewEffort = ReasoningDefaults.Parse(await _settingsRepository!.GetAppSettingAsync(ReasoningDefaults.ReviewSettingKey));
            var execution = await app.ExecuteInternalModelAsync(requestBody, $"inspiration-merge-{Guid.NewGuid():N}",
                defaultReasoningEffort: reviewEffort);
            var responseBody = execution.Body;
            if (!execution.IsSuccessStatusCode)
            {
                var visionHint = imageCount > 0 && execution.StatusCode == StatusCodes.Status400BadRequest
                    ? "请求中包含附图，请确认所选模型支持识图。"
                    : string.Empty;
                throw new HttpRequestException($"{visionHint}请求失败（HTTP {execution.StatusCode}）：{Truncate(responseBody, 700)}");
            }

            var mergedPrompt = ReadChatAnswer(responseBody).Trim();
            if (string.IsNullOrWhiteSpace(mergedPrompt))
                throw new InvalidDataException("模型未返回合并内容。");
            _latestMergedPrompt = mergedPrompt;
            MergePromptOutputText.Markdown = mergedPrompt;
            MergePromptOutputText.Opacity = 1;
            MergeCopyPromptButton.IsEnabled = true;
            try
            {
                await repository.SetReviewingBatchAsync(_currentWorkspaceId, selectedIds, isReviewing: true);
                await LoadItemsAsync();
            }
            catch
            {
                // 标记在审属于界面辅助优化，不阻断合并结果呈现
            }
            MergeStatusText.Text = $"已合并 {selectedItems.Count} 条灵感（含 {imageCount} 张附图），对应条目已标为“在审”。";
        }
        catch (Exception exception)
        {
            _latestMergedPrompt = string.Empty;
            MergePromptOutputText.Markdown = string.Empty;
            MergePromptOutputText.Opacity = 0.68;
            MergeCopyPromptButton.IsEnabled = false;
            MergeStatusText.Text = "合并失败：" + exception.Message;
        }
        finally
        {
            _mergeGenerationInFlight = false;
            MergeBackButton.IsEnabled = true;
            MergeRegenerateButton.IsEnabled = true;
            UpdateMergeSelectionBindings();
        }
    }

    private void CancelMergeSelectionMode()
    {
        _mergeSelectionMode = false;
        _mergeSelectedItemIds.Clear();
        _mergeCards.Clear();
        _latestMergedPrompt = string.Empty;
        if (MergePromptOutputText is not null)
        {
            MergePromptOutputText.Markdown = string.Empty;
            MergePromptOutputText.Opacity = 0.68;
        }
        if (MergeCopyPromptButton is not null)
            MergeCopyPromptButton.IsEnabled = false;
        if (MergeView is not null)
            MergeView.Visibility = Visibility.Collapsed;
        UpdateMergeSelectionBindings();
    }

    private void UpdateMergeSelectionBindings()
    {
        foreach (var card in _cards)
            card.SetMergeSelectionState(_mergeSelectionMode, _mergeSelectedItemIds.Contains(card.Item.Id));

        NotifyMergeSelectionStateChanged();

        if (MergeButton is null) return;
        MergeButton.Content = !_mergeSelectionMode
            ? "合并"
            : _mergeSelectedItemIds.Count >= 2
                ? $"生成({_mergeSelectedItemIds.Count})"
                : "取消";
        MergeButton.IsEnabled = !_mergeGenerationInFlight;
    }

    private void PinSwitch_Toggled(object sender, RoutedEventArgs e)
        => AlwaysOnTopChanged?.Invoke(PinSwitch.IsOn);

    private void ResetEditor()
    {
        _editingId = null;
        _editingOriginalContent = null;
        _editingItem = null;
        _editingIsReviewing = false;
        _editingPriority = null;
        UpdateEditorReviewButtonState();
        EditContentBox.Text = string.Empty;
        EditAttachmentPanel.Children.Clear();
        EditStatusText.Text = string.Empty;
        UpdateEditSaveStateIndicator();
        EditView.Visibility = Visibility.Collapsed;
        MainView.Visibility = Visibility.Visible;
        NotifyPageLevelChanged();
    }

    private void UpdateEditorReviewButtonState()
    {
        if (EditReviewAgainButton is null) return;

        void UpdateState()
        {
            var isReviewing = _editingId is { } id && _reviewInFlight.ContainsKey(id);
            EditReviewAgainButton.Content = isReviewing ? "评审中" : "重新评审";
            EditReviewAgainButton.IsEnabled = _editingItem is not null && !isReviewing;
        }

        if (DispatcherQueue.HasThreadAccess)
            UpdateState();
        else
            DispatcherQueue.TryEnqueue(UpdateState);
    }

    private void ShowStatus(string message, InfoBarSeverity severity)
    {
        if (EditView.Visibility == Visibility.Visible)
            EditStatusText.Text = message;
        else
            System.Diagnostics.Debug.WriteLine($"Inspiration status card suppressed ({severity}).");
    }

    private sealed record PendingCreateImage(
        byte[] Bytes,
        string MediaType,
        string Extension,
        BitmapImage Preview);

    private sealed record AttachmentGestureTarget(
        string FileName,
        string? FilePath,
        byte[]? ImageBytes);

    private void EnsureListViewScrollToTop()
    {
        var forceScroll = _shouldScrollToTopAfterLoad;
        _shouldScrollToTopAfterLoad = false;
        var targetList = _showArchived ? ArchivedItemsListView : ItemsListView;
        var cardCount = _showArchived ? _archivedCards.Count : _cards.Count;
        if (cardCount == 0) return;
        var scrollViewer = FindVisualChildScrollViewer(targetList);
        var isNearTop = scrollViewer is null || scrollViewer.VerticalOffset < 36.0;
        if (forceScroll || isNearTop)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                var currentList = _showArchived ? ArchivedItemsListView : ItemsListView;
                var currentCards = _showArchived ? _archivedCards : _cards;
                if (currentCards.Count == 0) return;
                var sv = FindVisualChildScrollViewer(currentList);
                sv?.ChangeView(null, 0, null, disableAnimation: true);
                currentList.ScrollIntoView(currentCards[0]);
            });
        }
    }

    private static ScrollViewer? FindVisualChildScrollViewer(DependencyObject? root)
    {
        if (root is null) return null;
        if (root is ScrollViewer sv) return sv;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (FindVisualChildScrollViewer(child) is { } found) return found;
        }
        return null;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);
}

public sealed class InspirationCardViewModel : INotifyPropertyChanged
{
    private static readonly SolidColorBrush ReviewedBorder = Brush(62, 185, 88);
    private static readonly SolidColorBrush UnreviewedBorder = Brush(237, 184, 32);
    private static readonly SolidColorBrush ReviewingBorder = Brush(58, 132, 255);
    private static readonly SolidColorBrush NeutralBackground = Brush(64, 68, 74);
    private static readonly SolidColorBrush NeutralForeground = Brush(220, 224, 230);
    private static readonly SolidColorBrush P0Background = Brush(115, 42, 42);
    private static readonly SolidColorBrush P0Foreground = Brush(255, 125, 118);
    private static readonly SolidColorBrush P1Background = Brush(73, 58, 37);
    private static readonly SolidColorBrush P1Foreground = Brush(255, 190, 77);
    private static readonly SolidColorBrush P2Background = Brush(38, 61, 83);
    private static readonly SolidColorBrush P2Foreground = Brush(118, 190, 255);
    private static readonly SolidColorBrush P3Background = Brush(67, 71, 77);
    private static readonly SolidColorBrush P3Foreground = Brush(205, 210, 218);
    private InspirationItem _item;
    private string? _thumbnailAttachmentId;
    private bool _thumbnailLoadStarted;
    private BitmapImage? _thumbnailSource;
    private bool _mergeSelectionVisible;
    private bool _isMergeSelected;

    public InspirationCardViewModel(InspirationItem item)
    {
        _item = item;
        _thumbnailAttachmentId = item.Attachments.FirstOrDefault()?.Id;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public InspirationItem Item => _item;
    public Visibility MergeSelectionVisibility => _mergeSelectionVisible ? Visibility.Visible : Visibility.Collapsed;
    public bool IsMergeSelected => _isMergeSelected;
    public Visibility AttachmentPreviewVisibility => Item.Attachments.Count == 0
        ? Visibility.Collapsed
        : Visibility.Visible;
    public Visibility MultipleAttachmentVisibility => Item.Attachments.Count < 2
        ? Visibility.Collapsed
        : Visibility.Visible;
    public string AttachmentCountDisplay => $"{Item.Attachments.Count} 张";
    public BitmapImage? ThumbnailSource => _thumbnailSource;
    public string PriorityDisplay => Item.Priority?.ToString() ?? "P–";
    public SolidColorBrush CardBorderBrush => Item.IsReviewing || Item.Review.State is InspirationReviewState.Reviewing or InspirationReviewState.PriorityReviewing
            ? ReviewingBorder
            : Item.Review.State is InspirationReviewState.Reviewed
                ? ReviewedBorder
                : UnreviewedBorder;
    // Three shared status brushes, three tiny immutable nine-slices, never one effect surface per item.
    private static readonly ConditionalWeakTable<SolidColorBrush, WriteableBitmap> StatusRims = new();
    public WriteableBitmap CardGlowSource => StatusRims.GetValue(CardBorderBrush, static brush =>
    {
        var tint = brush.Color;
        var pixels = InspirationCardPresentation.CreateStatusRim(tint.R, tint.G, tint.B);
        var rim = new WriteableBitmap(InspirationCardPresentation.RimSize, InspirationCardPresentation.RimSize);
        using (var stream = rim.PixelBuffer.AsStream())
            stream.Write(pixels, 0, pixels.Length);
        rim.Invalidate();
        return rim;
    });
    public SolidColorBrush PriorityBackground => Item.Priority switch
    {
        InspirationPriority.P0 => P0Background,
        InspirationPriority.P1 => P1Background,
        InspirationPriority.P2 => P2Background,
        InspirationPriority.P3 => P3Background,
        _ => NeutralBackground
    };
    public SolidColorBrush PriorityForeground => Item.Priority switch
    {
        InspirationPriority.P0 => P0Foreground,
        InspirationPriority.P1 => P1Foreground,
        InspirationPriority.P2 => P2Foreground,
        InspirationPriority.P3 => P3Foreground,
        _ => NeutralForeground
    };
    public Visibility ReviewingInactiveVisibility => Item.IsReviewing ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ReviewingActiveVisibility => Item.IsReviewing ? Visibility.Visible : Visibility.Collapsed;
    public SolidColorBrush ReviewingBackground => ReviewingBorder;
    public SolidColorBrush ReviewingForeground => Brush(255, 255, 255);

    public void SetMergeSelectionState(bool selectionVisible, bool selected)
    {
        if (_mergeSelectionVisible != selectionVisible)
        {
            _mergeSelectionVisible = selectionVisible;
            OnPropertyChanged(nameof(MergeSelectionVisibility));
        }
        if (_isMergeSelected != selected)
        {
            _isMergeSelected = selected;
            OnPropertyChanged(nameof(IsMergeSelected));
        }
    }

    public bool TryBeginThumbnailLoad(string attachmentId)
    {
        if (_thumbnailLoadStarted || !string.Equals(_thumbnailAttachmentId, attachmentId, StringComparison.Ordinal))
            return false;
        _thumbnailLoadStarted = true;
        return true;
    }

    public void SetThumbnailSource(string attachmentId, BitmapImage? source)
    {
        if (!string.Equals(_thumbnailAttachmentId, attachmentId, StringComparison.Ordinal)) return;
        _thumbnailSource = source;
        OnPropertyChanged(nameof(ThumbnailSource));
    }

    public void Update(InspirationItem item)
    {
        if (ReferenceEquals(_item, item)) return;
        var previousThumbnailAttachmentId = _thumbnailAttachmentId;
        _item = item;
        var nextThumbnailAttachmentId = item.Attachments.FirstOrDefault()?.Id;
        if (!string.Equals(previousThumbnailAttachmentId, nextThumbnailAttachmentId, StringComparison.Ordinal))
        {
            _thumbnailAttachmentId = nextThumbnailAttachmentId;
            _thumbnailLoadStarted = false;
            _thumbnailSource = null;
            OnPropertyChanged(nameof(ThumbnailSource));
        }
        OnPropertyChanged(nameof(Item));
        OnPropertyChanged(nameof(AttachmentPreviewVisibility));
        OnPropertyChanged(nameof(MultipleAttachmentVisibility));
        OnPropertyChanged(nameof(AttachmentCountDisplay));
        OnPropertyChanged(nameof(PriorityDisplay));
        OnPropertyChanged(nameof(CardBorderBrush));
        OnPropertyChanged(nameof(CardGlowSource));
        OnPropertyChanged(nameof(PriorityBackground));
        OnPropertyChanged(nameof(PriorityForeground));
        OnPropertyChanged(nameof(ReviewingBackground));
        OnPropertyChanged(nameof(ReviewingForeground));
        OnPropertyChanged(nameof(ReviewingInactiveVisibility));
        OnPropertyChanged(nameof(ReviewingActiveVisibility));
    }

    private static SolidColorBrush Brush(byte red, byte green, byte blue)
        => new(Windows.UI.Color.FromArgb(255, red, green, blue));

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class InspirationMergeCardViewModel
{
    private readonly InspirationItem _item;

    public InspirationMergeCardViewModel(InspirationItem item)
        => _item = item ?? throw new ArgumentNullException(nameof(item));

    public string Title => _item.DisplayTitle;
    public string Body => _item.Body;
    public string AttachmentSummary => _item.Attachments.Count == 0
        ? string.Empty
        : $"附图：{_item.Attachments.Count} 张（会发给模型）";
    public Visibility AttachmentSummaryVisibility => _item.Attachments.Count == 0
        ? Visibility.Collapsed
        : Visibility.Visible;
}
