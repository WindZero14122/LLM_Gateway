using LLMGateway.Core.AgentProgress;
using LLMGateway.Server.AgentProgress;
using LLMGateway.Server.Logging;

namespace LLMGateway.App;

public partial class App
{
    private AgentProgressDesktopLifetime? _agentProgressLifetime;
    private Task? _agentProgressInitialization;
    internal AgentProgressOAuthCatalog AgentProgressOAuthCatalog { get; } = new();

    internal async Task<bool> GetAgentProgressEnabledAsync()
    {
        if (_agentProgressInitialization is { } initialization) await initialization;
        return _agentProgressLifetime?.Board.Snapshot().Enabled == true;
    }

    internal AgentProgressBoard AgentProgressBoard =>
        _agentProgressLifetime?.Board ?? throw new InvalidOperationException("The activity board is not initialized.");

    private void PrepareAgentProgress()
    {
        _agentProgressLifetime = new(async () =>
        {
            await _configurationRepository.InitializeAsync().ConfigureAwait(false);
            return await _configurationRepository.GetAppSettingAsync(AgentProgressDesktopLifetime.SettingKey)
                .ConfigureAwait(false);
        },
        value => _configurationRepository.SetAppSettingAsync(AgentProgressDesktopLifetime.SettingKey, value),
        AgentProgressLocalBroker.Start);
    }

    private async Task InitializeAgentProgressAsync()
    {
        if (_agentProgressLifetime is not { } progress) return;
        try { await progress.InitializeAsync(); }
        catch (Exception)
        {
            // Broker diagnostics are intentionally generic, with no task labels or IPC names.
            WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, null, "AgentProgressStart");
        }
    }

    internal async Task<bool> SetAgentProgressEnabledAsync(bool enabled)
    {
        if (_agentProgressLifetime is not { } progress || _isExiting) return false;
        try { return await progress.SetEnabledAsync(enabled); }
        catch (Exception)
        {
            WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, null, "AgentProgressSetting");
            throw new InvalidOperationException("无法保存本地工作进度设置。");
        }
    }

    private async Task StopAgentProgressAsync()
    {
        if (_agentProgressLifetime is not { } progress) return;
        try { await progress.ShutdownAsync(); }
        catch (Exception)
        {
            WriteDiagnosticLog(GatewayLogEvent.BackendShutdownFailure, null, "AgentProgressStop");
        }
    }
}
