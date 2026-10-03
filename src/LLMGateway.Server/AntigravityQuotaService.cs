using System.Globalization;
using LLMGateway.Core.Antigravity;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers.Antigravity;

namespace LLMGateway.Server;

/// <summary>
/// Reads the opt-in official CLI usage report. The service never reads OAuth
/// credentials, never calls an internal Google endpoint, and never falls back
/// to the Codex quota path.
/// </summary>
public sealed class AntigravityQuotaService(
    IStoredGatewayConfigurationRepository configuration,
    AntigravityCliQuotaClient client)
{
    private readonly IStoredGatewayConfigurationRepository _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    private readonly AntigravityCliQuotaClient _client = client ?? throw new ArgumentNullException(nameof(client));
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<AntigravityQuotaSnapshot> ReadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var enabledValue = await _configuration.GetAppSettingAsync(AntigravityQuotaSettingKeys.Enabled, cancellationToken).ConfigureAwait(false);
            if (!bool.TryParse(enabledValue, out var enabled) || !enabled)
            {
                throw new AntigravityCliQuotaException("antigravity_cli_disabled", "Antigravity CLI quota polling is not enabled.");
            }

            var configuredPath = await _configuration.GetAppSettingAsync(AntigravityQuotaSettingKeys.CliPath, cancellationToken).ConfigureAwait(false);
            return await _client.ReadAsync(configuredPath?.Trim() ?? string.Empty, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}
