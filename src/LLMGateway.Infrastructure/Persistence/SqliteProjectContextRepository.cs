using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core.ProjectContext;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Persistence;

public sealed class SqliteProjectContextRepository : IProjectContextRepository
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
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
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

    public async Task<ContextCheckpoint?> FindCheckpointByIdempotencyKeyAsync(string credentialId, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialId);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        await using var db = new GatewayDbContext(_options);
        var sessionIds = await db.ProjectContextSessions.Where(s => s.CredentialId == credentialId).Select(s => s.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.ProjectContextCheckpoints.AsNoTracking()
            .FirstOrDefaultAsync(r => sessionIds.Contains(r.SessionId) && r.IdempotencyKey == idempotencyKey, cancellationToken)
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

    public async Task<ContextProposal?> FindProposalByIdempotencyKeyAsync(string credentialId, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialId);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        await using var db = new GatewayDbContext(_options);
        var sessionIds = await db.ProjectContextSessions.Where(s => s.CredentialId == credentialId).Select(s => s.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.ProjectContextProposals.AsNoTracking()
            .FirstOrDefaultAsync(r => sessionIds.Contains(r.SessionId) && r.IdempotencyKey == idempotencyKey, cancellationToken)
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
            .Where(r => r.ProjectId == projectId)
            .OrderBy(r => r.CreatedAtUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(ToContract).ToArray();
    }

    public async Task<ContextCredential> CreateCredentialAsync(
        string projectId,
        string name,
        string keyHash,
        IReadOnlyList<string> scopes,
        DateTime? expiresAtUtc = null,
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
            ScopesJson = JsonSerializer.Serialize(scopes ?? Array.Empty<string>()),
            IsActive = true,
            CreatedAtUtc = now,
            ExpiresAtUtc = expiresAtUtc
        };
        db.ProjectContextCredentials.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToContract(row);
    }

    public async Task<bool> RevokeCredentialAsync(string credentialId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProjectContextCredentials.FirstOrDefaultAsync(r => r.Id == credentialId, cancellationToken).ConfigureAwait(false);
        if (row is null) return false;
        row.IsActive = false;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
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
        IReadOnlyList<float> embedding,
        IReadOnlyList<string>? tags = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        ArgumentNullException.ThrowIfNull(embedding);
        if (embedding.Count == 0)
            throw new ArgumentException("Embedding cannot be empty.", nameof(embedding));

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
            TagsJson = JsonSerializer.Serialize(tags ?? Array.Empty<string>()),
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        db.ProjectContextMemories.Add(row);
        await AppendEventInternalAsync(db, projectId, workstreamId, "MemoryStored", row.Id, 1, JsonSerializer.Serialize(row), now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return ToContract(row);
    }

    public async Task<IReadOnlyList<ContextMemorySearchResult>> SearchMemoriesAsync(
        string projectId,
        IReadOnlyList<float> queryEmbedding,
        int limit = 10,
        float minScore = 0.0f,
        string? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentNullException.ThrowIfNull(queryEmbedding);
        if (queryEmbedding.Count == 0)
            return Array.Empty<ContextMemorySearchResult>();

        await using var db = new GatewayDbContext(_options);
        var query = db.ProjectContextMemories.AsNoTracking()
            .Where(r => r.ProjectId == projectId);

        if (!string.IsNullOrEmpty(workspaceId))
        {
            query = query.Where(r => r.WorkspaceId == null ||(r.WorkspaceId == workspaceId));
        }

        var rows = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
        var results = new List<ContextMemorySearchResult>();

        foreach (var row in rows)
        {
            var embedding = JsonSerializer.Deserialize<float[]>(row.EmbeddingJson);
            if (embedding is null || embedding.Length != queryEmbedding.Count)
                continue;

            var score = ComputeCosineSimilarity(queryEmbedding, embedding);
            if (score >= minScore)
            {
                var tags = JsonSerializer.Deserialize<string[]>(row.TagsJson) ?? Array.Empty<string>();
                results.Add(new ContextMemorySearchResult(row.Id, row.Content, score, tags, row.CreatedAtUtc));
            }
        }

        return results.OrderByDescending(s => s.Score).Take(Math.Max(1, limit)).ToArray();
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
            JsonSerializer.Deserialize<float[]>(r.EmbeddingJson) ?? Array.Empty<float>(),
            JsonSerializer.Deserialize<string[]>(r.TagsJson) ?? Array.Empty<string>(),
            r.CreatedAtUtc, r.UpdatedAtUtc);
    
	
}
