using System.Text.Json;
using LLMGateway.App.Controls;
using LLMGateway.Core.Sync;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;
using Microsoft.UI.Xaml;

namespace LLMGateway.App;

internal sealed class WebDavAutoSyncController
{
    private readonly SqliteGatewayConfigurationRepository _repository;
    private readonly IReversibleSecretProtector _secretProtector;
    private readonly DispatcherTimer _webDavAutoSyncTimer = new() { Interval = TimeSpan.FromMinutes(15) };
    private bool _stopping;
    private Task _running = Task.CompletedTask;
    private readonly CancellationTokenSource _shutdown = new();

    internal WebDavAutoSyncController(SqliteGatewayConfigurationRepository repository, IDataDirectoryProvider directories)
    {
        _repository = repository;
        _secretProtector = new WindowsDpapiSecretProtector();
        Coordinator = new WebDavSyncCoordinator(new SqliteSyncRepository(directories), directories, _secretProtector);
        _webDavAutoSyncTimer.Tick += OnTick;
    }

    internal WebDavSyncCoordinator Coordinator { get; }

    internal async Task RefreshScheduleAsync()
    {
        try
        {
            var enabled = string.Equals(
                await _repository.GetAppSettingAsync(WebDavSyncPanel.AutoSyncEnabledSettingKey),
                "true",
                StringComparison.OrdinalIgnoreCase);
            if (!_stopping && enabled)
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

    private void OnTick(object? sender, object e)
    {
        if (!_stopping && _running.IsCompleted)
            _running = RunWebDavAutoSyncAsync();
    }

    internal async Task StopAsync()
    {
        if (_stopping)
        {
            await _running;
            return;
        }
        _stopping = true;
        _webDavAutoSyncTimer.Stop();
        _shutdown.Cancel();
        await _running;
        _shutdown.Dispose();
    }

    private async Task RunWebDavAutoSyncAsync()
    {
        try
        {
            var generation=Coordinator.ConfigurationGeneration;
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
            var result = await Coordinator.ExecuteSyncAsync(transport, spaceId, passphrase, scope, _shutdown.Token,generation);
            if(generation!=Coordinator.ConfigurationGeneration)return;
            if (result.PortablePreferencesApplied) await ((App)Application.Current).ReloadPortablePreferencesAsync();
            if (result.Succeeded)
            {
                await _repository.SetAppSettingAsync(
                    WebDavSyncPanel.LastSyncTimeSettingKey+"."+WebDavSyncTransport.GetSelectedMemorySpaceKey(serverUrl,userName,spaceId),
                    DateTime.UtcNow.ToString("O"));
            }
            else
            {
                App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, null);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
        }
    }
}
