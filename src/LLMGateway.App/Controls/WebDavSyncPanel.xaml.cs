using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Sync;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App.Controls;

public sealed partial class WebDavSyncPanel : UserControl
{
    private WebDavSyncCoordinator? _coordinator;
    private IReversibleSecretProtector? _secretProtector;
    private SqliteGatewayConfigurationRepository? _repository;
    private DispatcherTimer? _autoSyncTimer;
    private bool _initializing = true;

    public bool ExternalAutoSyncManaged { get; set; }
    public event EventHandler? AutoSyncSettingsChanged;
    public event Action<string, InfoBarSeverity>? StatusToastRequested;
    public event EventHandler? StatusToastDismissRequested;

    public const string ServerUrlSettingKey = "Sync.WebDav.ServerUrl";
    public const string UserNameSettingKey = "Sync.WebDav.UserName";
    public const string ProtectedPasswordSettingKey = "Sync.WebDav.ProtectedPassword";
    public const string SpaceIdSettingKey = "Sync.WebDav.SpaceId";
    public const string ProtectedPassphraseSettingKey = "Sync.WebDav.ProtectedPassphrase";
    public const string ScopeOptionsSettingKey = "Sync.WebDav.ScopeOptions";
    public const string AutoSyncEnabledSettingKey = "Sync.WebDav.AutoSyncEnabled";
    public const string LastSyncTimeSettingKey = "Sync.WebDav.LastSyncTimeUtc";

    // No production caller until fixed-scope transport/authority and session hosting are reviewed.
    // Editing the target never transfers a grant or an existing suggestion to another account.
    internal void SetKeyEnrollmentHost(IWebDavKeyEnrollmentPort? selected, Action? onStateChanged = null)
    {
        DetachKeyEnrollment();
        if (selected is null) return;
        KeyEnrollmentHost.Content = new WebDavKeyEnrollmentView(selected, onStateChanged);
        KeyEnrollmentHost.Visibility = Visibility.Visible;
    }
    internal void SetKeyInboxHost(Window owner, IWebDavKeyInboxPort? selected)
    {
        DetachKeyInbox();
        if (selected is null) return;
        KeyInboxHost.Content = new WebDavKeyInboxView(owner, selected);
        KeyInboxHost.Visibility = Visibility.Visible;
    }
    internal void SetKeyPublisherHost(Window owner, IWebDavKeyPublisherPort? selected)
    {
        DetachKeyPublisher();
        if (selected is null) return;
        KeyPublisherHost.Content = new WebDavKeyPublisherView(owner, selected);
        KeyPublisherHost.Visibility = Visibility.Visible;
    }
    private void DetachKeyInbox()
    {
        var old = KeyInboxHost.Content as WebDavKeyInboxView;
        KeyInboxHost.Content = null;
        KeyInboxHost.Visibility = Visibility.Collapsed;
        old?.Dispose();
    }
    private void DetachKeyPublisher()
    {
        var old = KeyPublisherHost.Content as WebDavKeyPublisherView;
        KeyPublisherHost.Content = null;
        KeyPublisherHost.Visibility = Visibility.Collapsed;
        old?.Dispose();
    }
    private void DetachKeyEnrollment()
    {
        var old = KeyEnrollmentHost.Content as WebDavKeyEnrollmentView;
        KeyEnrollmentHost.Content = null;
        KeyEnrollmentHost.Visibility = Visibility.Collapsed;
        old?.Dispose();
    }
    private void DetachKeyLayoutHosts()
    {
        DetachKeyEnrollment();
        DetachKeyInbox();
        DetachKeyPublisher();
    }

