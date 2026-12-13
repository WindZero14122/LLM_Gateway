using LLMGateway.Core;
using LLMGateway.Core.Diagnostics;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Persistence;

/// <summary>SQLite repository for OAuth accounts and separately protected token material.</summary>
public sealed class SqliteOAuthCredentialRepository : IOAuthCredentialRepository, ICodexOAuthAccountLookup
{
    private readonly DbContextOptions<GatewayDbContext> _options;

    public SqliteOAuthCredentialRepository(IDataDirectoryProvider dataDirectories)
    {
        ArgumentNullException.ThrowIfNull(dataDirectories);
        var databasePath = dataDirectories.GetFilePath("gateway.db");
        _options = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite($"Data Source={databasePath}")
            .Options;
    }

    public async Task<OAuthAccount?> FindAccountAsync(string accountId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.OAuthAccounts.AsNoTracking().SingleOrDefaultAsync(row => row.Id == accountId, cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToDomain(row);
    }

    public async Task<OAuthCredential?> GetCredentialAsync(string accountId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.OAuthCredentials.AsNoTracking().SingleOrDefaultAsync(row => row.AccountId == accountId, cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToDomain(row);
    }

    public async Task<IReadOnlyList<OAuthAccount>> ListProviderKeyedCodexAccountsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new GatewayDbContext(_options);
        var rows = await db.OAuthAccounts.AsNoTracking()
            .Where(row => row.Kind == nameof(OAuthProviderKind.Codex) && row.Id == row.ProviderId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(ToDomain).ToArray();
    }

    public async Task<IReadOnlyList<OAuthAccount>> ListCodexCatalogAccountsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new GatewayDbContext(_options);
        var rows = await db.OAuthAccounts.AsNoTracking()
            .Where(row => row.Kind == nameof(OAuthProviderKind.Codex))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToDomain).ToArray();
    }

    public async Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(credential);
        if (account.State == OAuthAccountState.Refreshing)
        {
            throw new ArgumentException("A persisted OAuth account cannot be saved in the transient Refreshing state.", nameof(account));
        }
        if (!string.Equals(account.Id, credential.AccountId, StringComparison.Ordinal))
        {
            throw new ArgumentException("The account and credential IDs must match.", nameof(credential));
        }

        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var accountRow = await db.OAuthAccounts.FindAsync([account.Id], cancellationToken).ConfigureAwait(false)
            ?? new OAuthAccountRow { Id = account.Id, CreatedAtUtc = DateTime.UtcNow };
        Apply(accountRow, account);
        if (db.Entry(accountRow).State == EntityState.Detached)
        {
            db.OAuthAccounts.Add(accountRow);
        }

        var credentialRow = await db.OAuthCredentials.FindAsync([credential.AccountId], cancellationToken).ConfigureAwait(false)
            ?? new OAuthCredentialRow { AccountId = credential.AccountId };
        if (db.Entry(credentialRow).State != EntityState.Detached)
        {
            credential = credential with
            {
                Revision = Math.Max(credential.Revision, checked(credentialRow.Revision + 1))
            };
        }
        Apply(credentialRow, credential);
        if (db.Entry(credentialRow).State == EntityState.Detached)
        {
            db.OAuthCredentials.Add(credentialRow);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credential);
        if (credential.Revision <= expectedRevision)
        {
            throw new ArgumentException("The credential revision must advance.", nameof(credential));
        }

