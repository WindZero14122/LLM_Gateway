using LLMGateway.Server;
using LLMGateway.Server.OAuth;

namespace LLMGateway.App;

internal readonly record struct CodexQuotaProtectionState(
    bool ManualEnabled,
    bool SmartEnabled)
{
    internal static CodexQuotaProtectionState Default => new(ManualEnabled: true, SmartEnabled: true);
    internal bool IsEffectivelyEnabled => ManualEnabled || SmartEnabled;
}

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
            return await LoadBooleanSettingUnsafeAsync(
                GatewayRuntimeConfiguration.QuotaProtectionSettingKey,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<bool> LoadSmartEnabledAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await LoadBooleanSettingUnsafeAsync(
                GatewayRuntimeConfiguration.QuotaProtectionSmartEnabledSettingKey,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<CodexQuotaProtectionState> LoadStateAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var manualEnabled = await LoadBooleanSettingUnsafeAsync(
                GatewayRuntimeConfiguration.QuotaProtectionSettingKey,
                cancellationToken).ConfigureAwait(false);
            var smartEnabled = await LoadBooleanSettingUnsafeAsync(
                GatewayRuntimeConfiguration.QuotaProtectionSmartEnabledSettingKey,
                cancellationToken).ConfigureAwait(false);
            return new(manualEnabled, smartEnabled);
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

    internal async Task SetManualOverrideAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _setAppSettingsAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [GatewayRuntimeConfiguration.QuotaProtectionSettingKey] = enabled ? "true" : "false",
                [GatewayRuntimeConfiguration.QuotaProtectionSmartEnabledSettingKey] = "false"
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal Task SaveAllAsync(
        bool enabled,
        decimal fiveHourThreshold,
        decimal weeklyThreshold,
        CancellationToken cancellationToken = default)
        => SaveAllAsync(enabled, smartEnabled: true, fiveHourThreshold, weeklyThreshold, cancellationToken);

    internal async Task SaveAllAsync(
        bool enabled,
        bool smartEnabled,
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
                [GatewayRuntimeConfiguration.QuotaProtectionSmartEnabledSettingKey] = smartEnabled ? "true" : "false",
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

    private async Task<bool> LoadBooleanSettingUnsafeAsync(string key, CancellationToken cancellationToken)
    {
        var value = await _getAppSettingAsync(key, cancellationToken).ConfigureAwait(false);
        return !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
    }
}
