using System.Text.Json;
using LLMGateway.Core.ProjectContext;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Persistence;

public sealed partial class SqliteProjectContextRepository
{
    public async Task<IReadOnlyList<ContextWorkspace>> ResolveRegisteredWorkspacesAsync(
        string? workspaceId, string? rootPath, string? projectId, CancellationToken cancellationToken)
    {
        await using var db = new GatewayDbContext(_options);
        var query = db.Set<ProjectContextWorkspaceRow>().AsNoTracking()
            .Where(w => w.IsActive && db.ProjectContextProjects.Any(p => p.Id == w.ProjectId && !p.IsArchived));
        if (!string.IsNullOrWhiteSpace(projectId)) query = query.Where(w => w.ProjectId == projectId);
        if (!string.IsNullOrWhiteSpace(workspaceId)) query = query.Where(w => w.Id == workspaceId);
        else if (!string.IsNullOrWhiteSpace(rootPath))
        {
            var normalized = NormalizePathKey(rootPath);
            query = query.Where(w => w.NormalizedRootPath == normalized);
        }
        else return [];
        var rows = await query.Take(2).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToContract).ToArray();
    }

    public async Task<UnboundMcpCredential?> GetUnboundCredentialByHashAsync(string keyHash, CancellationToken cancellationToken)
    {
        await using var db = new GatewayDbContext(_options);
        var row = await db.Set<UnboundMcpCredentialRow>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.KeyHash == keyHash, cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToContract(row);
    }

    public async Task<IReadOnlyList<UnboundMcpCredential>> ListUnboundCredentialsAsync(CancellationToken cancellationToken)
    {
        await using var db = new GatewayDbContext(_options);
        var rows = await db.Set<UnboundMcpCredentialRow>().AsNoTracking()
            .OrderBy(x => x.CreatedAtUtc).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToContract).ToArray();
    }

    public async Task<UnboundMcpCredential> CreateUnboundCredentialAsync(string name, string keyHash,
        IReadOnlyList<string> scopes, string protectedRawKey, DateTime? expiresAtUtc, CancellationToken cancellationToken)
    {
        await using var db = new GatewayDbContext(_options);
        var row = new UnboundMcpCredentialRow
        {
            Id = Guid.NewGuid().ToString("N"), Name = name, KeyHash = keyHash,
            ScopesJson = JsonSerializer.Serialize(scopes), ProtectedRawKey = protectedRawKey,
            CreatedAtUtc = DateTime.UtcNow, ExpiresAtUtc = expiresAtUtc
        };
        db.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToContract(row);
    }

    public async Task<(string? Envelope, string? KeyHash)> GetRevealableUnboundCredentialAsync(string credentialId, CancellationToken cancellationToken)
    {
        await using var db = new GatewayDbContext(_options);
        var now = DateTime.UtcNow;
        var row = await db.Set<UnboundMcpCredentialRow>().AsNoTracking()
            .Where(x => x.Id == credentialId && (!x.ExpiresAtUtc.HasValue || x.ExpiresAtUtc > now))
            .Select(x => new { x.ProtectedRawKey, x.KeyHash }).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return (row?.ProtectedRawKey, row?.KeyHash);
    }

    public async Task<bool> RevokeUnboundCredentialAsync(string credentialId, CancellationToken cancellationToken)
    {
        await using var db = new GatewayDbContext(_options);
        return await db.Set<UnboundMcpCredentialRow>().Where(x => x.Id == credentialId)
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    private static UnboundMcpCredential ToContract(UnboundMcpCredentialRow row) =>
        new(row.Id, row.Name, row.KeyHash, JsonSerializer.Deserialize<string[]>(row.ScopesJson) ?? [],
            row.CreatedAtUtc, row.ExpiresAtUtc);
}
