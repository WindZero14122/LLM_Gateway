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

internal sealed record SidebarQuotaSnapshot(CodexOAuthUsageSnapshot? Codex, AntigravityQuotaSnapshot? Antigravity, bool IsCached = false)
{
    internal DateTimeOffset? FetchedAtUtc => Codex?.FetchedAtUtc ?? Antigravity?.FetchedAtUtc;
    internal static SidebarQuotaSnapshot FromCodex(CodexOAuthUsageSnapshot snapshot) => new(snapshot, null);
    internal static SidebarQuotaSnapshot FromAntigravity(AntigravityQuotaSnapshot snapshot) => new(null, snapshot);
}

/// <summary>Injectable so tests can isolate sidebar cost reads from SQLite, credentials, and HTTP.</summary>
internal interface ISidebarCostDataSource
{
    Task<SidebarCostSnapshot> ReadStatsAsync(DateTimeOffset now, CancellationToken cancellationToken);
    Task<IReadOnlyList<SidebarQuotaProvider>> ReadQuotaProvidersAsync(CancellationToken cancellationToken);
    Task<SidebarQuotaSnapshot?> ReadSavedQuotaAsync(SidebarQuotaProvider provider, CancellationToken cancellationToken);
    TimeSpan NextRefresh(SidebarQuotaProvider provider);
    Task<SidebarQuotaSnapshot> RefreshQuotaAsync(SidebarQuotaProvider provider, CancellationToken cancellationToken, bool manual = false);
}

/// <summary>
/// Independent adapter for the same quota history and loopback usage endpoint
/// as supplier details. Upstream OAuth token material is never read by this UI.
/// </summary>
internal sealed class SidebarCostDataSource : ISidebarCostDataSource, IDisposable
{
    private readonly OAuthQuotaCoordinator _polls;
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
        _polls = new(FetchAsync, static () => DateTimeOffset.UtcNow);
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
                var scope = OAuthAccountScopeKey.FromCodexAccount(account);
                if (scope is not null) result.Add(new(provider.Id, account.Id, name, AccountScopeKey: scope));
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
        if (provider.AccountId is null || provider.AccountScopeKey is null) return null;
        await EnsureCurrentScopeAsync(provider, cancellationToken).ConfigureAwait(false);
        if (provider.Kind == SidebarQuotaProviderKind.Codex)
        {
            var codex = await _history.GetLatestAsync(provider.ProviderId, provider.AccountId, provider.AccountScopeKey, cancellationToken).ConfigureAwait(false);
            await EnsureCurrentScopeAsync(provider, cancellationToken).ConfigureAwait(false);
            return codex is null ? null : _polls.Observe(provider, SidebarQuotaSnapshot.FromCodex(codex));
        }