    public WebDavSyncPanel()
    {
        InitializeComponent();
        SyncProjectMemoriesCheckBox.Checked += MemoryScopeChanged;
        SyncProjectMemoriesCheckBox.Unchecked += MemoryScopeChanged;
        foreach (var box in new[] { ServerUrlBox, UserNameBox, SpaceIdBox })
            box.RegisterPropertyChangedCallback(TextBox.TextProperty, (_, _) => DetachKeyLayoutHosts());
        foreach (var pw in new[] { PasswordBox, PassphraseBox })
        {
            pw.RegisterPropertyChangedCallback(PasswordBox.PasswordProperty, (_, _) => DetachKeyLayoutHosts());
            pw.PasswordChanging += (_, args) => { if (args.IsContentChanging) DetachKeyLayoutHosts(); };
        }
        foreach (var box in new[] { ServerUrlBox, UserNameBox, SpaceIdBox })
            box.TextChanged += (_, _) =>
            {
                if (!_initializing)
                {
                    SyncStatusText.Text = string.Empty;
                    StatusToastDismissRequested?.Invoke(this, EventArgs.Empty);
                }
                if (!_initializing) _ = UiAsyncEventGuard.RunSafeAsync(RefreshConflictListAsync, "WebDavSyncPanel.ScopeChanged");
            };
        TestConnectionButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(async () => {await TestConnectionAsync();
        }, "WebDavSyncPanel.TestConnectionButton", _ => ShowInfoBar("操作未能完成，请重试。", InfoBarSeverity.Error));
        SaveSettingsButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(async () => {await SaveSettingsAsync(showInfo: true);
        }, "WebDavSyncPanel.SaveSettingsButton", _ => ShowInfoBar("操作未能完成，请重试。", InfoBarSeverity.Error));
        SyncNowButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(async () => {await TriggerSyncAsync();
        }, "WebDavSyncPanel.SyncNowButton", _ => ShowInfoBar("操作未能完成，请重试。", InfoBarSeverity.Error));
        AutoSyncSwitch.Toggled += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(async () => {
            if (_initializing) return;
            await SaveSettingsAsync(showInfo: false);
            UpdateTimerState();

        }, "WebDavSyncPanel.AutoSyncSwitch", _ => ShowInfoBar("操作未能完成，请重试。", InfoBarSeverity.Error));
    }

    public async Task InitializeAsync(
        WebDavSyncCoordinator coordinator,
        IReversibleSecretProtector secretProtector,
        SqliteGatewayConfigurationRepository repository)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _secretProtector = secretProtector ?? throw new ArgumentNullException(nameof(secretProtector));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        DetachKeyLayoutHosts();

