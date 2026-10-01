using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;

namespace LLMGateway.App;

internal sealed record SidebarQuotaProvider(string ProviderId, string? AccountId, string Name, bool IsAntigravity)
{
    internal string Key => ProviderId + "/" + AccountId;
}

/// <summary>Injectable so visual fixtures never need SQLite, user data, credentials, or HTTP.</summary>
internal interface ISidebarCostDataSource
{
    Task<SidebarCostSnapshot> ReadStatsAsync(DateTimeOffset now, CancellationToken cancellationToken);
    Task<IReadOnlyList<SidebarQuotaProvider>> ReadQuotaProvidersAsync(CancellationToken cancellationToken);
    Task<CodexOAuthUsageSnapshot?> ReadSavedQuotaAsync(SidebarQuotaProvider provider, CancellationToken cancellationToken);
    Task<CodexOAuthUsageSnapshot> RefreshQuotaAsync(SidebarQuotaProvider provider, CancellationToken cancellationToken);
}

/// <summary>
/// Independent adapter for the same quota history and loopback usage endpoint
/// as supplier details. Upstream OAuth token material is never read by this UI.
/// </summary>
internal sealed class SidebarCostDataSource : ISidebarCostDataSource, IDisposable
{
    private readonly SqliteUsageLedger _usage;
    private readonly SqliteGatewayConfigurationRepository _configuration;
    private readonly SqliteOAuthCredentialRepository _accounts;
    private readonly SqliteCodexOAuthQuotaHistoryStore _history;
    private readonly Func<(bool Running, int Port)> _gatewayState;
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    internal SidebarCostDataSource(IDataDirectoryProvider directories, Func<(bool Running, int Port)> gatewayState)
    {
        _usage = new(directories);
        _configuration = new(directories);
        _accounts = new(directories);
        _history = new(directories);
        _gatewayState = gatewayState;
    }

    public Task<SidebarCostSnapshot> ReadStatsAsync(DateTimeOffset now, CancellationToken cancellationToken)
        => _usage.GetSidebarCostSnapshotAsync(now, cancellationToken);

    public async Task<IReadOnlyList<SidebarQuotaProvider>> ReadQuotaProvidersAsync(CancellationToken cancellationToken)
    {
        var configuration = await _configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<SidebarQuotaProvider>();
        foreach (var provider in configuration.Providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (provider.Kind == ProviderKind.AntigravityOAuth)
            {
                result.Add(new(provider.Id, null, string.IsNullOrWhiteSpace(provider.Name) ? "Antigravity" : provider.Name, true));
                continue;
            }
            if (provider.Kind != ProviderKind.CodexOAuth) continue;
            // Read only account metadata; credentials are resolved by the server endpoint.
            var account = await _accounts.FindAccountAsync(provider.Id, cancellationToken).ConfigureAwait(false);
            if (account is null || !account.Enabled || account.Kind != OAuthProviderKind.Codex ||
                !string.Equals(account.ProviderId, provider.Id, StringComparison.Ordinal) ||
                account.State is OAuthAccountState.LoginRequired or OAuthAccountState.Revoked or OAuthAccountState.Invalid or OAuthAccountState.Disabled)
                continue;
            result.Add(new(provider.Id, account.Id, string.IsNullOrWhiteSpace(provider.Name) ? "OpenAI" : provider.Name, false));
        }
        if (!result.Any(static provider => provider.IsAntigravity))
            result.Add(new("sidebar-antigravity-placeholder", null, "Antigravity", true));
        return result;
    }

    public Task<CodexOAuthUsageSnapshot?> ReadSavedQuotaAsync(SidebarQuotaProvider provider, CancellationToken cancellationToken)
        => provider.IsAntigravity || provider.AccountId is null
            ? Task.FromResult<CodexOAuthUsageSnapshot?>(null)
            : _history.GetLatestAsync(provider.ProviderId, provider.AccountId, cancellationToken);

    public async Task<CodexOAuthUsageSnapshot> RefreshQuotaAsync(SidebarQuotaProvider provider, CancellationToken cancellationToken)
    {
        if (provider.IsAntigravity || provider.AccountId is null)
            throw new InvalidOperationException("No supported quota endpoint for this provider.");
        // ResponseHeadersRead does not extend HttpClient.Timeout to the body.
        // Bound the entire operation, including configuration and streamed JSON.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        cancellationToken = deadline.Token;
        var gateway = _gatewayState();
        if (!gateway.Running) throw new InvalidOperationException("Gateway unavailable.");

        // This is the local gateway key, never the supplier API key or OAuth token.
        var configuration = await _configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var protectedKey = configuration.LocalApiKeys.FirstOrDefault(static key => key.Enabled && !string.IsNullOrWhiteSpace(key.ProtectedRawKey));
        if (protectedKey is null) throw new InvalidOperationException("Local authorization unavailable.");
        cancellationToken.ThrowIfCancellationRequested();
        var localKey = new WindowsDpapiSecretProtector().Unprotect(protectedKey.ProtectedRawKey!);
        if (string.IsNullOrWhiteSpace(localKey)) throw new InvalidOperationException("Local authorization unavailable.");
        var url = GatewayHost.BuildListenUrl(gateway.Port) + "/admin/oauth/codex/usage?providerId=" + Uri.EscapeDataString(provider.ProviderId);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localKey);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        const int maximumBytes = 256 * 1024;
        if (response.Content.Headers.ContentLength > maximumBytes) throw new JsonException();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var body = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (body.Length + read > maximumBytes) throw new JsonException();
            body.Write(buffer, 0, read);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return ParseQuota(body.ToArray());
    }

    internal static CodexOAuthUsageSnapshot ParseQuota(ReadOnlyMemory<byte> payload)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || ReadDate(root, "fetchedAtUtc") is not { } fetched)
            throw new JsonException();
        var primary = ReadWindow(root, "primary");
        var secondary = ReadWindow(root, "secondary");
        var plan = ReadString(root, "planType");
        var limit = ReadString(root, "limitId");
        CodexOAuthCreditsSnapshot? credits = null;
        if (root.TryGetProperty("credits", out var credit) && credit.ValueKind == JsonValueKind.Object)
            credits = new(ReadBoolean(credit, "hasCredits"), ReadBoolean(credit, "unlimited"), ReadString(credit, "balance"));
        if (primary is null && secondary is null && credits is null && plan is null && limit is null) throw new JsonException();
        return new(fetched, limit, plan, primary, secondary, credits);
    }

    private static CodexOAuthUsageWindow? ReadWindow(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var window) || window.ValueKind != JsonValueKind.Object) return null;
        var used = ReadDecimal(window, "usedPercent");
        if (used is null && ReadDecimal(window, "remainingPercent") is { } remaining) used = 100m - remaining;
        int? minutes = window.TryGetProperty("windowMinutes", out var duration) && duration.ValueKind == JsonValueKind.Number && duration.TryGetInt32(out var value)
            ? value : null;
        var reset = ReadDate(window, "resetsAtUtc");
        return used is null && minutes is null && reset is null ? null : new(used, minutes, reset);
    }

    private static decimal? ReadDecimal(JsonElement root, string name)
        => root.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number && field.TryGetDecimal(out var value) ? value : null;
    private static string? ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
    private static DateTimeOffset? ReadDate(JsonElement root, string name)
        => DateTimeOffset.TryParse(ReadString(root, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null;
    private static bool ReadBoolean(JsonElement root, string name)
        => root.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.True;

    public void Dispose() => _http.Dispose();
}
