using LLMGateway.Core.Inspirations;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.ToDo;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.ApplicationModel.DataTransfer;

namespace LLMGateway.App;

public sealed partial class InspirationPage : Page
{
    private IInspirationRepository? _repository;
    private IDataDirectoryProvider? _directories;
    private SqliteGatewayConfigurationRepository? _settingsRepository;
    private readonly IReversibleSecretProtector _secretProtector = new WindowsDpapiSecretProtector();
    private readonly ConcurrentDictionary<string, byte> _reviewInFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _deferredAutoReviewIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _todoExportsInFlight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _reviewConcurrency = new(2, 2);
    private readonly SemaphoreSlim _pageInitializationLock = new(1, 1);
    private readonly SemaphoreSlim _reviewModelLoadLock = new(1, 1);
    private readonly SemaphoreSlim _toDoTokenRefreshLock = new(1, 1);
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(20) };
    private static readonly HttpClient GatewayHttpClient = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(90)
    };
    private static readonly HttpClient MicrosoftGraphHttpClient = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };
    private const string ToDoClientIdSetting = "MicrosoftToDo.ClientId";
    private const string ToDoRefreshTokenSetting = "MicrosoftToDo.ProtectedRefreshToken";
    private const string ToDoListIdSetting = "MicrosoftToDo.ListId";
    private const string ToDoLinkSettingPrefix = "Inspiration.ToDoLink.";
    private string? _toDoAccessToken;
    private DateTimeOffset _toDoAccessTokenExpiresAt;
    private bool _initialized;
    private bool _loadingSettings;
    private bool _loadingReviewModels;
    private bool _showArchived;
    private bool _reviewReady;
    private string? _editingId;
    private int _loadVersion;
    private string? _preferredReviewModel;

    public event Action<bool>? AlwaysOnTopChanged;

    public void SetAlwaysOnTop(bool value) => PinSwitch.IsOn = value;

    public InspirationPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        _refreshTimer.Tick += (_, _) => _ = LoadItemsAsync();
    }

    public void Initialize(IInspirationRepository repository, IDataDirectoryProvider directories)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _directories = directories ?? throw new ArgumentNullException(nameof(directories));
        _settingsRepository = new SqliteGatewayConfigurationRepository(directories);
        if (Application.Current is App app)
            app.GatewayStatusChanged += OnGatewayStatusChanged;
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
        _refreshTimer.Start();
        Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => _refreshTimer.Stop();

    private async Task LoadReviewSettingsAsync()
    {
        var settings = _settingsRepository!;
        var autoReview = await settings.GetAppSettingAsync("Inspiration.AutoReview");
        _preferredReviewModel = await settings.GetAppSettingAsync("Inspiration.ReviewModel");
        _loadingSettings = true;
        AutoReviewSwitch.IsOn = string.Equals(autoReview, "true", StringComparison.OrdinalIgnoreCase);
        _loadingSettings = false;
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
        _loadingSettings = true;
        ReviewModelCombo.IsEnabled = false;
        ReviewModelCombo.Items.Clear();
        try
        {
            if (Application.Current is not App app || !app.GatewayRunning)
            {
                ReviewModelCombo.Items.Add(new ComboBoxItem { Content = "网关启动后可选择模型", IsEnabled = false });
                return;
            }

            var key = await GetLocalApiKeyAsync();
            if (key is null)
            {
                ReviewModelCombo.Items.Add(new ComboBoxItem { Content = "请先创建并启用 Local API Key", IsEnabled = false });
                return;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, GatewayBaseUri(app) + "/v1/models");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await GatewayHttpClient.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(body);
            var models = document.RootElement.GetProperty("data").EnumerateArray()
                .Select(element => element.TryGetProperty("id", out var id) ? id.GetString() : null)
                .Where(static id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            foreach (var model in models)
            {
                ReviewModelCombo.Items.Add(new ComboBoxItem { Content = model, Tag = model });
            }
            if (models.Length > 0)
            {
                ReviewModelCombo.SelectedItem = ReviewModelCombo.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), _preferredReviewModel, StringComparison.Ordinal))
                    ?? ReviewModelCombo.Items[0];
                if (string.IsNullOrWhiteSpace(_preferredReviewModel))
                {
                    _preferredReviewModel = (ReviewModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
                    if (_preferredReviewModel is not null)
                        await _settingsRepository!.SetAppSettingAsync("Inspiration.ReviewModel", _preferredReviewModel);
                }
            }
            else
            {
                ReviewModelCombo.Items.Add(new ComboBoxItem { Content = "当前没有启用模型", IsEnabled = false });
            }
            _reviewReady = models.Length > 0;
            if (_reviewReady)
                _deferredAutoReviewIds.Clear();
        }
        catch (Exception exception)
        {
            ReviewModelCombo.Items.Clear();
            ReviewModelCombo.Items.Add(new ComboBoxItem { Content = "读取网关模型失败", IsEnabled = false });
            ShowStatus("无法读取评审模型列表：" + exception.Message, InfoBarSeverity.Warning);
        }
        finally
        {
            _loadingSettings = false;
            ReviewModelCombo.IsEnabled = _reviewReady;
            _loadingReviewModels = false;
        }
    }

    private async Task<string?> GetLocalApiKeyAsync()
    {
        var snapshot = await _settingsRepository!.LoadAsync();
        var key = snapshot.LocalApiKeys.FirstOrDefault(static item => item.Enabled && !string.IsNullOrWhiteSpace(item.ProtectedRawKey));
        if (key?.ProtectedRawKey is null) return null;
        try
        {
            return _secretProtector.Unprotect(key.ProtectedRawKey);
        }
        catch
        {
            return null;
        }
    }

    private static string GatewayBaseUri(App app) => $"http://127.0.0.1:{app.GatewayPort}";

    private void OnGatewayStatusChanged()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(OnGatewayStatusChanged);
            return;
        }
        if (Application.Current is App app && app.GatewayRunning)
            _ = ReloadModelsAndResumeAsync();
        else
            _reviewReady = false;
    }

    private async Task ReloadModelsAndResumeAsync()
    {
        await LoadReviewModelsAsync();
        if (_reviewReady)
            _deferredAutoReviewIds.Clear();
        await LoadItemsAsync();
    }

    private async void AutoReviewSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _settingsRepository is null) return;
        try
        {
            await _settingsRepository.SetAppSettingAsync("Inspiration.AutoReview", AutoReviewSwitch.IsOn ? "true" : "false");
            if (AutoReviewSwitch.IsOn)
            {
                if (!_reviewReady && !_loadingReviewModels)
                    await LoadReviewModelsAsync();
                if (_reviewReady)
                {
                    _deferredAutoReviewIds.Clear();
                    if (ItemsListView.ItemsSource is IEnumerable<InspirationItem> items)
                        ResumeRecentReviewQueue(items.ToArray());
                }
            }
        }
        catch (Exception exception)
        {
            ShowStatus("保存自动评审设置失败：" + exception.Message, InfoBarSeverity.Error);
        }
    }

    private async void ReviewModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || !_initialized || _settingsRepository is null) return;
        _preferredReviewModel = (ReviewModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        if (_preferredReviewModel is null) return;
        try
        {
            await _settingsRepository.SetAppSettingAsync("Inspiration.ReviewModel", _preferredReviewModel);
            _deferredAutoReviewIds.Clear();
            if (ItemsListView.ItemsSource is IEnumerable<InspirationItem> items)
                ResumeRecentReviewQueue(items.ToArray());
        }
        catch (Exception exception)
        {
            ShowStatus("保存评审模型失败：" + exception.Message, InfoBarSeverity.Error);
        }
    }

    private async Task LoadItemsAsync()
    {
        var repository = _repository;
        if (repository is null) return;
        var version = Interlocked.Increment(ref _loadVersion);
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

            var all = await repository.ListAsync(InspirationWorkspace.Local, includeArchived: _showArchived);
            if (version != Volatile.Read(ref _loadVersion)) return;
            var priorOffset = FindDescendant<ScrollViewer>(ItemsListView)?.VerticalOffset ?? 0;
            ItemsListView.ItemsSource = all.Where(item => (item.ArchivedAtUtc is not null) == _showArchived).ToArray();
            DispatcherQueue.TryEnqueue(() => FindDescendant<ScrollViewer>(ItemsListView)?.ChangeView(null, priorOffset, null, disableAnimation: true));
            StatusInfoBar.IsOpen = false;
            ResumeRecentReviewQueue(all);
        }
        catch (Exception exception)
        {
            if (version != Volatile.Read(ref _loadVersion)) return;
            ShowStatus("读取灵感失败：" + exception.Message, InfoBarSeverity.Error);
        }
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_repository is null) return;
        if (string.IsNullOrWhiteSpace(BodyBox.Text))
        {
            ShowStatus("先写下一段灵感正文，再保存。", InfoBarSeverity.Warning);
            BodyBox.Focus(FocusState.Programmatic);
            return;
        }

        var priority = PriorityCombo.SelectedIndex switch
        {
            1 => InspirationPriority.P0,
            2 => InspirationPriority.P1,
            3 => InspirationPriority.P2,
            4 => InspirationPriority.P3,
            _ => (InspirationPriority?)null
        };

        try
        {
            string savedId;
            if (_editingId is { } id)
            {
                var updated = await _repository.UpdateAsync(
                    InspirationWorkspace.Local,
                    id,
                    TitleBox.Text,
                    BodyBox.Text,
                    priority,
                    ReviewingSwitch.IsOn);
                if (updated is null)
                {
                    ShowStatus("这条灵感已被归档或移除，请刷新列表后重试。", InfoBarSeverity.Warning);
                    return;
                }
                savedId = updated.Id;
                await _repository.SetReviewAsync(InspirationWorkspace.Local, savedId,
                    new InspirationReview(AutoReviewSwitch.IsOn ? InspirationReviewState.Queued : InspirationReviewState.None,
                        null, null, null, null, null));
                ShowStatus("灵感已更新。", InfoBarSeverity.Success);
            }
            else
            {
                var created = await _repository.CreateAsync(
                    InspirationWorkspace.Local,
                    TitleBox.Text,
                    BodyBox.Text,
                    priority,
                    source: "user");
                savedId = created.Id;
                if (ReviewingSwitch.IsOn)
                    await _repository.UpdateAsync(InspirationWorkspace.Local, created.Id, created.Title, created.Body, created.Priority, true);
                if (AutoReviewSwitch.IsOn)
                    await _repository.SetReviewAsync(InspirationWorkspace.Local, savedId,
                        new InspirationReview(InspirationReviewState.Queued, null, null, null, null, null));
                ShowStatus("已保存到本机灵感库。", InfoBarSeverity.Success);
            }

            ResetEditor();
            await LoadItemsAsync();
            if (AutoReviewSwitch.IsOn)
                _ = ReviewItemAsync(savedId, autoTriggered: true);
        }
        catch (Exception exception)
        {
            ShowStatus("保存失败：" + exception.Message, InfoBarSeverity.Error);
        }
    }

    private void EditButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InspirationItem item || item.ArchivedAtUtc is not null) return;
        _editingId = item.Id;
        TitleBox.Text = item.Title ?? string.Empty;
        BodyBox.Text = item.Body;
        PriorityCombo.SelectedIndex = item.Priority switch
        {
            InspirationPriority.P0 => 1,
            InspirationPriority.P1 => 2,
            InspirationPriority.P2 => 3,
            InspirationPriority.P3 => 4,
            _ => 0
        };
        ReviewingSwitch.IsOn = item.IsReviewing;
        SaveButton.Content = "保存修改";
        CancelEditButton.Visibility = Visibility.Visible;
        BodyBox.Focus(FocusState.Programmatic);
        BodyBox.SelectionStart = BodyBox.Text.Length;
    }

    private async void ArchiveRestoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (_repository is null || (sender as Button)?.Tag is not InspirationItem item) return;
        try
        {
            if (item.ArchivedAtUtc is null)
            {
                await _repository.ArchiveAsync(InspirationWorkspace.Local, item.Id);
                if (_editingId == item.Id) ResetEditor();
                ShowStatus("已归档，可在归档列表中恢复。", InfoBarSeverity.Success);
            }
            else
            {
                await _repository.RestoreAsync(InspirationWorkspace.Local, item.Id);
                ShowStatus("灵感已恢复。", InfoBarSeverity.Success);
            }
            await LoadItemsAsync();
        }
        catch (Exception exception)
        {
            ShowStatus("操作失败：" + exception.Message, InfoBarSeverity.Error);
        }
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InspirationItem item) return;
        var package = new DataPackage();
        package.SetText(item.Body);
        Clipboard.SetContent(package);
        ShowStatus("已复制灵感正文。", InfoBarSeverity.Success);
    }

    private async void ReviewButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InspirationItem item) return;
        await ReviewItemAsync(item.Id, autoTriggered: false);
    }

    private void ResumeRecentReviewQueue(IReadOnlyCollection<InspirationItem> items)
    {
        if (!AutoReviewSwitch.IsOn || _showArchived || !_reviewReady ||
            Application.Current is not App app || !app.GatewayRunning) return;
        var recentCutoff = DateTime.UtcNow.AddDays(-1);
        foreach (var item in items
                     .Where(item => item.ArchivedAtUtc is null && item.CreatedAtUtc >= recentCutoff &&
                                    (item.Review.State is InspirationReviewState.None or InspirationReviewState.Queued or InspirationReviewState.Reviewing) &&
                                    !_deferredAutoReviewIds.ContainsKey(item.Id))
                     .Take(40))
        {
            _ = ReviewItemAsync(item.Id, autoTriggered: true);
        }
    }

    private async Task ReviewItemAsync(string id, bool autoTriggered)
    {
        var repository = _repository;
        if (repository is null || !_reviewInFlight.TryAdd(id, 0)) return;
        await _reviewConcurrency.WaitAsync();
        InspirationItem? original = null;
        try
        {
            if (autoTriggered && !AutoReviewSwitch.IsOn) return;
            original = await repository.GetAsync(InspirationWorkspace.Local, id);
            if (original is null || original.ArchivedAtUtc is not null) return;
            var modelId = (ReviewModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            if (string.IsNullOrWhiteSpace(modelId) || Application.Current is not App app || !app.GatewayRunning)
            {
                _deferredAutoReviewIds.TryAdd(id, 0);
                await SaveReviewStateAsync(original, InspirationReviewState.Queued, null);
                if (!autoTriggered)
                    ShowStatus("灵感已保存，等待网关启动并选择可用评审模型。", InfoBarSeverity.Warning);
                return;
            }

            var apiKey = await GetLocalApiKeyAsync();
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                _deferredAutoReviewIds.TryAdd(id, 0);
                await SaveReviewStateAsync(original, InspirationReviewState.Queued, "需要已启用且可恢复的 Local API Key");
                if (!autoTriggered)
                    ShowStatus("找不到可用的 Local API Key；灵感仍保存在本机，可配置 Key 后重试。", InfoBarSeverity.Warning);
                return;
            }

            await repository.SetReviewAsync(InspirationWorkspace.Local, id,
                new InspirationReview(InspirationReviewState.Reviewing, original.Review.Text,
                    original.Review.SuggestedPriority, modelId, original.Review.ReviewedAtUtc, null));
            await LoadItemsAsync();

            var contextItems = await repository.ListAsync(InspirationWorkspace.Local);
            var context = string.Join("\n", contextItems
                .Where(item => item.Id != original.Id)
                .Take(40)
                .Select(item => $"- {item.DisplayTitle}: {Truncate(item.Body, 280)}"));
            var userPrompt = new StringBuilder()
                .AppendLine("请评审下面这条灵感。指出价值、关键不确定性和一个低成本验证动作；不要替用户做决定。")
                .AppendLine("只返回 JSON：{\"review\":\"不超过 180 个汉字的建议\",\"suggested_priority\":\"P0/P1/P2/P3/null\"}。")
                .AppendLine("用户优先级仅供参考；建议优先级是独立建议，不得改动原条目的用户设置。")
                .AppendLine("\n当前灵感：")
                .AppendLine(Truncate(original.Title is null ? original.Body : original.Title + "\n" + original.Body, 12_000))
                .AppendLine("\n同一灵感库中的相关条目（最多 40 条）：")
                .AppendLine(context.Length == 0 ? "（无）" : context)
                .ToString();
            var requestBody = JsonSerializer.Serialize(new
            {
                model = modelId,
                stream = false,
                messages = new[]
                {
                    new { role = "system", content = "你是灵感评审助手。保持简洁、具体、建设性。绝不改写或覆盖用户原文。" },
                    new { role = "user", content = userPrompt }
                }
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, GatewayBaseUri(app) + "/v1/chat/completions");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            request.Content = new StringContent(requestBody, Encoding.UTF8, "application/json");
            using var response = await GatewayHttpClient.SendAsync(request);
            var responseBody = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"网关返回 HTTP {(int)response.StatusCode}: {Truncate(responseBody, 700)}");

            var answer = ReadChatAnswer(responseBody);
            var (reviewText, suggestedPriority) = ParseReviewAnswer(answer);
            if (string.IsNullOrWhiteSpace(reviewText))
                throw new InvalidDataException("评审模型返回了空内容。");

            var latest = await repository.GetAsync(InspirationWorkspace.Local, id);
            if (latest is null || latest.ArchivedAtUtc is not null) return;
            if (latest.UpdatedAtUtc != original.UpdatedAtUtc)
            {
                _deferredAutoReviewIds.TryAdd(id, 0);
                var nextState = AutoReviewSwitch.IsOn ? InspirationReviewState.Queued : InspirationReviewState.None;
                await repository.SetReviewAsync(InspirationWorkspace.Local, id,
                    new InspirationReview(nextState, latest.Review.Text, latest.Review.SuggestedPriority,
                        latest.Review.ModelId, latest.Review.ReviewedAtUtc, null));
                ShowStatus("评审期间灵感已被修改；旧评审结果已丢弃，将按当前内容重新评审。", InfoBarSeverity.Informational);
                return;
            }

            await repository.SetReviewAsync(InspirationWorkspace.Local, id,
                new InspirationReview(InspirationReviewState.Reviewed, reviewText, suggestedPriority,
                    modelId, DateTime.UtcNow, null));
            ShowStatus("AI 评审已完成；原文和用户优先级保持不变。", InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            if (original is not null)
            {
                var safeError = Truncate(exception.Message, 1000);
                await SaveReviewStateAsync(original, InspirationReviewState.Failed, safeError);
            }
            ShowStatus("AI 评审失败；原始灵感仍已保存。" + Environment.NewLine + exception.Message, InfoBarSeverity.Warning);
        }
        finally
        {
            _reviewConcurrency.Release();
            _reviewInFlight.TryRemove(id, out _);
            await LoadItemsAsync();
        }
    }

    private async Task SaveReviewStateAsync(InspirationItem item, InspirationReviewState state, string? error)
    {
        await _repository!.SetReviewAsync(InspirationWorkspace.Local, item.Id,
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

    private static (string Text, InspirationPriority? Priority) ParseReviewAnswer(string answer)
    {
        var jsonText = answer.Trim();
        if (jsonText.StartsWith("```", StringComparison.Ordinal))
        {
            var newline = jsonText.IndexOf('\n');
            var endFence = jsonText.LastIndexOf("```", StringComparison.Ordinal);
            if (newline >= 0 && endFence > newline) jsonText = jsonText[(newline + 1)..endFence].Trim();
        }
        try
        {
            using var document = JsonDocument.Parse(jsonText);
            var root = document.RootElement;
            var text = root.TryGetProperty("review", out var review) ? review.GetString() : null;
            InspirationPriority? priority = null;
            if (root.TryGetProperty("suggested_priority", out var suggestion) &&
                suggestion.ValueKind == JsonValueKind.String &&
                Enum.TryParse<InspirationPriority>(suggestion.GetString(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
                priority = parsed;
            return (text ?? answer, priority);
        }
        catch (JsonException)
        {
            return (answer, null);
        }
    }

    private static string Truncate(string value, int maximumLength)
        => value.Length <= maximumLength ? value : value[..maximumLength] + "…";

    private async void TodoSettingsButton_Click(object sender, RoutedEventArgs e)
        => await ShowToDoSettingsAsync();

    private async Task ShowToDoSettingsAsync()
    {
        if (_settingsRepository is null) return;
        var panel = new StackPanel { Spacing = 10, Padding = new Thickness(4) };
        panel.Children.Add(new TextBlock
        {
            Text = "可选的一次性导出：本机 SQLite 始终是主存储；不会双向同步，也不会自动修改或删除 To Do 任务。需要你自己的 Microsoft Entra 公共客户端应用注册，不需要 Client Secret。Microsoft 365 中国世纪互联云不支持此 Graph 接口。",
            TextWrapping = TextWrapping.Wrap
        });
        var clientIdBox = new TextBox { Header = "Microsoft Entra 应用 Client ID", PlaceholderText = "粘贴应用程序（客户端）ID" };
        clientIdBox.Text = await _settingsRepository.GetAppSettingAsync(ToDoClientIdSetting) ?? string.Empty;
        var redirectText = new TextBlock
        {
            Text = "注册为“移动和桌面应用”的本机公共客户端，并允许 localhost 回环 URI（/oauth/callback/）；只授予 delegated Tasks.ReadWrite 与 User.Read。不要填写或保存客户端密钥。",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.7
        };
        var connectButton = new Button { Content = "保存并登录 Microsoft", HorizontalAlignment = HorizontalAlignment.Left };
        var signOutButton = new Button { Content = "清除此设备上的 To Do 登录", HorizontalAlignment = HorizontalAlignment.Left };
        var listCombo = new ComboBox { Header = "导出目标清单", PlaceholderText = "登录后选择清单", HorizontalAlignment = HorizontalAlignment.Stretch };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.78 };
        var dialog = new ContentDialog
        {
            Title = "Microsoft To Do（可选）",
            Content = panel,
            CloseButtonText = "完成",
            XamlRoot = XamlRoot
        };
        panel.Children.Add(clientIdBox);
        panel.Children.Add(redirectText);
        panel.Children.Add(connectButton);
        panel.Children.Add(listCombo);
        panel.Children.Add(signOutButton);
        panel.Children.Add(status);

        var loadingLists = false;
        listCombo.SelectionChanged += async (_, _) =>
        {
            if (loadingLists || listCombo.SelectedItem is not ComboBoxItem { Tag: string selectedId }) return;
            try
            {
                await _settingsRepository.SetAppSettingAsync(ToDoListIdSetting, selectedId);
                status.Text = "导出目标清单已保存。";
            }
            catch (Exception exception)
            {
                status.Text = "保存清单失败：" + exception.Message;
            }
        };

        connectButton.Click += async (_, _) =>
        {
            var clientId = clientIdBox.Text.Trim();
            if (clientId.Length == 0)
            {
                status.Text = "请先填写你自己的 Entra 应用 Client ID。";
                return;
            }
            connectButton.IsEnabled = false;
            status.Text = "正在打开系统浏览器……请在 Microsoft 页面完成登录和授权。";
            try
            {
                await _settingsRepository.SetAppSettingAsync(ToDoClientIdSetting, clientId);
                using var oauth = new MicrosoftToDoOAuthClient();
                var tokens = await oauth.AuthorizeAsync(clientId);
                await StoreToDoTokensAsync(tokens);
                status.Text = "登录成功。令牌已用当前 Windows 用户 DPAPI 加密保存。";
                loadingLists = true;
                await LoadToDoTaskListsAsync(listCombo, status);
                loadingLists = false;
            }
            catch (Exception exception)
            {
                loadingLists = false;
                status.Text = "登录或清单读取失败：" + Truncate(exception.Message, 700);
            }
            finally
            {
                connectButton.IsEnabled = true;
            }
        };

        signOutButton.Click += async (_, _) =>
        {
            await _toDoTokenRefreshLock.WaitAsync();
            try
            {
                _toDoAccessToken = null;
                _toDoAccessTokenExpiresAt = DateTimeOffset.MinValue;
                await _settingsRepository.SetAppSettingAsync(ToDoRefreshTokenSetting, string.Empty);
                await _settingsRepository.SetAppSettingAsync(ToDoListIdSetting, string.Empty);
                listCombo.Items.Clear();
                status.Text = "已清除本机保存的 To Do 令牌；Microsoft 端的授权不会被撤销。";
            }
            finally
            {
                _toDoTokenRefreshLock.Release();
            }
        };

        try
        {
            loadingLists = true;
            var accessToken = await GetToDoAccessTokenAsync();
            if (!string.IsNullOrWhiteSpace(accessToken))
                await LoadToDoTaskListsAsync(listCombo, status, accessToken);
            else
                status.Text = "尚未登录。配置 Client ID 后选择“保存并登录 Microsoft”。";
        }
        catch (Exception exception)
        {
            status.Text = "读取 To Do 登录状态失败：" + Truncate(exception.Message, 700);
        }
        finally
        {
            loadingLists = false;
        }

        await dialog.ShowAsync();
    }

    private async Task LoadToDoTaskListsAsync(ComboBox listCombo, TextBlock status, string? token = null)
    {
        token ??= await GetToDoAccessTokenAsync();
        if (string.IsNullOrWhiteSpace(token))
        {
            status.Text = "登录令牌不可用。请重新登录。";
            return;
        }
        var client = new MicrosoftToDoGraphClient(MicrosoftGraphHttpClient, token);
        var lists = await client.ListTaskListsAsync();
        listCombo.Items.Clear();
        foreach (var list in lists)
            listCombo.Items.Add(new ComboBoxItem { Content = list.DisplayName, Tag = list.Id });
        if (lists.Count == 0)
        {
            status.Text = "该 Microsoft 账号没有可用的 To Do 清单。";
            return;
        }

        var preferredId = await _settingsRepository!.GetAppSettingAsync(ToDoListIdSetting);
        var selection = listCombo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), preferredId, StringComparison.Ordinal))
            ?? listCombo.Items[0] as ComboBoxItem;
        listCombo.SelectedItem = selection;
        if (selection?.Tag is string listId)
            await _settingsRepository.SetAppSettingAsync(ToDoListIdSetting, listId);
        status.Text = $"已读取 {lists.Count} 个清单。导出是单向操作，不会自动更新本机灵感或远端任务。";
    }

    private async Task<string?> GetToDoAccessTokenAsync()
    {
        await _toDoTokenRefreshLock.WaitAsync();
        try
        {
            if (_toDoAccessToken is not null && _toDoAccessTokenExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2))
                return _toDoAccessToken;
            if (_settingsRepository is null) return null;
            var clientId = await _settingsRepository.GetAppSettingAsync(ToDoClientIdSetting);
            var protectedRefreshToken = await _settingsRepository.GetAppSettingAsync(ToDoRefreshTokenSetting);
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(protectedRefreshToken)) return null;
            var refreshToken = _secretProtector.Unprotect(protectedRefreshToken);
            using var oauth = new MicrosoftToDoOAuthClient();
            var tokens = await oauth.RefreshAsync(clientId, refreshToken);
            await StoreToDoTokensAsync(tokens);
            return tokens.AccessToken;
        }
        finally
        {
            _toDoTokenRefreshLock.Release();
        }
    }

    private async Task StoreToDoTokensAsync(MicrosoftToDoOAuthTokens tokens)
    {
        _toDoAccessToken = tokens.AccessToken;
        _toDoAccessTokenExpiresAt = tokens.ExpiresAt;
        await _settingsRepository!.SetAppSettingAsync(ToDoRefreshTokenSetting, _secretProtector.Protect(tokens.RefreshToken));
    }

    private async void ExportTodoButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not InspirationItem item || _settingsRepository is null) return;
        if (!_todoExportsInFlight.TryAdd(item.Id, 0)) return;
        button.IsEnabled = false;
        try
        {
            if (item.ArchivedAtUtc is not null)
            {
                ShowStatus("先恢复灵感，再导出到 To Do。", InfoBarSeverity.Warning);
                return;
            }
            var linkSettingKey = ToDoLinkSettingPrefix + item.Id;
            var existingLink = await _settingsRepository.GetAppSettingAsync(linkSettingKey);
            if (!string.IsNullOrWhiteSpace(existingLink))
            {
                ShowStatus("此灵感已导出过。为避免在 Microsoft To Do 生成重复任务，本版不重复导出或双向同步。", InfoBarSeverity.Informational);
                return;
            }

            var listId = await _settingsRepository.GetAppSettingAsync(ToDoListIdSetting);
            if (string.IsNullOrWhiteSpace(listId))
            {
                ShowStatus("先在 To Do 设置中登录并选择目标清单。", InfoBarSeverity.Warning);
                await ShowToDoSettingsAsync();
                return;
            }
            var token = await GetToDoAccessTokenAsync();
            if (string.IsNullOrWhiteSpace(token))
            {
                ShowStatus("To Do 登录已过期，请重新登录。", InfoBarSeverity.Warning);
                await ShowToDoSettingsAsync();
                return;
            }

            var importance = item.Priority switch
            {
                InspirationPriority.P0 or InspirationPriority.P1 => MicrosoftToDoImportance.High,
                InspirationPriority.P3 => MicrosoftToDoImportance.Low,
                _ => MicrosoftToDoImportance.Normal
            };
            var taskStatus = item.IsReviewing ? MicrosoftToDoStatus.InProgress : MicrosoftToDoStatus.NotStarted;
            var graph = new MicrosoftToDoGraphClient(MicrosoftGraphHttpClient, token);
            var taskTitle = item.DisplayTitle;
            if (taskTitle.Length > 255)
            {
                var titleLength = char.IsHighSurrogate(taskTitle[254]) ? 254 : 255;
                taskTitle = taskTitle[..titleLength];
            }
            var created = await graph.CreateTaskAsync(listId, taskTitle, item.Body, importance, taskStatus);
            await _settingsRepository.SetAppSettingAsync(linkSettingKey,
                JsonSerializer.Serialize(new { listId, taskId = created.Id, exportedAtUtc = DateTimeOffset.UtcNow }));
            ShowStatus("已单向导出到 Microsoft To Do；后续更改不会自动同步。", InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowStatus("导出到 Microsoft To Do 失败；本机灵感未受影响。" + Environment.NewLine + Truncate(exception.Message, 700), InfoBarSeverity.Warning);
        }
        finally
        {
            _todoExportsInFlight.TryRemove(item.Id, out _);
            button.IsEnabled = true;
        }
    }

    private async void AttachmentsButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is InspirationItem item)
            await ManageAttachmentsAsync(item);
    }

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
            Content = new ScrollViewer { Content = gallery, MaxHeight = 520 },
            PrimaryButtonText = "完成",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        async Task RefreshGalleryAsync()
        {
            imageList.Children.Clear();
            var current = await _repository.GetAsync(InspirationWorkspace.Local, item.Id);
            if (current is null || current.Attachments.Count == 0)
            {
                imageList.Children.Add(new TextBlock { Text = "尚未添加图片。图片仅存储在本机。", Opacity = 0.7 });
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
                remove.Click += async (_, _) =>
                {
                    await _repository.RemoveAttachmentAsync(InspirationWorkspace.Local, item.Id, attachment.Id);
                    await RefreshGalleryAsync();
                };
                Grid.SetColumn(remove, 2);
                row.Children.Add(remove);
                imageList.Children.Add(row);
            }
        }

        addButton.Click += async (_, _) =>
        {
            try
            {
                var (bytes, mediaType, extension) = await ReadClipboardImageAsync();
                var attachmentId = Guid.NewGuid().ToString("N");
                var relativePath = $"inspirations/{item.Id}/{attachmentId}{extension}";
                var fullPath = _directories.GetFilePath(relativePath);
                await File.WriteAllBytesAsync(fullPath, bytes);
                try
                {
                    await _repository.AddAttachmentAsync(
                        InspirationWorkspace.Local,
                        item.Id,
                        "灵感图片" + extension,
                        relativePath,
                        mediaType,
                        bytes.LongLength);
                }
                catch
                {
                    if (File.Exists(fullPath)) File.Delete(fullPath);
                    throw;
                }
                await RefreshGalleryAsync();
                ShowStatus("图片已保存到本机灵感附件目录。", InfoBarSeverity.Success);
            }
            catch (Exception exception)
            {
                ShowStatus("添加图片失败：" + exception.Message, InfoBarSeverity.Warning);
            }
        };

        await RefreshGalleryAsync();
        await dialog.ShowAsync();
        await LoadItemsAsync();
    }

    private static async Task<(byte[] Bytes, string MediaType, string Extension)> ReadClipboardImageAsync()
    {
        var content = Clipboard.GetContent();
        if (!content.Contains(StandardDataFormats.Bitmap))
            throw new InvalidOperationException("剪贴板中没有图片；请先复制一张图片。");
        var reference = await content.GetBitmapAsync();
        using var stream = await reference.OpenReadAsync();
        if (stream.Size is <= 0 or > SqliteInspirationRepository.MaximumAttachmentBytes)
            throw new InvalidOperationException("图片为空或超过单张 8 MiB 限制。");
        var mediaType = stream.ContentType.ToLowerInvariant();
        var extension = mediaType switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            _ => throw new InvalidOperationException("只支持 PNG、JPEG、WebP 或 GIF 图片。")
        };

        using var reader = new DataReader(stream.GetInputStreamAt(0));
        var expected = checked((uint)stream.Size);
        var loaded = await reader.LoadAsync(expected);
        if (loaded != expected) throw new InvalidDataException("未能完整读取剪贴板图片数据。");
        var bytes = new byte[expected];
        reader.ReadBytes(bytes);
        return (bytes, mediaType, extension);
    }

    private async void ArchiveButton_Click(object sender, RoutedEventArgs e)
    {
        _showArchived = !_showArchived;
        ArchiveButton.Content = _showArchived ? "返回灵感" : "查看归档";
        if (_editingId is not null) ResetEditor();
        await LoadItemsAsync();
    }

    private void CancelEditButton_Click(object sender, RoutedEventArgs e) => ResetEditor();

    private void PinSwitch_Toggled(object sender, RoutedEventArgs e)
        => AlwaysOnTopChanged?.Invoke(PinSwitch.IsOn);

    private void ResetEditor()
    {
        _editingId = null;
        TitleBox.Text = string.Empty;
        BodyBox.Text = string.Empty;
        PriorityCombo.SelectedIndex = 0;
        ReviewingSwitch.IsOn = false;
        SaveButton.Content = "保存灵感";
        CancelEditButton.Visibility = Visibility.Collapsed;
    }

    private void ShowStatus(string message, InfoBarSeverity severity)
    {
        StatusInfoBar.Message = message;
        StatusInfoBar.Severity = severity;
        StatusInfoBar.IsOpen = true;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) return match;
            var descendant = FindDescendant<T>(child);
            if (descendant is not null) return descendant;
        }
        return null;
    }
}
