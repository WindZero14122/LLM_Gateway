using LLMGateway.Core;
using LLMGateway.Core.OAuth;

namespace LLMGateway.Server.OAuth;

internal sealed class CodexQuotaResetMonitor(
    GatewayRuntimeConfiguration configuration,
    IOAuthCredentialRepository credentials,
    ICodexOAuthQuotaHistoryStore history,
    ILogger<CodexQuotaResetMonitor> logger,
    Action<int> notify) : BackgroundService
{
    private readonly CodexQuotaResetSchedule _schedule = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                var observations = new Dictionary<CodexQuotaResetAccount, CodexOAuthUsageSnapshot>();
                var config = configuration.CurrentSnapshot;
                foreach (var provider in config.Providers.Values)
                {
                    if (!provider.Enabled || provider.Kind != ProviderKind.CodexOAuth) continue;

                    // Codex providers use the provider ID as their local OAuth account ID.
                    var account = await credentials.FindAccountAsync(provider.Id, stoppingToken);
                    if (account is null || GetScope(provider.Id, account) is not { } scope) continue;
                    var snapshot = await history.GetLatestAsync(provider.Id, account.Id, scope, stoppingToken);
                    if (snapshot is null) continue;

                    var current = await credentials.FindAccountAsync(account.Id, stoppingToken);
                    if (GetScope(provider.Id, current) == scope)
                        observations.Add(new(provider.Id, account.Id, scope), snapshot);
                }

                stoppingToken.ThrowIfCancellationRequested();
                if (!ReferenceEquals(config.Providers, configuration.CurrentSnapshot.Providers)) continue;
                var due = _schedule.Observe(DateTimeOffset.UtcNow, observations);
                if (due > 0) notify(due);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                logger.LogWarning("Codex quota reset reminder check failed ({ErrorType}).", error.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal static string? GetScope(string providerId, OAuthAccount? account) =>
        account is { Enabled: true, Kind: OAuthProviderKind.Codex } &&
        string.Equals(account.ProviderId, providerId, StringComparison.OrdinalIgnoreCase) &&
        account.State is not (OAuthAccountState.LoginRequired or OAuthAccountState.Revoked or
            OAuthAccountState.Invalid or OAuthAccountState.Disabled)
            ? OAuthAccountScopeKey.FromCodexAccount(account)
            : null;
}

internal readonly record struct CodexQuotaResetAccount(string ProviderId, string AccountId, string Scope);

internal sealed class CodexQuotaResetSchedule
{
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(5);
    private DateTimeOffset? _lastCheck;
    private IReadOnlyDictionary<CodexQuotaResetAccount, CodexOAuthUsageSnapshot> _previous =
        new Dictionary<CodexQuotaResetAccount, CodexOAuthUsageSnapshot>();

    internal int Observe(DateTimeOffset now, IReadOnlyDictionary<CodexQuotaResetAccount, CodexOAuthUsageSnapshot> current)
    {
        if (now <= _lastCheck) return 0;

        var due = 0;
        if (_lastCheck is { } lastCheck)
        {
            foreach (var (key, latest) in current)
            {
                _previous.TryGetValue(key, out var previous);
                if (latest.FetchedAtUtc > now || (previous is null && latest.FetchedAtUtc < lastCheck)) continue;
                if (IsDue(latest.Primary, previous?.Primary)) due++;
                if (IsDue(latest.Secondary, previous?.Secondary)) due++;

                bool IsDue(CodexOAuthUsageWindow? currentWindow, CodexOAuthUsageWindow? oldWindow)
                {
                    // A refresh after the boundary may already show the next cycle.
                    // A refresh before it can correct (or invalidate) the old deadline.
                    var reset = ValidReset(currentWindow, latest.FetchedAtUtc);
                    if (previous is not null && latest.FetchedAtUtc > previous.FetchedAtUtc &&
                        ValidReset(oldWindow, previous.FetchedAtUtc) is { } oldReset &&
                        oldReset > lastCheck && oldReset <= latest.FetchedAtUtc)
                        reset = oldReset;

                    return reset is { } at && at > lastCheck && at <= now && now - at <= Grace;
                }
            }
        }

        _lastCheck = now;
        _previous = current;
        return due;
    }

    private static DateTimeOffset? ValidReset(CodexOAuthUsageWindow? window, DateTimeOffset fetchedAt) =>
        window?.ResetsAtUtc is { } reset && reset > fetchedAt ? reset : null;
}
