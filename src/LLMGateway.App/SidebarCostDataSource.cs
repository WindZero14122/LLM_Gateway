using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Antigravity;
using LLMGateway.Core.Usage;
using LLMGateway.Core.OAuth;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;

namespace LLMGateway.App;

internal enum SidebarQuotaProviderKind
{
    Codex,
    Antigravity
}
internal sealed record SidebarQuotaProvider(
    string ProviderId,
    string? AccountId,
    string Name,
    SidebarQuotaProviderKind Kind = SidebarQuotaProviderKind.Codex,
    string? AccountScopeKey = null)
{
    internal string Key => $"{Kind}/{ProviderId}/{AccountId}/{AccountScopeKey}";
}

internal sealed record SidebarQuotaSnapshot(CodexOAuthUsageSnapshot? Codex, AntigravityQuotaSnapshot? Antigravity)
{
    internal static SidebarQuotaSnapshot FromCodex(CodexOAuthUsageSnapshot snapshot) => new(snapshot, null);
    internal static SidebarQuotaSnapshot FromAntigravity(AntigravityQuotaSnapshot snapshot) => new(null, snapshot);
}

/// <summary>Injectable so tests can isolate sidebar cost reads from SQLite, credentials, and HTTP.</summary>
internal interface ISidebarCostDataSource
{
    Task<SidebarCostSnapshot> ReadStatsAsync(DateTimeOffset now, CancellationToken cancellationToken);
    Task<IReadOnlyList<SidebarQuotaProvider>> ReadQuotaProvidersAsync(CancellationToken cancellationToken);
    Task<SidebarQuotaSnapshot?> ReadSavedQuotaAsync(SidebarQuotaProvider provider, CancellationToken cancellationToken);
    Task<SidebarQuotaSnapshot> RefreshQuotaAsync(SidebarQuotaProvider provider, CancellationToken cancellationToken);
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
    private readonly SqliteAntigravityOAuthQuotaHistoryStore _antigravityHistory;
    private readonly Func<(bool Running, int Port)> _gatewayState;
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    internal SidebarCostDataSource(IDataDirectoryProvider directories, Func<(bool Running, int Port)> gatewayState)
    {
        _usage = new(directories);
        _configuration = new(directories);
        _accounts = new(directories);
        _history = new(directories);
        _antigravityHistory = new(directories);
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
            if (provider.Kind is not (ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth)) continue;
            var account = await _accounts.FindAccountAsync(provider.Id, cancellationToken).ConfigureAwait(false);
            var expectedKind = provider.Kind == ProviderKind.CodexOAuth ? OAuthProviderKind.Codex : OAuthProviderKind.Antigravity;
            if (account is null || !account.Enabled || account.Kind != expectedKind ||
                !string.Equals(account.ProviderId, provider.Id, StringComparison.Ordinal) ||
                account.State is OAuthAccountState.LoginRequired or OAuthAccountState.Revoked or OAuthAccountState.Invalid or OAuthAccountState.Disabled)
                continue;
            var name = string.IsNullOrWhiteSpace(provider.Name)
                ? provider.Kind == ProviderKind.CodexOAuth ? "OpenAI" : "Google OAuth"
                : provider.Name;
            if (provider.Kind == ProviderKind.CodexOAuth)
            {
                result.Add(new(provider.Id, account.Id, name));
                continue;
            }

            var accountScopeKey = OAuthAccountScopeKey.FromAntigravitySubject(account.SubjectId);
            if (accountScopeKey is null) continue;
            result.Add(new(provider.Id, account.Id, name, SidebarQuotaProviderKind.Antigravity, accountScopeKey));
        }
        return result;
    }

    public async Task<SidebarQuotaSnapshot?> ReadSavedQuotaAsync(SidebarQuotaProvider provider, CancellationToken cancellationToken)
    {
        if (provider.AccountId is null) return null;
        if (provider.Kind == SidebarQuotaProviderKind.Codex)
        {
            var codex = await _history.GetLatestAsync(provider.ProviderId, provider.AccountId, cancellationToken).ConfigureAwait(false);
            return codex is null ? null : SidebarQuotaSnapshot.FromCodex(codex);
        }

        if (provider.AccountScopeKey is null) return null;
        var antigravity = await _antigravityHistory.GetLatestAsync(
            provider.ProviderId, provider.AccountId, provider.AccountScopeKey, cancellationToken).ConfigureAwait(false);
        return antigravity is null ? null : SidebarQuotaSnapshot.FromAntigravity(antigravity);
    }

    public Task<SidebarQuotaSnapshot> RefreshQuotaAsync(SidebarQuotaProvider provider, CancellationToken cancellationToken)
        => provider.Kind == SidebarQuotaProviderKind.Codex
            ? RefreshCodexQuotaAsync(provider, cancellationToken)
            : RefreshAntigravityQuotaAsync(provider, cancellationToken);

    private async Task<SidebarQuotaSnapshot> RefreshCodexQuotaAsync(SidebarQuotaProvider provider, CancellationToken cancellationToken)
    {
        if (provider.AccountId is null)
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
        return SidebarQuotaSnapshot.FromCodex(ParseQuota(body.ToArray()));
    }

    private async Task<SidebarQuotaSnapshot> RefreshAntigravityQuotaAsync(SidebarQuotaProvider provider, CancellationToken cancellationToken)
    {
        if (provider.AccountId is null || provider.AccountScopeKey is null || provider.Kind != SidebarQuotaProviderKind.Antigravity)
            throw new InvalidOperationException("A verified Antigravity OAuth account is required.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        cancellationToken = deadline.Token;
        await EnsureCurrentAntigravityScopeAsync(provider, cancellationToken).ConfigureAwait(false);
        var gateway = _gatewayState();
        if (!gateway.Running) throw new InvalidOperationException("Gateway unavailable.");

        var configuration = await _configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var protectedKey = configuration.LocalApiKeys.FirstOrDefault(static key => key.Enabled && !string.IsNullOrWhiteSpace(key.ProtectedRawKey));
        if (protectedKey is null) throw new InvalidOperationException("Local authorization unavailable.");
        cancellationToken.ThrowIfCancellationRequested();
        var localKey = new WindowsDpapiSecretProtector().Unprotect(protectedKey.ProtectedRawKey!);
        if (string.IsNullOrWhiteSpace(localKey)) throw new InvalidOperationException("Local authorization unavailable.");

        var url = GatewayHost.BuildListenUrl(gateway.Port) + "/admin/oauth/antigravity/usage?providerId=" + Uri.EscapeDataString(provider.ProviderId);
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
        await EnsureCurrentAntigravityScopeAsync(provider, cancellationToken).ConfigureAwait(false);
        return SidebarQuotaSnapshot.FromAntigravity(ParseAntigravityQuota(body.ToArray()));
    }

    private async Task EnsureCurrentAntigravityScopeAsync(SidebarQuotaProvider provider, CancellationToken cancellationToken)
    {
        var account = await _accounts.FindAccountAsync(provider.AccountId!, cancellationToken).ConfigureAwait(false);
        var currentScope = OAuthAccountScopeKey.FromAntigravitySubject(account?.SubjectId);
        if (account is null || !account.Enabled || account.Kind != OAuthProviderKind.Antigravity ||
            !string.Equals(account.ProviderId, provider.ProviderId, StringComparison.Ordinal) ||
            !string.Equals(currentScope, provider.AccountScopeKey, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The Antigravity OAuth account changed; refresh the provider list.");
        }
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

    internal static AntigravityQuotaSnapshot ParseAntigravityQuota(ReadOnlyMemory<byte> payload)
    {
        try
        {
            var snapshot = JsonSerializer.Deserialize<AntigravityQuotaSnapshot>(
                payload.Span,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (snapshot is null || snapshot.Groups is null || snapshot.Groups.Count == 0 || snapshot.FetchedAtUtc == default ||
                snapshot.Source != AntigravityQuotaSource.OAuth ||
                snapshot.IdentityStatus != AntigravityQuotaIdentityStatus.Verified)
            {
                throw new JsonException();
            }

            return snapshot;
        }
        catch (JsonException exception)
        {
            throw new JsonException("The Antigravity quota payload is invalid.", exception);
        }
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
