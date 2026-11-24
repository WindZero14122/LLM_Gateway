using LLMGateway.Core;
using LLMGateway.Core.OAuth;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Persistence;

/// <summary>
/// Stores non-secret Codex account quota observations for display-only
/// subscription-limit inference. Samples are retained for 90 days.
/// </summary>
public sealed class SqliteCodexOAuthQuotaHistoryStore : ICodexOAuthQuotaHistoryStore
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(90);
    private const int MaximumReadCount = 10_000;
    private const int MaximumProviderOrAccountKeyLength = 128;
    private readonly DbContextOptions<GatewayDbContext> _options;

    public SqliteCodexOAuthQuotaHistoryStore(IDataDirectoryProvider dataDirectories)
    {
        ArgumentNullException.ThrowIfNull(dataDirectories);
        var databasePath = dataDirectories.GetFilePath("gateway.db");
        _options = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite($"Data Source={databasePath}")
            .Options;
    }

    public async Task<CodexOAuthUsageSnapshot?> GetLatestAsync(
        string providerId,
        string accountId,
        CancellationToken cancellationToken = default)
    {
        ValidateKey(providerId, nameof(providerId));
        ValidateKey(accountId, nameof(accountId));

        await using var db = new GatewayDbContext(_options);
        var account = await db.OAuthAccounts
            .AsNoTracking()
            .Where(row => row.Kind == nameof(OAuthProviderKind.Codex) &&
                          row.ProviderId == providerId &&
                          row.Id == accountId)
            .Select(row => new { row.MetadataJson, row.SubjectId })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (account is null) return null;

        var accountScopeKey = OAuthAccountScopeKey.FromCodexIdentityMetadata(account.MetadataJson, account.SubjectId);
        return accountScopeKey is null
            ? null
            : await GetLatestAsync(providerId, accountId, accountScopeKey, cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordAsync(
        string providerId,
        string accountId,
        string accountScopeKey,
        CodexOAuthUsageSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(providerId, accountId, accountScopeKey);
        ArgumentNullException.ThrowIfNull(snapshot);

        await using var db = new GatewayDbContext(_options);
        db.CodexOAuthQuotaSnapshots.Add(ToRow(providerId, accountId, accountScopeKey, snapshot));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var cutoff = snapshot.FetchedAtUtc.UtcDateTime - Retention;
        await db.CodexOAuthQuotaSnapshots
            .Where(row => row.ProviderId == providerId &&
                          row.AccountId == accountId &&
                          row.AccountScopeKey == accountScopeKey &&
                          row.FetchedAtUtc < cutoff)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CodexOAuthUsageSnapshot>> GetAsync(
        string providerId,
        string accountId,
        string accountScopeKey,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(providerId, accountId, accountScopeKey);
        if (toUtc <= fromUtc)
        {
            return [];
        }

        await using var db = new GatewayDbContext(_options);
        var rows = await db.CodexOAuthQuotaSnapshots
            .AsNoTracking()
            .Where(row => row.ProviderId == providerId &&
                          row.AccountId == accountId &&
                          row.AccountScopeKey == accountScopeKey &&
                          row.FetchedAtUtc >= fromUtc.UtcDateTime &&
                          row.FetchedAtUtc <= toUtc.UtcDateTime)
            .OrderByDescending(row => row.FetchedAtUtc)
            .Take(MaximumReadCount)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return rows.OrderBy(row => row.FetchedAtUtc).Select(ToDomain).ToArray();
    }

    public async Task<CodexOAuthUsageSnapshot?> GetLatestAsync(
        string providerId,
        string accountId,
        string accountScopeKey,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(providerId, accountId, accountScopeKey);

        await using var db = new GatewayDbContext(_options);
        var row = await db.CodexOAuthQuotaSnapshots
            .AsNoTracking()
            .Where(candidate => candidate.ProviderId == providerId &&
                                candidate.AccountId == accountId &&
                                candidate.AccountScopeKey == accountScopeKey)
            .OrderByDescending(candidate => candidate.FetchedAtUtc)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : ToDomain(row);
    }

    private static CodexOAuthQuotaSnapshotRow ToRow(
        string providerId,
        string accountId,
        string accountScopeKey,
        CodexOAuthUsageSnapshot snapshot)
        => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            ProviderId = providerId.Trim(),
            AccountId = accountId.Trim(),
            AccountScopeKey = accountScopeKey,
            FetchedAtUtc = snapshot.FetchedAtUtc.UtcDateTime,
            LimitId = snapshot.LimitId,
            PlanType = snapshot.PlanType,
            PrimaryUsedPercent = snapshot.Primary?.UsedPercent,
            PrimaryWindowMinutes = snapshot.Primary?.WindowMinutes,
            PrimaryResetsAtUtc = snapshot.Primary?.ResetsAtUtc?.UtcDateTime,
            SecondaryUsedPercent = snapshot.Secondary?.UsedPercent,
            SecondaryWindowMinutes = snapshot.Secondary?.WindowMinutes,
            SecondaryResetsAtUtc = snapshot.Secondary?.ResetsAtUtc?.UtcDateTime,
            CreditsHasCredits = snapshot.Credits?.HasCredits,
            CreditsUnlimited = snapshot.Credits?.Unlimited,
            CreditsBalance = snapshot.Credits?.Balance
        };

    private static void ValidateIdentity(string providerId, string accountId, string accountScopeKey)
    {
        ValidateKey(providerId, nameof(providerId));
        ValidateKey(accountId, nameof(accountId));
        if (accountScopeKey is null || accountScopeKey.Length != 64 ||
            accountScopeKey.Any(static value => value is not (>= '0' and <= '9') and not (>= 'A' and <= 'F')))
        {
            throw new ArgumentException("Account scope key must be a 64-character uppercase SHA-256 hex value.", nameof(accountScopeKey));
        }
    }

    private static void ValidateKey(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Length > MaximumProviderOrAccountKeyLength ||
            !string.Equals(value, value.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Value must be at most {MaximumProviderOrAccountKeyLength} characters and have no surrounding whitespace.",
                parameterName);
        }
    }

    private static CodexOAuthUsageSnapshot ToDomain(CodexOAuthQuotaSnapshotRow row)
        => new(
            AsOffset(row.FetchedAtUtc),
            row.LimitId,
            row.PlanType,
            ToWindow(row.PrimaryUsedPercent, row.PrimaryWindowMinutes, row.PrimaryResetsAtUtc),
            ToWindow(row.SecondaryUsedPercent, row.SecondaryWindowMinutes, row.SecondaryResetsAtUtc),
            row.CreditsHasCredits is null && row.CreditsUnlimited is null && row.CreditsBalance is null
                ? null
                : new CodexOAuthCreditsSnapshot(
                    row.CreditsHasCredits ?? false,
                    row.CreditsUnlimited ?? false,
                    row.CreditsBalance));

    private static CodexOAuthUsageWindow? ToWindow(
        decimal? usedPercent,
        int? windowMinutes,
        DateTime? resetsAtUtc)
        => usedPercent is null && windowMinutes is null && resetsAtUtc is null
            ? null
            : new CodexOAuthUsageWindow(usedPercent, windowMinutes, AsOffset(resetsAtUtc));

    private static DateTimeOffset AsOffset(DateTime value)
        => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static DateTimeOffset? AsOffset(DateTime? value)
        => value is null ? null : AsOffset(value.Value);
}
