using LLMGateway.Core;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Persistence;

/// <summary>
/// Stores non-secret Codex account quota observations for display-only
/// subscription-limit inference. Samples are retained for 90 days.
/// </summary>
public sealed class SqliteCodexOAuthQuotaHistoryStore : ICodexOAuthQuotaHistoryStore
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(90);
    private readonly DbContextOptions<GatewayDbContext> _options;

    public SqliteCodexOAuthQuotaHistoryStore(IDataDirectoryProvider dataDirectories)
    {
        ArgumentNullException.ThrowIfNull(dataDirectories);
        var databasePath = dataDirectories.GetFilePath("gateway.db");
        _options = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite($"Data Source={databasePath}")
            .Options;
    }

    public async Task RecordAsync(
        string providerId,
        string accountId,
        CodexOAuthUsageSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(snapshot);

        await using var db = new GatewayDbContext(_options);
        db.CodexOAuthQuotaSnapshots.Add(ToRow(providerId, accountId, snapshot));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var cutoff = snapshot.FetchedAtUtc.UtcDateTime - Retention;
        await db.CodexOAuthQuotaSnapshots
            .Where(row => row.ProviderId == providerId && row.AccountId == accountId && row.FetchedAtUtc < cutoff)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CodexOAuthUsageSnapshot>> GetAsync(
        string providerId,
        string accountId,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        if (toUtc <= fromUtc)
        {
            return [];
        }

        await using var db = new GatewayDbContext(_options);
        var rows = await db.CodexOAuthQuotaSnapshots
            .AsNoTracking()
            .Where(row => row.ProviderId == providerId &&
                          row.AccountId == accountId &&
                          row.FetchedAtUtc >= fromUtc.UtcDateTime &&
                          row.FetchedAtUtc <= toUtc.UtcDateTime)
            .OrderBy(row => row.FetchedAtUtc)
            .Take(10_000)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(ToDomain).ToArray();
    }

    public async Task<CodexOAuthUsageSnapshot?> GetLatestAsync(
        string providerId,
        string accountId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);

        await using var db = new GatewayDbContext(_options);
        var row = await db.CodexOAuthQuotaSnapshots
            .AsNoTracking()
            .Where(candidate => candidate.ProviderId == providerId && candidate.AccountId == accountId)
            .OrderByDescending(candidate => candidate.FetchedAtUtc)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : ToDomain(row);
    }

    private static CodexOAuthQuotaSnapshotRow ToRow(
        string providerId,
        string accountId,
        CodexOAuthUsageSnapshot snapshot)
        => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            ProviderId = providerId.Trim(),
            AccountId = accountId.Trim(),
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