        var antigravity = await _antigravityHistory.GetLatestAsync(
            provider.ProviderId, provider.AccountId, provider.AccountScopeKey, cancellationToken).ConfigureAwait(false);
        await EnsureCurrentScopeAsync(provider, cancellationToken).ConfigureAwait(false);
        return antigravity is null ? null : _polls.Observe(provider, SidebarQuotaSnapshot.FromAntigravity(antigravity));
    }

    internal SidebarQuotaSnapshot Observe(SidebarQuotaProvider provider, SidebarQuotaSnapshot snapshot)
        => _polls.Observe(provider, snapshot);

    public TimeSpan NextRefresh(SidebarQuotaProvider provider) => _polls.Delay(provider);

    public async Task<SidebarQuotaSnapshot> RefreshQuotaAsync(
        SidebarQuotaProvider provider, CancellationToken cancellationToken, bool manual = false)
    {
        if (provider.AccountId is null || provider.AccountScopeKey is null)
            throw new InvalidOperationException("oauth_account_identity_missing");
        try
        {
            return await _polls.ReadAsync(provider, manual, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Check identity even on cache hits and failed requests: a refresh can revoke the account.
            if (!cancellationToken.IsCancellationRequested)
                await EnsureCurrentScopeAsync(provider, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task<SidebarQuotaSnapshot> FetchAsync(SidebarQuotaProvider provider, CancellationToken cancellationToken)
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
        await EnsureCurrentScopeAsync(provider, cancellationToken).ConfigureAwait(false);
        var gateway = _gatewayState();
        if (!gateway.Running) throw new InvalidOperationException("网关未运行");

        // This is the local gateway key, never the supplier API key or OAuth token.
        var configuration = await _configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var protectedKey = configuration.LocalApiKeys.FirstOrDefault(static key => key.Enabled && !string.IsNullOrWhiteSpace(key.ProtectedRawKey));
        if (protectedKey is null) throw new InvalidOperationException("没有可用的 Local API Key");
        cancellationToken.ThrowIfCancellationRequested();
        var localKey = new WindowsDpapiSecretProtector().Unprotect(protectedKey.ProtectedRawKey!);
        if (string.IsNullOrWhiteSpace(localKey)) throw new InvalidOperationException("没有可用的 Local API Key");
        var url = GatewayHost.BuildListenUrl(gateway.Port) + "/admin/oauth/codex/usage?providerId=" + Uri.EscapeDataString(provider.ProviderId);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localKey);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response);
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
        await EnsureCurrentScopeAsync(provider, cancellationToken).ConfigureAwait(false);
        return SidebarQuotaSnapshot.FromCodex(ParseQuota(body.ToArray()));
    }

    private async Task<SidebarQuotaSnapshot> RefreshAntigravityQuotaAsync(SidebarQuotaProvider provider, CancellationToken cancellationToken)
    {
        if (provider.AccountId is null || provider.AccountScopeKey is null || provider.Kind != SidebarQuotaProviderKind.Antigravity)
            throw new InvalidOperationException("A verified Antigravity OAuth account is required.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        cancellationToken = deadline.Token;
        await EnsureCurrentScopeAsync(provider, cancellationToken).ConfigureAwait(false);
        var gateway = _gatewayState();
        if (!gateway.Running) throw new InvalidOperationException("网关未运行");

        var configuration = await _configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var protectedKey = configuration.LocalApiKeys.FirstOrDefault(static key => key.Enabled && !string.IsNullOrWhiteSpace(key.ProtectedRawKey));
        if (protectedKey is null) throw new InvalidOperationException("没有可用的 Local API Key");
        cancellationToken.ThrowIfCancellationRequested();
        var localKey = new WindowsDpapiSecretProtector().Unprotect(protectedKey.ProtectedRawKey!);
        if (string.IsNullOrWhiteSpace(localKey)) throw new InvalidOperationException("没有可用的 Local API Key");

        var url = GatewayHost.BuildListenUrl(gateway.Port) + "/admin/oauth/antigravity/usage?providerId=" + Uri.EscapeDataString(provider.ProviderId);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localKey);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response);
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
        await EnsureCurrentScopeAsync(provider, cancellationToken).ConfigureAwait(false);
        return SidebarQuotaSnapshot.FromAntigravity(ParseAntigravityQuota(body.ToArray()));
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode && response.Headers.RetryAfter is { } retry)
        {
            var now = DateTimeOffset.UtcNow;
            if (retry.Date is { } until && until > now)
                throw new OAuthQuotaRateLimitException(until);
            if (retry.Delta is { } delay && delay > TimeSpan.Zero && delay < DateTimeOffset.MaxValue - now)
                throw new OAuthQuotaRateLimitException(now + delay);
        }
        response.EnsureSuccessStatusCode();
    }

    private async Task EnsureCurrentScopeAsync(SidebarQuotaProvider provider, CancellationToken cancellationToken)
    {
        var account = await _accounts.FindAccountAsync(provider.AccountId!, cancellationToken).ConfigureAwait(false);
        var isGoogle = provider.Kind == SidebarQuotaProviderKind.Antigravity;
        var currentScope = isGoogle ? OAuthAccountScopeKey.FromAntigravitySubject(account?.SubjectId)
            : OAuthAccountScopeKey.FromCodexAccount(account);
        if (account is null || !account.Enabled || currentScope is null ||
            account.State is OAuthAccountState.LoginRequired or OAuthAccountState.Revoked or OAuthAccountState.Invalid or OAuthAccountState.Disabled ||
            account.Kind != (isGoogle ? OAuthProviderKind.Antigravity : OAuthProviderKind.Codex) ||
            !string.Equals(account.ProviderId, provider.ProviderId, StringComparison.Ordinal) ||
            !string.Equals(currentScope, provider.AccountScopeKey, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("oauth_account_changed");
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
        if (used is null && minutes is null && reset is null) return null;
        var pace = ReadString(window, "paceStatus") switch
        {
            nameof(OAuthQuotaPaceStatus.OnTrack) => new OAuthQuotaPace(OAuthQuotaPaceStatus.OnTrack),
            nameof(OAuthQuotaPaceStatus.NearLimit) => new OAuthQuotaPace(OAuthQuotaPaceStatus.NearLimit),
            nameof(OAuthQuotaPaceStatus.LikelyExhaustedEarly) => new OAuthQuotaPace(OAuthQuotaPaceStatus.LikelyExhaustedEarly),
            _ => (OAuthQuotaPace?)null
        };
        return new(used, minutes, reset) { DisplayPace = pace };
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
