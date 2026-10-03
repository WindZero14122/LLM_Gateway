using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Antigravity;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Persistence;

/// <summary>Stores sanitized Antigravity OAuth quota observations for display-only inference.</summary>
public sealed class SqliteAntigravityOAuthQuotaHistoryStore : IAntigravityOAuthQuotaHistoryStore
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(90);
    private const int MaximumReadCount = 10_000;
    private const int MaximumSnapshotUtf8Bytes = 256 * 1024;
    private const int MaximumProviderOrAccountKeyLength = 128;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly DbContextOptions<GatewayDbContext> _options;

    public SqliteAntigravityOAuthQuotaHistoryStore(IDataDirectoryProvider dataDirectories)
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
        string accountScopeKey,
        AntigravityQuotaSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(providerId, accountId, accountScopeKey);
        ArgumentNullException.ThrowIfNull(snapshot);

        var serializedSnapshot = SerializeSanitizedSnapshot(snapshot);
        await using var db = new GatewayDbContext(_options);
        db.AntigravityOAuthQuotaSnapshots.Add(new AntigravityOAuthQuotaSnapshotRow
        {
            Id = Guid.NewGuid().ToString("N"),
            ProviderId = providerId,
            AccountId = accountId,
            AccountScopeKey = accountScopeKey,
            FetchedAtUtc = snapshot.FetchedAtUtc.UtcDateTime,
            SnapshotJson = serializedSnapshot
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var cutoff = DateTime.UtcNow - Retention;
        await db.AntigravityOAuthQuotaSnapshots
            .Where(row => row.ProviderId == providerId &&
                          row.AccountId == accountId &&
                          row.AccountScopeKey == accountScopeKey &&
                          row.FetchedAtUtc < cutoff)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AntigravityQuotaSnapshot>> GetAsync(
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
        var rows = await db.AntigravityOAuthQuotaSnapshots
            .AsNoTracking()
            .Where(row => row.ProviderId == providerId &&
                          row.AccountId == accountId &&
                          row.AccountScopeKey == accountScopeKey &&
                          row.FetchedAtUtc >= fromUtc.UtcDateTime &&
                          row.FetchedAtUtc <= toUtc.UtcDateTime)
            .OrderBy(row => row.FetchedAtUtc)
            .Take(MaximumReadCount)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(DeserializeSnapshot).ToArray();
    }

    public async Task<AntigravityQuotaSnapshot?> GetLatestAsync(
        string providerId,
        string accountId,
        string accountScopeKey,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(providerId, accountId, accountScopeKey);

        await using var db = new GatewayDbContext(_options);
        var row = await db.AntigravityOAuthQuotaSnapshots
            .AsNoTracking()
            .Where(candidate => candidate.ProviderId == providerId &&
                                candidate.AccountId == accountId &&
                                candidate.AccountScopeKey == accountScopeKey)
            .OrderByDescending(candidate => candidate.FetchedAtUtc)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : DeserializeSnapshot(row);
    }

    private static void ValidateIdentity(string providerId, string accountId, string accountScopeKey)
    {
        ValidateKey(providerId, nameof(providerId), MaximumProviderOrAccountKeyLength);
        ValidateKey(accountId, nameof(accountId), MaximumProviderOrAccountKeyLength);
        if (accountScopeKey is null || accountScopeKey.Length != 64 ||
            accountScopeKey.Any(static value => value is not (>= '0' and <= '9') and not (>= 'A' and <= 'F')))
        {
            throw new ArgumentException("Account scope key must be a 64-character uppercase SHA-256 hex value.", nameof(accountScopeKey));
        }
    }

    private static void ValidateKey(string value, string parameterName, int maximumLength)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Length > maximumLength || !string.Equals(value, value.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException($"Value must be at most {maximumLength} characters and have no surrounding whitespace.", parameterName);
        }
    }

    private static string SerializeSanitizedSnapshot(AntigravityQuotaSnapshot snapshot)
    {
        // Serialize only the quota contract, which has display/plan/group fields and no OAuth credential fields.
        var sanitized = snapshot with { FetchedAtUtc = snapshot.FetchedAtUtc.ToUniversalTime() };
        var json = JsonSerializer.Serialize(sanitized, JsonOptions);
        if (Encoding.UTF8.GetByteCount(json) > MaximumSnapshotUtf8Bytes)
        {
            throw new ArgumentException("Quota snapshot exceeds the maximum persisted size.", nameof(snapshot));
        }

        return json;
    }

    private static AntigravityQuotaSnapshot DeserializeSnapshot(AntigravityOAuthQuotaSnapshotRow row)
        => JsonSerializer.Deserialize<AntigravityQuotaSnapshot>(row.SnapshotJson, JsonOptions)
           ?? throw new InvalidDataException("Stored Antigravity quota snapshot is empty.");
}
