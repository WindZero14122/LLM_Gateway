using LLMGateway.Server;
using LLMGateway.Server.OAuth;

namespace LLMGateway.App;

internal sealed class CodexQuotaProtectionCoordinator
{
    private readonly Func<string, CancellationToken, Task<string?>> _getAppSettingAsync;
    private readonly Func<IReadOnlyDictionary<string, string>, CancellationToken, Task> _setAppSettingsAsync;
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal CodexQuotaProtectionCoordinator(
        Func<string, CancellationToken, Task<string?>> getAppSettingAsync,
        Func<IReadOnlyDictionary<string, string>, CancellationToken, Task> setAppSettingsAsync)
    {
        ArgumentNullException.ThrowIfNull(getAppSettingAsync);
        ArgumentNullException.ThrowIfNull(setAppSettingsAsync);

        _getAppSettingAsync = getAppSettingAsync;
        _setAppSettingsAsync = setAppSettingsAsync;
    }

    internal async Task<bool> LoadEnabledAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var value = await _getAppSettingAsync(
                GatewayRuntimeConfiguration.QuotaProtectionSettingKey,
                cancellationToken).ConfigureAwait(false);
            return !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Begin the write transaction before looking up the setting, including on first save.
            await _setAppSettingsAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [GatewayRuntimeConfiguration.QuotaProtectionSettingKey] = enabled ? "true" : "false"
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task SaveAllAsync(
        bool enabled,
        decimal fiveHourThreshold,
        decimal weeklyThreshold,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [GatewayRuntimeConfiguration.QuotaProtectionSettingKey] = enabled ? "true" : "false",
                [GatewayRuntimeConfiguration.QuotaProtectionFiveHourThresholdSettingKey] =
                    CodexQuotaProtectionSettings.FormatThreshold(fiveHourThreshold),
                [GatewayRuntimeConfiguration.QuotaProtectionWeeklyThresholdSettingKey] =
                    CodexQuotaProtectionSettings.FormatThreshold(weeklyThreshold)
            };

            await _setAppSettingsAsync(settings, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}