        _initializing = true;
        try
        {
            ServerUrlBox.Text = await _repository.GetAppSettingAsync(ServerUrlSettingKey) ?? string.Empty;
            UserNameBox.Text = await _repository.GetAppSettingAsync(UserNameSettingKey) ?? string.Empty;
            SpaceIdBox.Text = await _repository.GetAppSettingAsync(SpaceIdSettingKey) ?? "default";

            var protectedPassword = await _repository.GetAppSettingAsync(ProtectedPasswordSettingKey);
            if (!string.IsNullOrWhiteSpace(protectedPassword) && WindowsDpapiSecretProtector.IsProtectedEnvelope(protectedPassword))
            {
                try { PasswordBox.Password = _secretProtector.Unprotect(protectedPassword); } catch { }
            }

            var protectedPassphrase = await _repository.GetAppSettingAsync(ProtectedPassphraseSettingKey);
            if (!string.IsNullOrWhiteSpace(protectedPassphrase) && WindowsDpapiSecretProtector.IsProtectedEnvelope(protectedPassphrase))
            {
                try { PassphraseBox.Password = _secretProtector.Unprotect(protectedPassphrase); } catch { }
            }

            var scopeJson = await _repository.GetAppSettingAsync(ScopeOptionsSettingKey);
            if (!string.IsNullOrWhiteSpace(scopeJson))
            {
                try
                {
                    var opt = JsonSerializer.Deserialize<SyncScopeOptions>(scopeJson);
                    if (opt is not null)
                    {
                        SyncConfigCheckBox.IsChecked = opt.SyncConfiguration;
                        SyncSettingsCheckBox.IsChecked = opt.SyncSettings;
                        SyncProjectsCheckBox.IsChecked = opt.SyncProjects;
                        SyncInspirationsCheckBox.IsChecked = opt.SyncInspirations;
                        SyncApiKeysCheckBox.IsChecked = opt.SyncApiKeys;
                    }
                }
                catch { }
            }

            var autoSync = string.Equals(await _repository.GetAppSettingAsync(AutoSyncEnabledSettingKey), "true", StringComparison.OrdinalIgnoreCase);
            AutoSyncSwitch.IsOn = autoSync;

            var lastSync = await _repository.GetAppSettingAsync(LastSyncTimeSettingKey+"."+SelectedMemorySpace());
            if (!string.IsNullOrWhiteSpace(lastSync) && DateTime.TryParse(lastSync, out var dt))
            {
                SyncStatusText.Text = $"上次同步：{dt.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
            }
            else
            {
                SyncStatusText.Text = "尚未同步";
            }

            UpdateTimerState();
            await RefreshConflictListAsync();
        }
        finally
        {
            _initializing = false;
        }
    }

    private void UpdateTimerState()
    {
        if (ExternalAutoSyncManaged)
        {
            _autoSyncTimer?.Stop();
            return;
        }

        if (AutoSyncSwitch.IsOn)
        {
            if (_autoSyncTimer is null)
            {
                _autoSyncTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMinutes(15)
                };
                _autoSyncTimer.Tick += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(async () => {await TriggerSyncAsync();
                }, "WebDavSyncPanel.AutoSyncTimer", _ => ShowInfoBar("操作未能完成，请重试。", InfoBarSeverity.Error));
            }
            _autoSyncTimer.Start();
        }
        else
        {
            _autoSyncTimer?.Stop();
        }
    }

    private async Task<long> SaveSettingsAsync(bool showInfo)
    {
        if (_repository is null || _secretProtector is null || _coordinator is null) return -1;

        var serverUrl = ServerUrlBox.Text.Trim();
        var userName = UserNameBox.Text;
        var password = PasswordBox.Password;
        var spaceId = string.IsNullOrWhiteSpace(SpaceIdBox.Text) ? "default" : SpaceIdBox.Text.Trim();
        var passphrase = PassphraseBox.Password;

        var values=new Dictionary<string,string>
        {
            [ServerUrlSettingKey]=serverUrl,[UserNameSettingKey]=userName,[SpaceIdSettingKey]=spaceId,
            [ProtectedPasswordSettingKey]=string.IsNullOrWhiteSpace(password)?string.Empty:_secretProtector.Protect(password),
            [ProtectedPassphraseSettingKey]=string.IsNullOrWhiteSpace(passphrase)?string.Empty:_secretProtector.Protect(passphrase),
            [ScopeOptionsSettingKey]=JsonSerializer.Serialize(GetScopeOptions()),[AutoSyncEnabledSettingKey]=AutoSyncSwitch.IsOn?"true":"false"
        };
        var savedGeneration=await _coordinator.SaveConfigurationAsync(()=>_repository.SetAppSettingsAsync(values));
        AutoSyncSettingsChanged?.Invoke(this, EventArgs.Empty);

        if (showInfo)
        {
            ShowInfoBar("同步配置已保存。", InfoBarSeverity.Success);
        }
        return savedGeneration;
    }

    private SyncScopeOptions GetScopeOptions() => new(
        SyncConfiguration: SyncConfigCheckBox.IsChecked ?? true,
        SyncSettings: SyncSettingsCheckBox.IsChecked ?? true,
        SyncProjects: SyncProjectsCheckBox.IsChecked ?? true,
        SyncInspirations: SyncInspirationsCheckBox.IsChecked ?? true,
        SyncApiKeys: SyncApiKeysCheckBox.IsChecked ?? false);

    private async Task TestConnectionAsync()
    {
        var serverUrl = ServerUrlBox.Text.Trim();
        var userName = UserNameBox.Text;
        var password = PasswordBox.Password;

        if (string.IsNullOrWhiteSpace(serverUrl) || !Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri))
        {
            ShowInfoBar("请输入有效的 WebDAV 地址（例如 https://dav.jianguoyun.com/dav/）。", InfoBarSeverity.Error);
            return;
        }

        TestConnectionButton.IsEnabled = false;
        try
        {
            using var transport = new WebDavSyncTransport(serverUrl, userName, password);
            var result = await transport.TestConnectionAsync();
            if (result.Success)
            {
                ShowInfoBar("WebDAV 连接成功。", InfoBarSeverity.Success);
            }
            else
            {
                ShowInfoBar($"无法连接 WebDAV：{result.ErrorMessage}", InfoBarSeverity.Error);
            }
        }
        catch (Exception ex)
        {
            ShowInfoBar($"测试 WebDAV 连接失败：{ex.Message}", InfoBarSeverity.Error);
        }
        finally
        {
            TestConnectionButton.IsEnabled = true;
        }
    }

    private async Task TriggerSyncAsync()
    {
        if (_coordinator is null || _repository is null || _secretProtector is null) return;

        var serverUrl = ServerUrlBox.Text.Trim();
        var userName = UserNameBox.Text;
        var password = PasswordBox.Password;
        var spaceId = string.IsNullOrWhiteSpace(SpaceIdBox.Text) ? "default" : SpaceIdBox.Text.Trim();
        var passphrase = PassphraseBox.Password;

        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(passphrase))
        {
            ShowInfoBar("请先填写 WebDAV 地址和同步加密密码。", InfoBarSeverity.Warning);
            return;
        }

        var identity=SelectedMemorySpace();long execution=-1;
        bool Current()=>execution==_coordinator.ConfigurationGeneration && identity==SelectedMemorySpace();
        SyncNowButton.IsEnabled = false;
        SyncStatusText.Text = "正在同步…";
        try
        {
            execution=await SaveSettingsAsync(showInfo:false);
            if(!Current())return;
            var scope = GetScopeOptions();

            using var transport = new WebDavSyncTransport(serverUrl, userName, password);
            var result = await _coordinator.ExecuteSyncAsync(transport, spaceId, passphrase, scope,expectedGeneration:execution);
            if(!Current())return;
            if (result.PortablePreferencesApplied) await ((App)Application.Current).ReloadPortablePreferencesAsync();
            await RefreshConflictListAsync();

            if(!Current())return;
            if (result.Succeeded)
            {
                var now = DateTime.UtcNow;
                await _repository.SetAppSettingAsync(LastSyncTimeSettingKey+"."+identity, now.ToString("O"));
                if(!Current())return;

                var summary = $"同步完成（版本 {result.CommitId?[..8]}）";
                if (result.ConflictsCount > 0)
                {
                    summary += $"，有 {result.ConflictsCount} 处冲突待处理";
                }
                if (result.ProjectMemoryNotice is {} memoryNotice) summary += " " + memoryNotice;
                SyncStatusText.Text = $"{summary}（{now.ToLocalTime():yyyy-MM-dd HH:mm:ss}）";
                ShowInfoBar(summary, result.ConflictsCount > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
            }
            else
            {
                SyncStatusText.Text = $"同步失败：{result.ErrorMessage}";
                ShowInfoBar($"同步失败：{result.ErrorMessage}", InfoBarSeverity.Error);
            }
        }
        catch (Exception ex)
        {
            if(!Current())return;
            SyncStatusText.Text = $"同步失败：{ex.Message}";
            ShowInfoBar($"同步失败：{ex.Message}", InfoBarSeverity.Error);
        }
        finally
        {
            SyncNowButton.IsEnabled = true;
        }
    }

    private int _memoryGeneration;
    private bool _memoryLoading;
    private string? _memoryBoundSpace;

    private void MemoryScopeChanged(object sender, RoutedEventArgs args)
    {
        if (_initializing || _memoryLoading || _coordinator is null || !SyncProjectMemoriesCheckBox.IsEnabled) return;
        var space = SelectedMemorySpace();
        if (space is null || space != _memoryBoundSpace) return;
        var enabled = SyncProjectMemoriesCheckBox.IsChecked == true;
        SyncProjectMemoriesCheckBox.IsEnabled = false;
        _ = UiAsyncEventGuard.RunSafeAsync(async () =>
        {
            try { await _coordinator.SetProjectMemoryScopeAsync(space, enabled); }
            finally { await RefreshMemoryUiAsync(); }
        }, "WebDavSyncPanel.MemoryScope", _ => ShowInfoBar("未能保存项目记忆同步设置。", InfoBarSeverity.Error));
    }

    private async Task RefreshMemoryUiAsync()
    {
        var generation=++_memoryGeneration;
        var space=SelectedMemorySpace();
        _memoryLoading=true;
        try
        {
            _memoryBoundSpace=null;SyncProjectMemoriesCheckBox.IsEnabled=false;SyncProjectMemoriesCheckBox.IsChecked=false;
            MemoryConflictItemsPanel.Children.Clear();
        }
        finally { _memoryLoading=false; }
        if(_coordinator is null || space is null)return;
        var enabled=await _coordinator.GetProjectMemoryScopeAsync(space);
        var choices=enabled?await _coordinator.GetProjectMemoryConflictsAsync(space):[];
        if(generation!=_memoryGeneration || SelectedMemorySpace()!=space)return;
        _memoryLoading=true;
        try
        {
            _memoryBoundSpace=space;SyncProjectMemoriesCheckBox.IsChecked=enabled;SyncProjectMemoriesCheckBox.IsEnabled=true;
            int number=0;
            foreach(var choice in choices)
            {
                var group=new StackPanel{Spacing=4};
                var text=choice.MayKeepLocal && choice.MayUseRemote?"两端都改过这条记忆。":
                    (choice.MayKeepLocal?"本机已忘记，云端有修改。":"云端已忘记，本机有修改。")+"不能用旧记录恢复这个 ID。";
                group.Children.Add(new TextBlock{Text=$"项目记忆冲突 {++number}：{text}",TextWrapping=TextWrapping.Wrap});
                var buttons=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
                void Add(string caption,bool local)
                {
                    var button=new Button{Content=caption,Padding=new Thickness(10,4,10,4)};
                    button.Click+=(_,_)=>_=UiAsyncEventGuard.RunSafeAsync(async ()=>
                    {
                        if(_coordinator is null || SelectedMemorySpace()!=space || _memoryBoundSpace!=space)return;
                        var recorded=await _coordinator.ResolveProjectMemoryConflictAsync(space,choice.Handle,local);
                        await RefreshMemoryUiAsync();
                        if(SelectedMemorySpace()==space)ShowInfoBar(recorded?"已记录选择，下次同步会先核对版本再应用。":"版本或同步状态已变化，请再次同步。",recorded?InfoBarSeverity.Informational:InfoBarSeverity.Warning);
                    },"WebDavSyncPanel.MemoryChoice",_=>ShowInfoBar("未能保存项目记忆冲突选择。",InfoBarSeverity.Error));
                    buttons.Children.Add(button);
                }
                if(choice.MayKeepLocal)Add("保留本机",true);
                if(choice.MayUseRemote)Add("使用云端",false);
                group.Children.Add(buttons);MemoryConflictItemsPanel.Children.Add(group);
            }
        }
        finally {_memoryLoading=false;}
    }

    private int _listGeneration;
    private string? SelectedMemorySpace() => WebDavSyncTransport.GetSelectedMemorySpaceKey(ServerUrlBox.Text.Trim(), UserNameBox.Text,
        string.IsNullOrWhiteSpace(SpaceIdBox.Text) ? "default" : SpaceIdBox.Text.Trim());
    private string? SelectedSpace() => WebDavSyncTransport.GetSelectedLocalSpaceKey(ServerUrlBox.Text.Trim(), UserNameBox.Text,
        string.IsNullOrWhiteSpace(SpaceIdBox.Text) ? "default" : SpaceIdBox.Text.Trim());

    private async Task RefreshConflictListAsync()
    {
        if (_coordinator is null) return;

        var generation = ++_listGeneration;
        await RefreshMemoryUiAsync();
        if(generation!=_listGeneration)return;
        var space = SelectedSpace();
        ConflictItemsPanel.Children.Clear();
        var all = await _coordinator.ListConflictsAsync();
        if (generation != _listGeneration || space != SelectedSpace()) return;
        var conflicts = all.Where(c => WebDavSyncCoordinator.MatchesSelectedSpace(c, space)).ToList();
        ConflictItemsPanel.Children.Clear();
        foreach (var conflict in conflicts.OrderByDescending(static item => item.CreatedAtUtc))
        {
            var card = new Border
            {
                Padding = new Thickness(10),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1)
            };
            if (Application.Current.Resources.TryGetValue("CardStrokeColorDefaultBrush", out var stroke) && stroke is Microsoft.UI.Xaml.Media.Brush strokeBrush)
                card.BorderBrush = strokeBrush;
            if (Application.Current.Resources.TryGetValue("CardBackgroundFillColorSecondaryBrush", out var background) && background is Microsoft.UI.Xaml.Media.Brush backgroundBrush)
                card.Background = backgroundBrush;
            ContentCard.SetIsSurface(card, true);
            var content = new StackPanel { Spacing = 6 };
            content.Children.Add(new TextBlock
            {
                Text = conflict.UnitKind == SyncUnitKind.PortablePreference ? "外观与侧栏偏好" : conflict.UnitKey,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            content.Children.Add(new TextBlock { Text = conflict.Reason, TextWrapping = TextWrapping.Wrap });
            content.Children.Add(new TextBlock
            {
                Text = $"本地：{conflict.LocalSummary ?? "未设置"}；云端：{conflict.RemoteSummary ?? "未设置"}",
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.78
            });

            if (conflict.Resolution is { } selected)
            {
                content.Children.Add(new TextBlock
                {
                    Text = $"已选择“{GetResolutionLabel(selected)}”，再次点击“立即同步”生效。",
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.78
                });
            }

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            AddResolutionButton(actions, conflict, SyncConflictResolution.KeepLocal, "保留本地");
            AddResolutionButton(actions, conflict, SyncConflictResolution.UseRemote, "采用云端");
            if (CanKeepBoth(conflict))
            {
                AddResolutionButton(actions, conflict, SyncConflictResolution.KeepBoth, "两份都保留");
            }
            content.Children.Add(actions);
            card.Child = content;
            ConflictItemsPanel.Children.Add(card);
        }

        ConflictListPanel.Visibility = conflicts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void AddResolutionButton(
        StackPanel actions,
        SyncConflictRecord conflict,
        SyncConflictResolution resolution,
        string label)
    {
        var isSelected = conflict.Resolution == resolution;
        var button = new Button
        {
            Content = isSelected ? label + " ✓" : label,
            IsEnabled = !isSelected,
            MinWidth = 0,
            Padding = new Thickness(10, 4, 10, 4)
        };
        button.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(async () => {await SetConflictResolutionAsync(conflict, resolution);
        }, "WebDavSyncPanel.ResolveConflictButton", _ => ShowInfoBar("操作未能完成，请重试。", InfoBarSeverity.Error));
        actions.Children.Add(button);
    }

    private async Task SetConflictResolutionAsync(SyncConflictRecord conflict, SyncConflictResolution resolution)
    {
        if (_coordinator is null) return;
        try
        {
            if (!WebDavSyncCoordinator.MatchesSelectedSpace(conflict, SelectedSpace())) { await RefreshConflictListAsync(); return; }
            await _coordinator.ResolveConflictAsync(conflict.ConflictId, resolution);
            await RefreshConflictListAsync();
            ShowInfoBar($"已选择“{GetResolutionLabel(resolution)}”，点击“立即同步”生效。", InfoBarSeverity.Informational);
        }
        catch (Exception exception)
        {
            ShowInfoBar($"无法保存冲突选择：{exception.Message}", InfoBarSeverity.Error);
        }
    }

    private static string GetResolutionLabel(SyncConflictResolution resolution)
        => resolution switch
        {
            SyncConflictResolution.KeepLocal => "保留本地",
            SyncConflictResolution.UseRemote => "采用云端",
            SyncConflictResolution.KeepBoth => "两份都保留",
            _ => "待处理"
        };

    private static bool CanKeepBoth(SyncConflictRecord conflict)
        => conflict.UnitKind == SyncUnitKind.Inspiration &&
           !string.Equals(conflict.LocalSummary, "(已删除)", StringComparison.Ordinal) &&
           !string.Equals(conflict.RemoteSummary, "(已删除)", StringComparison.Ordinal);

    private void ShowInfoBar(string message, InfoBarSeverity severity)
    {
        StatusToastRequested?.Invoke(message, severity);
    }
}
