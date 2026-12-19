using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LLMGateway.Core.ProjectContext;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Persistence;

public sealed partial class SqliteProjectContextRepository : IProjectContextRepository
{
    private readonly DbContextOptions<GatewayDbContext> _options;

    public SqliteProjectContextRepository(DbContextOptions<GatewayDbContext> options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public SqliteProjectContextRepository(IDataDirectoryProvider directories)
        : this(new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite($"Data Source={directories.GetFilePath("gateway.db")}").Options)
    {
    }

    public async Task<ContextProject?> GetProjectAsync(string projectId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextProjects.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == projectId, cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : ToContract(row);
    }

    public async Task<IReadOnlyList<ContextProject>> ListProjectsAsync(bool includeArchived = false, CancellationToken cancellationToken = default)
    {
        await using var db = new GatewayDbContext(_options);
        var query = db.ProjectContextProjects.AsNoTracking();
        if (!includeArchived)
            query = query.Where(r => !r.IsArchived);
        var rows = await query.OrderBy(r => r.Name).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToContract).ToArray();
    }

    public async Task<ContextProject> CreateProjectAsync(string name, string? defaultWorkstreamId = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await using var db = new GatewayDbContext(_options);
        var now = DateTime.UtcNow;
        var row = new ProjectContextProjectRow
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = name.Trim(),
            Revision = 1,
            DefaultWorkstreamId = defaultWorkstreamId,
            IsArchived = false,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        db.ProjectContextProjects.Add(row);
        await AppendEventInternalAsync(db, row.Id, null, "ProjectCreated", row.Id, row.Revision, JsonSerializer.Serialize(row), now, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToContract(row);
    }

    public async Task<ContextProject> UpdateProjectAsync(
        string projectId,
        int expectedRevision,
        string? newName,
        string? newDefaultWorkstreamId,
        bool? isArchived = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextProjects
            .FirstOrDefaultAsync(r => r.Id == projectId, cancellationToken)
            .ConfigureAwait(false);
        if (row is null)
            throw new KeyNotFoundException($"Project {projectId} not found.");
        if (row.Revision != expectedRevision)
            throw new InvalidOperationException($"Revision conflict: expected {expectedRevision}, found {row.Revision}.");

        var now = DateTime.UtcNow;
        if (!string.IsNullOrWhiteSpace(newName)) row.Name = newName.Trim();
        if (newDefaultWorkstreamId is not null) row.DefaultWorkstreamId = string.IsNullOrWhiteSpace(newDefaultWorkstreamId) ? null : newDefaultWorkstreamId.Trim();
        if (isArchived.HasValue) row.IsArchived = isArchived.Value;
        row.Revision++;
        row.UpdatedAtUtc = now;

        await AppendEventInternalAsync(db, row.Id, null, "ProjectUpdated", row.Id, row.Revision, JsonSerializer.Serialize(row), now, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToContract(row);
    }

    public async Task<ContextWorkspace?> GetWorkspaceAsync(string workspaceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextWorkspaces.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == workspaceId, cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : ToContract(row);
    }

    public async Task<ContextWorkspace?> FindWorkspaceByPathAsync(string rootPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        var normalized = NormalizePathKey(rootPath);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextWorkspaces.AsNoTracking()
            .FirstOrDefaultAsync(r => r.NormalizedRootPath == normalized && r.IsActive, cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : ToContract(row);
    }

    public async Task<IReadOnlyList<ContextWorkspace>> ListWorkspacesAsync(string projectId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        await using var db = new GatewayDbContext(_options);
        var rows = await db.ProjectContextWorkspaces.AsNoTracking()
            .Where(r => r.ProjectId == projectId)
            .OrderBy(r => r.CreatedAtUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(ToContract).ToArray();
    }

    public async Task<ContextWorkspace> RegisterWorkspaceAsync(string projectId, string machineId, string rootPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(machineId);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);

        var fullPath = Path.GetFullPath(rootPath.Trim());
        var normalized = NormalizePathKey(fullPath);

        await using var db = new GatewayDbContext(_options);
        var existing = await db.ProjectContextWorkspaces
            .FirstOrDefaultAsync(r => r.MachineId == machineId && r.NormalizedRootPath == normalized, cancellationToken)
            .ConfigureAwait(false);

        var now = DateTime.UtcNow;
        if (existing is not null)
        {
            if (existing.ProjectId != projectId)
                throw new InvalidOperationException($"Workspace at {fullPath} is already bound to project {existing.ProjectId}.");
            existing.IsActive = true;
            existing.UpdatedAtUtc = now;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return ToContract(existing);
        }

        var row = new ProjectContextWorkspaceRow
        {
            Id = Guid.NewGuid().ToString("N"),
            ProjectId = projectId,
            MachineId = machineId,
            RootPath = fullPath,
            NormalizedRootPath = normalized,
            IsActive = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        db.ProjectContextWorkspaces.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToContract(row);
    }

    public async Task<bool> SetWorkspaceActiveAsync(string workspaceId, bool isActive, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextWorkspaces.FirstOrDefaultAsync(r => r.Id == workspaceId, cancellationToken).ConfigureAwait(false);
        if (row is null) return false;
        row.IsActive = isActive;
        row.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<ContextWorkstream?> GetWorkstreamAsync(string workstreamId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workstreamId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextWorkstreams.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == workstreamId, cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : ToContract(row);
    }

    public async Task<IReadOnlyList<ContextWorkstream>> ListWorkstreamsAsync(string projectId, bool activeOnly = true, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        await using var db = new GatewayDbContext(_options);
        var query = db.ProjectContextWorkstreams.AsNoTracking().Where(r => r.ProjectId == projectId);
        if (activeOnly)
            query = query.Where(r => r.Status == (int)ProjectContextWorkstreamStatus.Active);
        var rows = await query.OrderBy(r => r.CreatedAtUtc).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToContract).ToArray();
    }

    public async Task<ContextWorkstream> CreateWorkstreamAsync(
        string projectId,
        string title,
        string objective,
        string phase,
        IReadOnlyList<string> scope,
        IReadOnlyList<string> acceptanceCriteria,
        string? targetBranch = null,
        string? confirmedPlan = null,
        string? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(objective);

        await using var db = new GatewayDbContext(_options);
        var now = DateTime.UtcNow;
        var row = new ProjectContextWorkstreamRow
        {
            Id = Guid.NewGuid().ToString("N"),
            ProjectId = projectId,
            Title = title.Trim(),
            Objective = objective.Trim(),
            Phase = string.IsNullOrWhiteSpace(phase) ? "development" : phase.Trim(),
            ScopeJson = JsonSerializer.Serialize(scope ?? Array.Empty<string>()),
            AcceptanceCriteriaJson = JsonSerializer.Serialize(acceptanceCriteria ?? Array.Empty<string>()),
            TargetBranch = targetBranch?.Trim(),
            ConfirmedPlan = confirmedPlan?.Trim(),
            WorkspaceId = workspaceId,
            Revision = 1,
            Status = (int)ProjectContextWorkstreamStatus.Active,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        db.ProjectContextWorkstreams.Add(row);
        await AppendEventInternalAsync(db, projectId, row.Id, "WorkstreamCreated", row.Id, row.Revision, JsonSerializer.Serialize(row), now, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToContract(row);
    }

    public async Task<ContextWorkstream> UpdateWorkstreamAsync(
        string workstreamId,
        int expectedRevision,
        string? title = null,
        string? objective = null,
        string? phase = null,
        IReadOnlyList<string>? scope = null,
        IReadOnlyList<string>? acceptanceCriteria = null,
        string? targetBranch = null,
        string? confirmedPlan = null,
        ProjectContextWorkstreamStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workstreamId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextWorkstreams.FirstOrDefaultAsync(r => r.Id == workstreamId, cancellationToken).ConfigureAwait(false);
        if (row is null) throw new KeyNotFoundException($"Workstream {workstreamId} not found.");
        if (row.Revision != expectedRevision)
            throw new InvalidOperationException($"Revision conflict: expected {expectedRevision}, found {row.Revision}.");

        var now = DateTime.UtcNow;
        if (!string.IsNullOrWhiteSpace(title)) row.Title = title.Trim();
        if (!string.IsNullOrWhiteSpace(objective)) row.Objective = objective.Trim();
        if (!string.IsNullOrWhiteSpace(phase)) row.Phase = phase.Trim();
        if (scope is not null) row.ScopeJson = JsonSerializer.Serialize(scope);
        if (acceptanceCriteria is not null) row.AcceptanceCriteriaJson = JsonSerializer.Serialize(acceptanceCriteria);
        if (targetBranch is not null) row.TargetBranch = string.IsNullOrWhiteSpace(targetBranch) ? null : targetBranch.Trim();
        if (confirmedPlan is not null) row.ConfirmedPlan = string.IsNullOrWhiteSpace(confirmedPlan) ? null : confirmedPlan.Trim();
        if (status.HasValue) row.Status = (int)status.Value;

        row.Revision++;
        row.UpdatedAtUtc = now;
        await AppendEventInternalAsync(db, row.ProjectId, row.Id, "WorkstreamUpdated", row.Id, row.Revision, JsonSerializer.Serialize(row), now, cancellationToken).ConfigureAwait(false);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            throw new InvalidOperationException(
                $"Revision conflict: expected {expectedRevision}, but the workstream changed concurrently.", exception);
        }
        return ToContract(row);
    }

    public async Task<ContextSession?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextSessions.AsNoTracking().FirstOrDefaultAsync(r => r.Id == sessionId, cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToContract(row);
    }

    public async Task<ContextSession?> FindSessionByClientKeyAsync(string credentialId, string clientSessionKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialId);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientSessionKey);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextSessions.AsNoTracking()
            .FirstOrDefaultAsync(r => r.CredentialId == credentialId && r.ClientSessionKey == clientSessionKey, cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : ToContract(row);
    }

    public async Task<ContextSession> CreateSessionAsync(
        string projectId,
        string workspaceId,
        string? workstreamId,
        string credentialId,
        string clientSessionKey,
        string harnessName,
        int schemaVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialId);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientSessionKey);

        await using var db = new GatewayDbContext(_options);
        var now = DateTime.UtcNow;
        var row = new ProjectContextSessionRow
        {
            Id = Guid.NewGuid().ToString("N"),
            ProjectId = projectId,
            WorkspaceId = workspaceId,
            WorkstreamId = workstreamId,
            CredentialId = credentialId,
            ClientSessionKey = clientSessionKey.Trim(),
            HarnessName = string.IsNullOrWhiteSpace(harnessName) ? "unknown" : harnessName.Trim(),
            SchemaVersion = schemaVersion > 0 ? schemaVersion : ProjectContextConstants.CurrentSchemaVersion,
            CreatedAtUtc = now,
            LastActiveAtUtc = now
        };
        db.ProjectContextSessions.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToContract(row);
    }

    public async Task TouchSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextSessions.FirstOrDefaultAsync(r => r.Id == sessionId, cancellationToken).ConfigureAwait(false);
        if (row is not null)
        {
            row.LastActiveAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<ContextDocument?> GetDocumentAsync(string documentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextDocuments.AsNoTracking().FirstOrDefaultAsync(r => r.Id == documentId, cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToContract(row);
    }

    public async Task<IReadOnlyList<ContextDocument>> ListDocumentsAsync(string projectId, bool activeOnly = true, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        await using var db = new GatewayDbContext(_options);
        var query = db.ProjectContextDocuments.AsNoTracking().Where(r => r.ProjectId == projectId);
        if (activeOnly)
            query = query.Where(r => !r.IsArchived);
        var rows = await query.OrderBy(r => r.Title).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToContract).ToArray();
    }

    public async Task<ContextDocument> UpsertDocumentAsync(
        string projectId,
        string title,
        DocumentSourceKind sourceKind,
        string? relativePath,
        string? textRevisionId,
        DocumentReadMode readMode,
        IReadOnlyList<string> applicablePhases,
        IReadOnlyList<string> applicableModuleTags,
        IReadOnlyList<string> applicablePathPrefixes,
        int? expectedRevision = null,
        string? documentId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);

        await using var db = new GatewayDbContext(_options);
        var now = DateTime.UtcNow;

        ProjectContextDocumentRow? row = null;
        if (!string.IsNullOrWhiteSpace(documentId))
        {
            row = await db.ProjectContextDocuments.FirstOrDefaultAsync(r => r.Id == documentId, cancellationToken).ConfigureAwait(false);
            if (row is null)
                throw new KeyNotFoundException($"Document {documentId} not found.");
            if (expectedRevision.HasValue && row.Revision != expectedRevision.Value)
                throw new InvalidOperationException($"Document revision conflict: expected {expectedRevision.Value}, found {row.Revision}.");
        }

        if (row is null)
        {
            row = new ProjectContextDocumentRow
            {
                Id = string.IsNullOrWhiteSpace(documentId) ? Guid.NewGuid().ToString("N") : documentId,
                ProjectId = projectId,
                Title = title.Trim(),
                SourceKind = (int)sourceKind,
                RelativePath = relativePath is not null ? ProjectPathPolicy.NormalizeRelativePath(relativePath) : null,
                TextRevisionId = textRevisionId,
                ReadMode = (int)readMode,
                ApplicablePhasesJson = JsonSerializer.Serialize(applicablePhases ?? Array.Empty<string>()),
                ApplicableModuleTagsJson = JsonSerializer.Serialize(applicableModuleTags ?? Array.Empty<string>()),
                ApplicablePathPrefixesJson = JsonSerializer.Serialize(applicablePathPrefixes ?? Array.Empty<string>()),
                Revision = 1,
                IsArchived = false,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            db.ProjectContextDocuments.Add(row);
            await AppendEventInternalAsync(db, projectId, null, "DocumentCreated", row.Id, row.Revision, JsonSerializer.Serialize(row), now, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            row.Title = title.Trim();
            row.SourceKind = (int)sourceKind;
            row.RelativePath = relativePath is not null ? ProjectPathPolicy.NormalizeRelativePath(relativePath) : null;
            row.TextRevisionId = textRevisionId;
            row.ReadMode = (int)readMode;
            row.ApplicablePhasesJson = JsonSerializer.Serialize(applicablePhases ?? Array.Empty<string>());
            row.ApplicableModuleTagsJson = JsonSerializer.Serialize(applicableModuleTags ?? Array.Empty<string>());
            row.ApplicablePathPrefixesJson = JsonSerializer.Serialize(applicablePathPrefixes ?? Array.Empty<string>());
            row.Revision++;
            row.UpdatedAtUtc = now;
            await AppendEventInternalAsync(db, projectId, null, "DocumentUpdated", row.Id, row.Revision, JsonSerializer.Serialize(row), now, cancellationToken).ConfigureAwait(false);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToContract(row);
    }

    public async Task<bool> ArchiveDocumentAsync(string documentId, int expectedRevision, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextDocuments.FirstOrDefaultAsync(r => r.Id == documentId, cancellationToken).ConfigureAwait(false);
        if (row is null) return false;
        if (row.Revision != expectedRevision)
            throw new InvalidOperationException($"Document revision conflict: expected {expectedRevision}, found {row.Revision}.");

        var now = DateTime.UtcNow;
        row.IsArchived = true;
        row.Revision++;
        row.UpdatedAtUtc = now;
        await AppendEventInternalAsync(db, row.ProjectId, null, "DocumentArchived", row.Id, row.Revision, JsonSerializer.Serialize(row), now, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<string> SaveGatewayTextRevisionAsync(string projectId, string content, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentNullException.ThrowIfNull(content);

        var sha256 = ComputeSha256(content);
        await using var db = new GatewayDbContext(_options);

        var existing = await db.ProjectContextTextRevisions
            .FirstOrDefaultAsync(r => r.ProjectId == projectId && r.ContentSha256 == sha256, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
            return existing.Id;

        var row = new ProjectContextTextRevisionRow
        {
            Id = Guid.NewGuid().ToString("N"),
            ProjectId = projectId,
            Content = content,
            ContentSha256 = sha256,
            CreatedAtUtc = DateTime.UtcNow
        };
        db.ProjectContextTextRevisions.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return row.Id;
    }

    public async Task<string?> GetGatewayTextRevisionAsync(string textRevisionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(textRevisionId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextTextRevisions.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == textRevisionId, cancellationToken)
            .ConfigureAwait(false);
        return row?.Content;
    }

    public async Task<ContextCheckpoint> AppendCheckpointAsync(
        string projectId,
        string? workstreamId,
        string sessionId,
        string idempotencyKey,
        CheckpointPayload payload,
        string? supersedesId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentNullException.ThrowIfNull(payload);

        await using var db = new GatewayDbContext(_options);

        var existing = await db.ProjectContextCheckpoints
            .FirstOrDefaultAsync(r => r.SessionId == sessionId && r.IdempotencyKey == idempotencyKey, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
            return ToContract(existing);

        var now = DateTime.UtcNow;
        var row = new ProjectContextCheckpointRow
        {
            Id = Guid.NewGuid().ToString("N"),
            ProjectId = projectId,
            WorkstreamId = workstreamId,
            SessionId = sessionId,
            IdempotencyKey = idempotencyKey,
            PayloadJson = JsonSerializer.Serialize(payload),
            SupersedesId = supersedesId,
            CreatedAtUtc = now
        };
        db.ProjectContextCheckpoints.Add(row);
        await AppendEventInternalAsync(db, projectId, workstreamId, "CheckpointAppended", row.Id, null, row.PayloadJson, now, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToContract(row);
    }

    public async Task<ContextCheckpoint?> GetLatestCheckpointAsync(string projectId, string? workstreamId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        await using var db = new GatewayDbContext(_options);
        var query = db.ProjectContextCheckpoints.AsNoTracking().Where(r => r.ProjectId == projectId);
        if (!string.IsNullOrWhiteSpace(workstreamId))
            query = query.Where(r => r.WorkstreamId == workstreamId);
        var row = await query.OrderByDescending(r => r.CreatedAtUtc).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToContract(row);
    }

    public async Task<ContextCheckpoint?> FindCheckpointByIdempotencyKeyAsync(string projectId, string credentialId, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialId);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        await using var db = new GatewayDbContext(_options);
        var sessionIds = await db.ProjectContextSessions.Where(s => s.CredentialId == credentialId && s.ProjectId == projectId).Select(s => s.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.ProjectContextCheckpoints.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ProjectId == projectId && sessionIds.Contains(r.SessionId) && r.IdempotencyKey == idempotencyKey, cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : ToContract(row);
    }

    public async Task<ContextProposal> CreateProposalAsync(
        string projectId,
        string? workstreamId,
        string sessionId,
        string idempotencyKey,
        ProposalTargetKind targetKind,
        string? targetId,
        int expectedRevision,
        string proposedPayloadJson,
        string justification,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        await using var db = new GatewayDbContext(_options);
        var existing = await db.ProjectContextProposals
            .FirstOrDefaultAsync(r => r.SessionId == sessionId && r.IdempotencyKey == idempotencyKey, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
            return ToContract(existing);

        var now = DateTime.UtcNow;
        var row = new ProjectContextProposalRow
        {
            Id = Guid.NewGuid().ToString("N"),
            ProjectId = projectId,
            WorkstreamId = workstreamId,
            SessionId = sessionId,
            IdempotencyKey = idempotencyKey,
            TargetKind = (int)targetKind,
            TargetId = targetId,
            ExpectedRevision = expectedRevision,
            ProposedPayloadJson = proposedPayloadJson ?? "{}",
            Justification = justification ?? string.Empty,
            Status = (int)ProposalStatus.Pending,
            CreatedAtUtc = now,
            ProcessedAtUtc = null
        };
        db.ProjectContextProposals.Add(row);
        await AppendEventInternalAsync(db, projectId, workstreamId, "ProposalCreated", row.Id, null, JsonSerializer.Serialize(row), now, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToContract(row);
    }

    public async Task<ContextProposal?> FindProposalByIdempotencyKeyAsync(string projectId, string credentialId, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialId);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        await using var db = new GatewayDbContext(_options);
        var sessionIds = await db.ProjectContextSessions.Where(s => s.CredentialId == credentialId && s.ProjectId == projectId).Select(s => s.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.ProjectContextProposals.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ProjectId == projectId && sessionIds.Contains(r.SessionId) && r.IdempotencyKey == idempotencyKey, cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : ToContract(row);
    }

    public async Task<ContextProposal?> GetProposalAsync(string proposalId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(proposalId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextProposals.AsNoTracking().FirstOrDefaultAsync(r => r.Id == proposalId, cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToContract(row);
    }

    public async Task<IReadOnlyList<ContextProposal>> ListProposalsAsync(string projectId, ProposalStatus? status = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        await using var db = new GatewayDbContext(_options);
        var query = db.ProjectContextProposals.AsNoTracking().Where(r => r.ProjectId == projectId);
        if (status.HasValue)
            query = query.Where(r => r.Status == (int)status.Value);
        var rows = await query.OrderBy(r => r.CreatedAtUtc).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToContract).ToArray();
    }

    public async Task<ContextProposal> ProcessProposalAsync(string proposalId, ProposalStatus status, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(proposalId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextProposals.FirstOrDefaultAsync(r => r.Id == proposalId, cancellationToken).ConfigureAwait(false);
        if (row is null) throw new KeyNotFoundException($"Proposal {proposalId} not found.");

        row.Status = (int)status;
        row.ProcessedAtUtc = DateTime.UtcNow;
        await AppendEventInternalAsync(db, row.ProjectId, row.WorkstreamId, "ProposalProcessed", row.Id, null, JsonSerializer.Serialize(row), row.ProcessedAtUtc.Value, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToContract(row);
    }

    public async Task<ContextCredential?> GetCredentialByHashAsync(string keyHash, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyHash);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextCredentials.AsNoTracking().FirstOrDefaultAsync(r => r.KeyHash == keyHash, cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToContract(row);
    }

    public async Task<ContextCredential?> GetCredentialByIdAsync(string credentialId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextCredentials.AsNoTracking().FirstOrDefaultAsync(r => r.Id == credentialId, cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToContract(row);
    }

    public async Task<IReadOnlyList<ContextCredential>> ListCredentialsAsync(string projectId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        await using var db = new GatewayDbContext(_options);
        var rows = await db.ProjectContextCredentials.AsNoTracking()
            .Where(r => r.ProjectId == projectId && r.IsActive)
            .OrderBy(r => r.CreatedAtUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(ToContract).ToArray();
    }

    public Task<ContextCredential> CreateCredentialAsync(string projectId, string name, string keyHash,
        IReadOnlyList<string> scopes, DateTime? expiresAtUtc = null, CancellationToken cancellationToken = default) =>
        CreateProtectedCredentialAsync(projectId, name, keyHash, scopes, null, expiresAtUtc, cancellationToken);

    public async Task<(string? Envelope, string? KeyHash)> GetRevealableCredentialAsync(
        string projectId, string credentialId, CancellationToken cancellationToken)
    {
        await using var db = new GatewayDbContext(_options);
        var now = DateTime.UtcNow;
        var row = await db.ProjectContextCredentials.AsNoTracking()
            .Where(r => r.ProjectId == projectId && r.Id == credentialId && r.IsActive &&
                (!r.ExpiresAtUtc.HasValue || r.ExpiresAtUtc > now) &&
                db.ProjectContextProjects.Any(p => p.Id == projectId && !p.IsArchived))
            .Select(r => new { r.ProtectedRawKey, r.KeyHash })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return (row?.ProtectedRawKey, row?.KeyHash);
    }

    public async Task<ContextCredential> CreateProtectedCredentialAsync(
        string projectId,
        string name,
        string keyHash,
        IReadOnlyList<string> scopes,
        string? protectedRawKey,
        DateTime? expiresAtUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyHash);

        await using var db = new GatewayDbContext(_options);
        var now = DateTime.UtcNow;
        var row = new ProjectContextCredentialRow
        {
            Id = Guid.NewGuid().ToString("N"),
            ProjectId = projectId,
            Name = name.Trim(),
            KeyHash = keyHash.Trim(),
            ProtectedRawKey = protectedRawKey,
            ScopesJson = JsonSerializer.Serialize(scopes ?? Array.Empty<string>()),
            IsActive = true,
            CreatedAtUtc = now,
            ExpiresAtUtc = expiresAtUtc
        };
        db.ProjectContextCredentials.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToContract(row);
    }

    public async Task<bool> RevokeCredentialAsync(string projectId, string credentialId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialId);
        await using var db = new GatewayDbContext(_options);
        // Delete only the authorization row; historical sessions and project data have no cascading dependency.
        var removed = await db.ProjectContextCredentials
            .Where(row => row.ProjectId == projectId && row.Id == credentialId && row.IsActive)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
        return removed == 1;
    }

    public async Task<IReadOnlyList<ContextEvent>> GetEventsAsync(string projectId, long afterCursor, int limit = 50, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        await using var db = new GatewayDbContext(_options);
        var query = db.ProjectContextEvents.AsNoTracking()
            .Where(r => r.ProjectId == projectId && r.Cursor > afterCursor)
            .OrderBy(r => r.Cursor)
            .Take(Math.Clamp(limit, 1, 200));
        var rows = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToContract).ToArray();
    }

    public async Task<long> GetLatestEventCursorAsync(string projectId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        await using var db = new GatewayDbContext(_options);
        return await db.ProjectContextEvents.AsNoTracking()
            .Where(r => r.ProjectId == projectId)
            .MaxAsync(r => (long?)r.Cursor, cancellationToken)
            .ConfigureAwait(false) ?? 0L;
    }

    private static async Task AppendEventInternalAsync(
        GatewayDbContext db,
        string projectId,
        string? workstreamId,
        string eventType,
        string entityId,
        int? entityRevision,
        string payloadJson,
        DateTime createdAtUtc,
        CancellationToken cancellationToken)
    {
        var evt = new ProjectContextEventRow
        {
            ProjectId = projectId,
            WorkstreamId = workstreamId,
            EventType = eventType,
            EntityId = entityId,
            EntityRevision = entityRevision,
            PayloadJson = payloadJson,
            CreatedAtUtc = createdAtUtc
        };
        db.ProjectContextEvents.Add(evt);
        await Task.CompletedTask;
    }

    private static string NormalizePathKey(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToUpperInvariant();

    private static string ComputeSha256(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static ContextProject ToContract(ProjectContextProjectRow r) =>
        new(r.Id, r.Name, r.Revision, r.DefaultWorkstreamId, r.IsArchived, r.CreatedAtUtc, r.UpdatedAtUtc);

    private static ContextWorkspace ToContract(ProjectContextWorkspaceRow r) =>
        new(r.Id, r.ProjectId, r.MachineId, r.RootPath, r.NormalizedRootPath, r.IsActive, r.CreatedAtUtc, r.UpdatedAtUtc);

    private static ContextWorkstream ToContract(ProjectContextWorkstreamRow r) =>
        new(r.Id, r.ProjectId, r.Title, r.Objective, r.Phase,
            JsonSerializer.Deserialize<string[]>(r.ScopeJson) ?? Array.Empty<string>(),
            JsonSerializer.Deserialize<string[]>(r.AcceptanceCriteriaJson) ?? Array.Empty<string>(),
            r.TargetBranch, r.ConfirmedPlan, r.WorkspaceId, r.Revision, (ProjectContextWorkstreamStatus)r.Status,
            r.CreatedAtUtc, r.UpdatedAtUtc);

    private static ContextSession ToContract(ProjectContextSessionRow r) =>
        new(r.Id, r.ProjectId, r.WorkspaceId, r.WorkstreamId, r.CredentialId, r.ClientSessionKey, r.HarnessName, r.SchemaVersion, r.CreatedAtUtc, r.LastActiveAtUtc);

    private static ContextDocument ToContract(ProjectContextDocumentRow r) =>
        new(r.Id, r.ProjectId, r.Title, (DocumentSourceKind)r.SourceKind, r.RelativePath, r.TextRevisionId, (DocumentReadMode)r.ReadMode,
            JsonSerializer.Deserialize<string[]>(r.ApplicablePhasesJson) ?? Array.Empty<string>(),
            JsonSerializer.Deserialize<string[]>(r.ApplicableModuleTagsJson) ?? Array.Empty<string>(),
            JsonSerializer.Deserialize<string[]>(r.ApplicablePathPrefixesJson) ?? Array.Empty<string>(),
            r.Revision, r.IsArchived, r.CreatedAtUtc, r.UpdatedAtUtc);

    private static ContextCheckpoint ToContract(ProjectContextCheckpointRow r) =>
        new(r.Id, r.ProjectId, r.WorkstreamId, r.SessionId, r.IdempotencyKey,
            JsonSerializer.Deserialize<CheckpointPayload>(r.PayloadJson) ?? new CheckpointPayload(string.Empty, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<CheckpointEvidence>(), null),
            r.SupersedesId, r.CreatedAtUtc);

    private static ContextProposal ToContract(ProjectContextProposalRow r) =>
        new(r.Id, r.ProjectId, r.WorkstreamId, r.SessionId, r.IdempotencyKey, (ProposalTargetKind)r.TargetKind, r.TargetId, r.ExpectedRevision, r.ProposedPayloadJson, r.Justification, (ProposalStatus)r.Status, r.CreatedAtUtc, r.ProcessedAtUtc);

    private static ContextCredential ToContract(ProjectContextCredentialRow r) =>
        new(r.Id, r.ProjectId, r.Name, r.KeyHash, JsonSerializer.Deserialize<string[]>(r.ScopesJson) ?? Array.Empty<string>(), r.IsActive, r.CreatedAtUtc, r.ExpiresAtUtc);

    private static ContextEvent ToContract(ProjectContextEventRow r) =>
        new(r.Cursor, r.ProjectId, r.WorkstreamId, r.EventType, r.EntityId, r.EntityRevision, r.PayloadJson, r.CreatedAtUtc);

    public async Task<ContextMemoryItem> StoreMemoryAsync(
        string projectId,
        string? workspaceId,
        string? workstreamId,
        string content,
        string? embeddingModelKey,
        IReadOnlyList<float>? embedding,
        IReadOnlyList<string>? tags = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        if (Encoding.UTF8.GetByteCount(content) > ProjectContextConstants.MaxMemoryContentBytes)
            throw new ArgumentException("Memory content exceeds the 16 KiB limit.", nameof(content));
        if (embedding is { Count: > 0 })
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(embeddingModelKey);
            ValidateEmbedding(embedding);
        }
        else
        {
            embeddingModelKey = null;
            embedding = Array.Empty<float>();
        }

        var normalizedTags = (tags ?? Array.Empty<string>())
            .Where(static tag => !string.IsNullOrWhiteSpace(tag))
            .Select(static tag => tag.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(ProjectContextConstants.MaxMemoryTags)
            .ToArray();
        if (normalizedTags.Any(static tag => tag.Length > ProjectContextConstants.MaxMemoryTagLength))
            throw new ArgumentException("Memory tags cannot exceed 64 characters.", nameof(tags));

        await using var db = new GatewayDbContext(_options);
        var now = DateTime.UtcNow;
        var row = new ProjectContextMemoryItemRow
        {
            Id = Guid.NewGuid().ToString("N"),
            ProjectId = projectId,
            WorkspaceId = workspaceId,
            WorkstreamId = workstreamId,
            Content = content.Trim(),
            EmbeddingJson = JsonSerializer.Serialize(embedding),
            EmbeddingModelKey = embeddingModelKey,
            EmbeddingDimensions = embedding.Count,
            TagsJson = JsonSerializer.Serialize(normalizedTags),
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        db.ProjectContextMemories.Add(row);
        await AppendEventInternalAsync(db, projectId, workstreamId, "MemoryStored", row.Id, 1,
            JsonSerializer.Serialize(new { row.Id, row.WorkspaceId, row.WorkstreamId, row.EmbeddingModelKey, row.EmbeddingDimensions, Tags = normalizedTags }),
            now, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToContract(row);
    }

    public async Task<IReadOnlyList<ContextMemorySearchResult>> SearchMemoriesAsync(
        string projectId,
        string embeddingModelKey,
        IReadOnlyList<float> queryEmbedding,
        int limit = 10,
        float minScore = 0.0f,
        string? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentNullException.ThrowIfNull(queryEmbedding);
        if (queryEmbedding.Count == 0 || string.IsNullOrWhiteSpace(embeddingModelKey))
            return Array.Empty<ContextMemorySearchResult>();
        ValidateEmbedding(queryEmbedding);
        limit = Math.Clamp(limit, 1, ProjectContextConstants.MaxMemorySearchLimit);
        minScore = Math.Clamp(minScore, -1.0f, 1.0f);

        await using var db = new GatewayDbContext(_options);
        var query = db.ProjectContextMemories.AsNoTracking()
            .Where(r => r.ProjectId == projectId && !r.IsArchived &&
                        r.EmbeddingModelKey == embeddingModelKey &&
                        r.EmbeddingDimensions == queryEmbedding.Count);

        if (!string.IsNullOrEmpty(workspaceId))
        {
            query = query.Where(r => r.WorkspaceId == null || r.WorkspaceId == workspaceId);
        }

        var rows = await query.OrderByDescending(r => r.CreatedAtUtc)
            .Take(ProjectContextConstants.MaxMemorySearchCandidates)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var results = new List<ContextMemorySearchResult>();

        foreach (var row in rows)
        {
            float[]? embedding;
            try { embedding = JsonSerializer.Deserialize<float[]>(row.EmbeddingJson); }
            catch (JsonException) { continue; }
            if (embedding is null || embedding.Length != queryEmbedding.Count || embedding.Any(static value => !float.IsFinite(value)))
                continue;

            var score = ComputeCosineSimilarity(queryEmbedding, embedding);
            if (score >= minScore)
            {
                var tags = JsonSerializer.Deserialize<string[]>(row.TagsJson) ?? Array.Empty<string>();
                results.Add(new ContextMemorySearchResult(row.Id, row.Content, score, "vector", tags, row.CreatedAtUtc));
            }
        }

        return results.OrderByDescending(s => s.Score).ThenByDescending(s => s.CreatedAtUtc).Take(limit).ToArray();
    }

    public async Task<IReadOnlyList<ContextMemorySearchResult>> SearchMemoriesByTextAsync(
        string projectId,
        string queryText,
        int limit = 10,
        float minScore = 0.0f,
        string? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(queryText);
        limit = Math.Clamp(limit, 1, ProjectContextConstants.MaxMemorySearchLimit);
        minScore = Math.Clamp(minScore, 0.0f, 1.0f);
        var terms = TokenizeMemoryQuery(queryText);
        if (terms.Length == 0)
            return Array.Empty<ContextMemorySearchResult>();

        await using var db = new GatewayDbContext(_options);
        var query = db.ProjectContextMemories.AsNoTracking()
            .Where(r => r.ProjectId == projectId && !r.IsArchived);
        if (!string.IsNullOrWhiteSpace(workspaceId))
            query = query.Where(r => r.WorkspaceId == null || r.WorkspaceId == workspaceId);

        var rows = await query.OrderByDescending(r => r.CreatedAtUtc)
            .Take(ProjectContextConstants.MaxMemorySearchCandidates)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(row =>
            {
                var content = row.Content;
                var tags = JsonSerializer.Deserialize<string[]>(row.TagsJson) ?? Array.Empty<string>();
                var contentMatches = terms.Count(term => content.Contains(term, StringComparison.OrdinalIgnoreCase));
                var tagMatches = terms.Count(term => tags.Any(tag => tag.Contains(term, StringComparison.OrdinalIgnoreCase)));
                var score = (float)(contentMatches + tagMatches * 1.5) / (terms.Length * 1.5f);
                return new ContextMemorySearchResult(row.Id, content, Math.Min(1f, score), "keyword", tags, row.CreatedAtUtc);
            })
            .Where(result => result.Score > 0 && result.Score >= minScore)
            .OrderByDescending(result => result.Score)
            .ThenByDescending(result => result.CreatedAtUtc)
            .Take(limit)
            .ToArray();
    }

    public async Task<IReadOnlyList<ContextMemoryItem>> ListMemoriesAsync(
        string projectId,
        string? workspaceId = null,
        bool includeWorkspaceMemories = true,
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        limit = Math.Clamp(limit, 1, ProjectContextConstants.MaxMemorySearchCandidates);
        await using var db = new GatewayDbContext(_options);
        var query = db.ProjectContextMemories.AsNoTracking()
            .Where(row => row.ProjectId == projectId && !row.IsArchived);
        if (!includeWorkspaceMemories)
            query = query.Where(row => row.WorkspaceId == null);
        else if (!string.IsNullOrWhiteSpace(workspaceId))
            query = query.Where(row => row.WorkspaceId == null || row.WorkspaceId == workspaceId);

        var rows = await query.OrderByDescending(row => row.CreatedAtUtc)
            .ThenBy(row => row.Id)
            .Take(limit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToContract).ToArray();
    }

    public async Task<IReadOnlyList<ProjectCoreStandard>> ListCoreStandardsAsync(
        string projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = new GatewayDbContext(_options);
        var tag = JsonSerializer.Serialize(ProjectContextConstants.CoreStandardTag);
        var rows = await db.ProjectContextMemories.AsNoTracking()
            .Where(row => row.ProjectId == projectId && row.WorkspaceId == null && !row.IsArchived &&
                row.TagsJson.ToLower().Contains(tag))
            .OrderByDescending(row => row.CreatedAtUtc).ThenBy(row => row.Id)
            .Take(ProjectContextConstants.MaxBootstrapStandards)
            .Select(row => new { row.Id, row.Content })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return rows.Select(row =>
        {
            var end = Math.Min(row.Content.Length, ProjectContextConstants.MaxBootstrapStandardChars);
            if (end < row.Content.Length && char.IsHighSurrogate(row.Content[end - 1]))
                end--;
            return new ProjectCoreStandard(row.Id, row.Content[..end], end < row.Content.Length);
        }).ToArray();
    }

    public async Task<bool> ForgetMemoryAsync(string projectId, string memoryId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(memoryId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextMemories.FirstOrDefaultAsync(
            memory => memory.ProjectId == projectId && memory.Id == memoryId && !memory.IsArchived,
            cancellationToken).ConfigureAwait(false);
        if (row is null)
            return false;

        row.IsArchived = true;
        row.UpdatedAtUtc = DateTime.UtcNow;
        await AppendEventInternalAsync(db, projectId, row.WorkstreamId, "MemoryArchived", row.Id, null,
            JsonSerializer.Serialize(new { row.Id, row.WorkspaceId, row.WorkstreamId }), row.UpdatedAtUtc, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static void ValidateEmbedding(IReadOnlyList<float> embedding)
    {
        if (embedding.Count is < 1 or > ProjectContextConstants.MaxMemoryEmbeddingDimensions)
            throw new ArgumentException("Embedding dimensions must be between 1 and 8192.", nameof(embedding));
        if (embedding.Any(static value => !float.IsFinite(value)))
            throw new ArgumentException("Embedding values must be finite numbers.", nameof(embedding));
    }

    private static string[] TokenizeMemoryQuery(string query)
    {
        var terms = new List<string>();
        foreach (Match match in Regex.Matches(query, @"[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}\p{IsHangulSyllables}]+|[A-Za-z0-9_]+"))
        {
            var value = match.Value;
            if (Regex.IsMatch(value, @"[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}\p{IsHangulSyllables}]"))
            {
                if (value.Length == 1)
                {
                    terms.Add(value);
                    continue;
                }

                for (var index = 0; index < value.Length - 1; index++)
                    terms.Add(value.Substring(index, 2));
            }
            else if (value.Length >= 2)
            {
                terms.Add(value);
            }
        }

        return terms.Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToArray();
    }

    private static float ComputeCosineSimilarity(IReadOnlyList<float> a, IReadOnlyList<float> b)
    {
        double dot = 0;
        double magA = 0;
        double magB = 0;
        for (var i = 0; i < a.Count; i++)
        {
            dot += (double)a[i] * b[i];
            magA += (double)a[i] * a[i];
            magB += (double)b[i] * b[i];
        }
        if (magA <= 0 || magB <= 0)
            return 0.0f;
        return (float)(dot / (Math.Sqrt(magA) * Math.Sqrt(magB)));
    }

    private static ContextMemoryItem ToContract(ProjectContextMemoryItemRow r) =>
        new(r.Id, r.ProjectId, r.WorkspaceId, r.WorkstreamId, r.Content,
            r.EmbeddingModelKey,
            r.EmbeddingDimensions,
            JsonSerializer.Deserialize<string[]>(r.TagsJson) ?? Array.Empty<string>(),
            r.CreatedAtUtc, r.UpdatedAtUtc);
    
	
}
