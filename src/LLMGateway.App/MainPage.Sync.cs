using System.Text.Json;
using LLMGateway.Core.Sync;
using LLMGateway.App.Controls;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;
using Microsoft.UI.Xaml;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private WebDavSyncCoordinator? _syncCoordinator;
    private readonly DispatcherTimer _webDavAutoSyncTimer = new() { Interval = TimeSpan.FromMinutes(15) };
    private bool _webDavAutoSyncInitialized;
    private bool _webDavAutoSyncRunning;

    private async Task LoadWebDavSyncAsync()
    {
        if (_syncCoordinator is null)
        {
            var syncRepo = new SqliteSyncRepository(_dataDirectories);
            _syncCoordinator = new WebDavSyncCoordinator(syncRepo, _dataDirectories, _secretProtector);
        }

        WebDavSyncSettingsPanel.ExternalAutoSyncManaged = true;
        WebDavSyncSettingsPanel.AutoSyncSettingsChanged -= WebDavSyncSettingsPanel_AutoSyncSettingsChanged;
        WebDavSyncSettingsPanel.AutoSyncSettingsChanged += WebDavSyncSettingsPanel_AutoSyncSettingsChanged;
        await WebDavSyncSettingsPanel.InitializeAsync(_syncCoordinator, _secretProtector, _repository);
    }

    private async Task InitializeWebDavAutoSyncAsync()
    {
        if (_syncCoordinator is null)
        {
            var syncRepo = new SqliteSyncRepository(_dataDirectories);
            _syncCoordinator = new WebDavSyncCoordinator(syncRepo, _dataDirectories, _secretProtector);
        }

        if (!_webDavAutoSyncInitialized)
        {
            _webDavAutoSyncTimer.Tick += WebDavAutoSyncTimer_Tick;
            _webDavAutoSyncInitialized = true;
        }

        await RefreshWebDavAutoSyncScheduleAsync();
    }

    private void WebDavSyncSettingsPanel_AutoSyncSettingsChanged(object? sender, EventArgs e)
        => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await RefreshWebDavAutoSyncScheduleAsync();
    }, nameof(WebDavSyncSettingsPanel_AutoSyncSettingsChanged), ShowAsyncEventFailure);

    private async Task RefreshWebDavAutoSyncScheduleAsync()
    {
        try
        {
            var enabled = string.Equals(
                await _repository.GetAppSettingAsync(WebDavSyncPanel.AutoSyncEnabledSettingKey),
                "true",
                StringComparison.OrdinalIgnoreCase);
            if (_webDavAutoSyncInitialized && enabled)
                _webDavAutoSyncTimer.Start();
            else
                _webDavAutoSyncTimer.Stop();
        }
        catch
        {
            _webDavAutoSyncTimer.Stop();
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, null);
        }
    }

    private void WebDavAutoSyncTimer_Tick(object? sender, object e)
        => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await RunWebDavAutoSyncAsync();
    }, nameof(WebDavAutoSyncTimer_Tick), ShowAsyncEventFailure);

    private async Task RunWebDavAutoSyncAsync()
    {
        if (_webDavAutoSyncRunning || _syncCoordinator is null)
            return;

        _webDavAutoSyncRunning = true;
        try
        {
            if (!string.Equals(
                    await _repository.GetAppSettingAsync(WebDavSyncPanel.AutoSyncEnabledSettingKey),
                    "true",
                    StringComparison.OrdinalIgnoreCase))
            {
                _webDavAutoSyncTimer.Stop();
                return;
            }

            var serverUrl = await _repository.GetAppSettingAsync(WebDavSyncPanel.ServerUrlSettingKey) ?? string.Empty;
            var userName = await _repository.GetAppSettingAsync(WebDavSyncPanel.UserNameSettingKey) ?? string.Empty;
            var spaceId = await _repository.GetAppSettingAsync(WebDavSyncPanel.SpaceIdSettingKey) ?? "default";
            var protectedPassword = await _repository.GetAppSettingAsync(WebDavSyncPanel.ProtectedPasswordSettingKey);
            var protectedPassphrase = await _repository.GetAppSettingAsync(WebDavSyncPanel.ProtectedPassphraseSettingKey);
            if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(protectedPassphrase))
                return;

            var password = !string.IsNullOrWhiteSpace(protectedPassword) &&
                           WindowsDpapiSecretProtector.IsProtectedEnvelope(protectedPassword)
                ? _secretProtector.Unprotect(protectedPassword)
                : string.Empty;
            var passphrase = _secretProtector.Unprotect(protectedPassphrase);
            if (string.IsNullOrWhiteSpace(passphrase))
                return;

            var scope = new SyncScopeOptions();
            var scopeJson = await _repository.GetAppSettingAsync(WebDavSyncPanel.ScopeOptionsSettingKey);
            if (!string.IsNullOrWhiteSpace(scopeJson))
            {
                try
                {
                    scope = JsonSerializer.Deserialize<SyncScopeOptions>(scopeJson) ?? scope;
                }
                catch (JsonException)
                {
                    // The settings page also falls back to its documented default scope for invalid JSON.
                }
            }

            using var transport = new WebDavSyncTransport(serverUrl, userName, password);
            var result = await _syncCoordinator.ExecuteSyncAsync(transport, spaceId, passphrase, scope);
            if (result.Succeeded)
            {
                await _repository.SetAppSettingAsync(
                    WebDavSyncPanel.LastSyncTimeSettingKey,
                    DateTime.UtcNow.ToString("O"));
            }
            else
            {
                App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, null);
            }
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
        }
        finally
        {
            _webDavAutoSyncRunning = false;
        }
    }
}
