using LLMGateway.Server.Logging;

namespace LLMGateway.App;

public partial class App
{
    private Task<bool>? _quotaResetNotificationInitialization;

    internal Task<bool> EnsureQuotaResetNotificationSettingLoadedAsync()
    {
        if (_quotaResetNotificationInitialization is null ||
            (_quotaResetNotificationInitialization.IsCompletedSuccessfully && !_quotaResetNotificationInitialization.Result))
            _quotaResetNotificationInitialization = LoadQuotaResetNotificationSettingAsync();
        return _quotaResetNotificationInitialization;
    }

    private async Task<bool> LoadQuotaResetNotificationSettingAsync()
    {
        try
        {
            await _configurationRepository.InitializeAsync();
            var value = await _configurationRepository.GetAppSettingAsync(Program.QuotaResetNotificationSettingKey);
            Program.QuotaResetNotificationsEnabled = Program.ParseQuotaResetNotificationSetting(value);
            return true;
        }
        catch (Exception exception)
        {
            WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, exception, "QuotaResetNotificationSettings");
            return false;
        }
    }
}