        await using var db = new GatewayDbContext(_options);
        var affected = await db.OAuthCredentials
            .Where(row => row.AccountId == credential.AccountId && row.Revision == expectedRevision)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.ProtectedAccessToken, credential.ProtectedAccessToken)
                .SetProperty(row => row.ProtectedRefreshToken, credential.ProtectedRefreshToken)
                .SetProperty(row => row.ProtectedIdToken, credential.ProtectedIdToken)
                .SetProperty(row => row.TokenType, credential.TokenType)
                .SetProperty(row => row.ExpiresAtUtc, credential.ExpiresAtUtc.UtcDateTime)
                .SetProperty(row => row.Scope, credential.Scope)
                .SetProperty(row => row.Revision, credential.Revision)
                .SetProperty(row => row.UpdatedAtUtc, DateTime.UtcNow), cancellationToken)
            .ConfigureAwait(false);
        if (affected != 1)
        {
            throw new DbUpdateConcurrencyException("The OAuth credential was changed by another operation.");
        }
    }

    public async Task<bool> TryCommitRefreshOutcomeAsync(
        OAuthAccount expectedAccount,
        OAuthCredential expectedCredential,
        OAuthCredential? refreshedCredential,
        OAuthAccountState state,
        string? errorCode = null,
        DateTimeOffset? cooldownUntilUtc = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedAccount);
        ArgumentNullException.ThrowIfNull(expectedCredential);
        if (expectedAccount.Id != expectedCredential.AccountId ||
            (refreshedCredential is not null &&
                (refreshedCredential.AccountId != expectedAccount.Id || refreshedCredential.Revision <= expectedCredential.Revision)))
            throw new ArgumentException("The refresh outcome does not match the credential revision and account.");
        if (refreshedCredential is null
            ? state is not (OAuthAccountState.LoginRequired or OAuthAccountState.TemporarilyUnavailable)
            : state != OAuthAccountState.Ready)
            throw new ArgumentOutOfRangeException(nameof(state));

        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var expectedKind = expectedAccount.Kind.ToString();
        var expectedState = expectedAccount.State.ToString();
        var newState = state.ToString();
        var safeCode = SafeLogFields.ErrorCode(errorCode);
        var cooldown = cooldownUntilUtc?.UtcDateTime;
        var now = DateTime.UtcNow;
        var updated = await db.OAuthAccounts
            .Where(row => row.Id == expectedAccount.Id && row.ProviderId == expectedAccount.ProviderId &&
                row.Kind == expectedKind && row.SubjectId == expectedAccount.SubjectId &&
                row.Enabled && row.State == expectedState && row.MetadataJson == expectedAccount.MetadataJson &&
                db.OAuthCredentials.Any(credential => credential.AccountId == row.Id &&
                    credential.Revision == expectedCredential.Revision &&
                    credential.ProtectedAccessToken == expectedCredential.ProtectedAccessToken &&
                    credential.ProtectedRefreshToken == expectedCredential.ProtectedRefreshToken))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.State, newState)
                .SetProperty(row => row.LastErrorCode, safeCode)
                .SetProperty(row => row.CooldownUntilUtc, cooldown)
                .SetProperty(row => row.UpdatedAtUtc, now), cancellationToken)
            .ConfigureAwait(false);
        if (updated != 1)
            return false;

        if (refreshedCredential is not null)
        {
            var row = await db.OAuthCredentials.FindAsync([expectedAccount.Id], cancellationToken).ConfigureAwait(false);
            if (row is null)
                return false; // Roll back the account state as well.
            Apply(row, refreshedCredential);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task UpdateAccountStateAsync(string accountId, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        if (!Enum.IsDefined(state))
        {
            throw new ArgumentOutOfRangeException(nameof(state));
        }

        if (state == OAuthAccountState.Refreshing)
        {
            throw new ArgumentException("Refreshing is a transient runtime state and cannot be persisted.", nameof(state));
        }
        var enabled = state != OAuthAccountState.Disabled;
        var safeErrorCode = SafeLogFields.ErrorCode(errorCode);
        await using var db = new GatewayDbContext(_options);
        await db.OAuthAccounts
            .Where(row => row.Id == accountId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.Enabled, enabled)
                .SetProperty(row => row.State, state.ToString())
                .SetProperty(row => row.LastErrorCode, safeErrorCode)
                .SetProperty(row => row.CooldownUntilUtc, cooldownUntilUtc.HasValue ? cooldownUntilUtc.Value.UtcDateTime : null)
                .SetProperty(row => row.UpdatedAtUtc, DateTime.UtcNow), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task DeleteAsync(string accountId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        await using var db = new GatewayDbContext(_options);
        await db.OAuthAccounts.Where(row => row.Id == accountId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void Apply(OAuthAccountRow row, OAuthAccount account)
    {
        if (!Enum.IsDefined(account.Kind) || !Enum.IsDefined(account.State))
        {
            throw new ArgumentException("OAuth account contains an unknown enum value.", nameof(account));
        }
        if (account.State == OAuthAccountState.Disabled && account.Enabled)
        {
            throw new ArgumentException("A disabled OAuth account must not be enabled.", nameof(account));
        }

        row.ProviderId = Required(account.ProviderId);
        row.Kind = account.Kind.ToString();
        row.DisplayName = Required(account.DisplayName);
        row.Email = account.Email;
        row.SubjectId = account.SubjectId;
        row.Enabled = account.Enabled;
        row.State = account.State.ToString();
        row.ExpiresAtUtc = account.ExpiresAtUtc?.UtcDateTime;
        row.LastRefreshAtUtc = account.LastRefreshAtUtc?.UtcDateTime;
        row.LastSuccessAtUtc = account.LastSuccessAtUtc?.UtcDateTime;
        row.LastFailureAtUtc = account.LastFailureAtUtc?.UtcDateTime;
        row.LastErrorCode = SafeLogFields.ErrorCode(account.LastErrorCode);
        row.CooldownUntilUtc = account.CooldownUntilUtc?.UtcDateTime;
        row.MetadataJson = Required(account.MetadataJson);
        row.UpdatedAtUtc = DateTime.UtcNow;
    }

    private static void Apply(OAuthCredentialRow row, OAuthCredential credential)
    {
        row.ProtectedAccessToken = Required(credential.ProtectedAccessToken);
        row.ProtectedRefreshToken = credential.ProtectedRefreshToken;
        row.ProtectedIdToken = credential.ProtectedIdToken;
        row.TokenType = Required(credential.TokenType);
        row.ExpiresAtUtc = credential.ExpiresAtUtc.UtcDateTime;
        row.Scope = credential.Scope;
        row.Revision = credential.Revision;
        row.UpdatedAtUtc = DateTime.UtcNow;
    }

    private static OAuthAccount ToDomain(OAuthAccountRow row)
    {
        if (!Enum.TryParse<OAuthProviderKind>(row.Kind, true, out var kind) ||
            !Enum.TryParse<OAuthAccountState>(row.State, true, out var state))
        {
            throw new InvalidOperationException("The persisted OAuth account contains an unknown enum value.");
        }

        return new OAuthAccount(row.Id, row.ProviderId, kind, row.DisplayName, row.Email, row.SubjectId,
            row.Enabled, state, AsOffset(row.ExpiresAtUtc), AsOffset(row.LastRefreshAtUtc), AsOffset(row.LastSuccessAtUtc),
            AsOffset(row.LastFailureAtUtc), SafeLogFields.ErrorCode(row.LastErrorCode), AsOffset(row.CooldownUntilUtc), row.MetadataJson);
    }

    private static OAuthCredential ToDomain(OAuthCredentialRow row)
        => new(row.AccountId, row.ProtectedAccessToken, row.ProtectedRefreshToken, row.ProtectedIdToken,
            row.TokenType, new DateTimeOffset(DateTime.SpecifyKind(row.ExpiresAtUtc, DateTimeKind.Utc)), row.Scope, row.Revision);

    private static DateTimeOffset? AsOffset(DateTime? value)
        => value is null ? null : new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Utc));

    private static string Required(string value)
        => string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("A required OAuth value is empty.") : value.Trim();
}
