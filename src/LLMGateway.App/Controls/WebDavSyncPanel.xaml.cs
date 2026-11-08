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

    public const string ServerUrlSettingKey = "Sync.WebDav.ServerUrl";
    public const string UserNameSettingKey = "Sync.WebDav.UserName";
    public const string ProtectedPasswordSettingKey = "Sync.WebDav.ProtectedPassword";
    public const string SpaceIdSettingKey = "Sync.WebDav.SpaceId";
    public const string ProtectedPassphraseSettingKey = "Sync.WebDav.ProtectedPassphrase";
    public const string ScopeOptionsSettingKey = "Sync.WebDav.ScopeOptions";
    public const string AutoSyncEnabledSettingKey = "Sync.WebDav.AutoSyncEnabled";
    public const string LastSyncTimeSettingKey = "Sync.WebDav.LastSyncTimeUtc";

    public WebDavSyncPanel()
    {
        InitializeComponent();
        TestConnectionButton.Click += async (_, _) => await TestConnectionAsync();
        SaveSettingsButton.Click += async (_, _) => await SaveSettingsAsync(showInfo: true);
        SyncNowButton.Click += async (_, _) => await TriggerSyncAsync();
        AutoSyncSwitch.Toggled += async (_, _) =>
        {
            if (_initializing) return;
            await SaveSettingsAsync(showInfo: false);
            UpdateTimerState();
        };
    }

    public async Task InitializeAsync(
        WebDavSyncCoordinator coordinator,
        IReversibleSecretProtector secretProtector,
        SqliteGatewayConfigurationRepository repository)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _secretProtector = secretProtector ?? throw new ArgumentNullException(nameof(secretProtector));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));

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

            var lastSync = await _repository.GetAppSettingAsync(LastSyncTimeSettingKey);
            if (!string.IsNullOrWhiteSpace(lastSync) && DateTime.TryParse(lastSync, out var dt))
            {
                SyncStatusText.Text = $"上次同步完成时间：{dt.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
            }
            else
            {
                SyncStatusText.Text = "尚未进行同步";
            }

            UpdateTimerState();
        }
        finally
        {
            _initializing = false;
        }
    }

    private void UpdateTimerState()
    {
        if (AutoSyncSwitch.IsOn)
        {
            if (_autoSyncTimer is null)
            {
                _autoSyncTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMinutes(15)
                };
                _autoSyncTimer.Tick += async (_, _) => await TriggerSyncAsync();
            }
            _autoSyncTimer.Start();
        }
        else
        {
            _autoSyncTimer?.Stop();
        }
    }

    private async Task<bool> SaveSettingsAsync(bool showInfo)
    {
        if (_repository is null || _secretProtector is null) return false;

        var serverUrl = ServerUrlBox.Text.Trim();
        var userName = UserNameBox.Text.Trim();
        var password = PasswordBox.Password;
        var spaceId = string.IsNullOrWhiteSpace(SpaceIdBox.Text) ? "default" : SpaceIdBox.Text.Trim();
        var passphrase = PassphraseBox.Password;

        await _repository.SetAppSettingAsync(ServerUrlSettingKey, serverUrl);
        await _repository.SetAppSettingAsync(UserNameSettingKey, userName);
        await _repository.SetAppSettingAsync(SpaceIdSettingKey, spaceId);

        var protectedPassword = string.IsNullOrWhiteSpace(password) ? string.Empty : _secretProtector.Protect(password);
        await _repository.SetAppSettingAsync(ProtectedPasswordSettingKey, protectedPassword);

        var protectedPassphrase = string.IsNullOrWhiteSpace(passphrase) ? string.Empty : _secretProtector.Protect(passphrase);
        await _repository.SetAppSettingAsync(ProtectedPassphraseSettingKey, protectedPassphrase);

        var scope = GetScopeOptions();
        await _repository.SetAppSettingAsync(ScopeOptionsSettingKey, JsonSerializer.Serialize(scope));
        await _repository.SetAppSettingAsync(AutoSyncEnabledSettingKey, AutoSyncSwitch.IsOn ? "true" : "false");

        if (showInfo)
        {
            ShowInfoBar("同步配置已保存。", InfoBarSeverity.Success);
        }
        return true;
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
        var userName = UserNameBox.Text.Trim();
        var password = PasswordBox.Password;

        if (string.IsNullOrWhiteSpace(serverUrl) || !Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri))
        {
            ShowInfoBar("请输入有效的 WebDAV 服务器 URL（如 https://dav.jianguoyun.com/dav/）。", InfoBarSeverity.Error);
            return;
        }

        TestConnectionButton.IsEnabled = false;
        try
        {
            using var transport = new WebDavSyncTransport(serverUrl, userName, password);
            var result = await transport.TestConnectionAsync();
            if (result.Success)
            {
                ShowInfoBar("WebDAV 服务器连接成功，认证通过！", InfoBarSeverity.Success);
            }
            else
            {
                ShowInfoBar($"WebDAV 连接失败：{result.ErrorMessage}", InfoBarSeverity.Error);
            }
        }
        catch (Exception ex)
        {
            ShowInfoBar($"WebDAV 测试异常：{ex.Message}", InfoBarSeverity.Error);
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
        var userName = UserNameBox.Text.Trim();
        var password = PasswordBox.Password;
        var spaceId = string.IsNullOrWhiteSpace(SpaceIdBox.Text) ? "default" : SpaceIdBox.Text.Trim();
        var passphrase = PassphraseBox.Password;

        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(passphrase))
        {
            ShowInfoBar("请先配置 WebDAV 服务器 URL 与端到端加密密码。", InfoBarSeverity.Warning);
            return;
        }

        SyncNowButton.IsEnabled = false;
        SyncStatusText.Text = "正在执行同步，连接 WebDAV 并处理加密与合并...";
        try
        {
            await SaveSettingsAsync(showInfo: false);
            var scope = GetScopeOptions();

            using var transport = new WebDavSyncTransport(serverUrl, userName, password);
            var result = await _coordinator.ExecuteSyncAsync(transport, spaceId, passphrase, scope);

            if (result.Succeeded)
            {
                var now = DateTime.UtcNow;
                await _repository.SetAppSettingAsync(LastSyncTimeSettingKey, now.ToString("O"));

                var summary = $"同步成功！新版本：{result.CommitId?[..8]}";
                if (result.ConflictsCount > 0)
                {
                    summary += $"，检测到 {result.ConflictsCount} 处冲突已自动隔离处理";
                }
                SyncStatusText.Text = $"{summary} (完成时间: {now.ToLocalTime():yyyy-MM-dd HH:mm:ss})";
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
            SyncStatusText.Text = $"同步异常：{ex.Message}";
            ShowInfoBar($"同步过程发生异常：{ex.Message}", InfoBarSeverity.Error);
        }
        finally
        {
            SyncNowButton.IsEnabled = true;
        }
    }

    private void ShowInfoBar(string message, InfoBarSeverity severity)
    {
        SyncInfoBar.Message = message;
        SyncInfoBar.Severity = severity;
        SyncInfoBar.IsOpen = true;
    }
}
