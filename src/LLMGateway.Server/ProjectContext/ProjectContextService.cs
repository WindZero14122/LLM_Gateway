using System.Text.Json;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.ProjectContext;

namespace LLMGateway.Server.ProjectContext;

public sealed class ProjectContextService(
    IProjectContextRepository repository,
    IProjectContextEmbedder? embedder = null)
{
    private readonly IProjectContextRepository _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    private readonly IProjectContextEmbedder? _embedder = embedder;
    private static readonly IReadOnlyList<string> BootstrapWorkflow = Array.AsReadOnly(new[]
    {
        "Before editing, read each RequiredDocuments entry with project_document_read (follow NextPageToken). Follow the core standards and continue the active focus; ask before changing scope.",
        "At handoff, call project_checkpoint_append with this SessionId, a fresh idempotency key, verified progress, blockers and next steps.",
        "Use project_memory_store with scope=project and the development-standard tag only for approved, durable standards. Propose changes to official documents or objectives with project_change_propose. Never store secrets."
    });

    public async Task<(ProjectContextOpenResponse? Response, ProjectContextError? Error)> OpenAsync(
        ContextCredential credential,
        ProjectContextOpenRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(request);

        if (!CanReadContext(credential))
            return (null, new ProjectContextError(ProjectContextErrorCodes.AccessDenied, "Credential lacks context.read scope."));

        var hasWorkspaceId = !string.IsNullOrWhiteSpace(request.WorkspaceId);
        var hasWorkspacePath = !string.IsNullOrWhiteSpace(request.WorkspacePath);
        if (hasWorkspaceId == hasWorkspacePath)
            return (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "Pass exactly one of workspaceId or workspacePath (the absolute registered workspace root)."));

        ContextWorkspace? workspace;
        if (hasWorkspaceId)
        {
            workspace = await _repository.GetWorkspaceAsync(request.WorkspaceId!, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            string normalizedPath;
            try
            {
                if (!Path.IsPathFullyQualified(request.WorkspacePath!))
                    return (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "workspacePath must be absolute."));
                normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.WorkspacePath!)).ToUpperInvariant();
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "workspacePath is invalid."));
            }

            var projectWorkspaces = await _repository.ListWorkspacesAsync(credential.ProjectId, cancellationToken).ConfigureAwait(false);
            var matches = projectWorkspaces.Where(w => w.IsActive && w.NormalizedRootPath == normalizedPath).Take(2).ToArray();
            if (matches.Length > 1)
                return (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "More than one registered workspace matches this path. Pass workspaceId."));
            workspace = matches.SingleOrDefault();
        }
        if (workspace is null || !workspace.IsActive)
            return (null, new ProjectContextError(ProjectContextErrorCodes.WorkspaceNotRegistered, "Workspace is not registered or is inactive."));

        if (workspace.ProjectId != credential.ProjectId)
            return (null, new ProjectContextError(ProjectContextErrorCodes.ScopeMismatch, "Workspace does not belong to the authorized project."));

        var project = await _repository.GetProjectAsync(credential.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project is null || project.IsArchived)
            return (null, new ProjectContextError(ProjectContextErrorCodes.AccessDenied, "Project not found or archived."));

        var workstreams = await _repository.ListWorkstreamsAsync(project.Id, activeOnly: true, cancellationToken).ConfigureAwait(false);

        ContextWorkstream? activeWorkstream = null;
        IReadOnlyList<WorkstreamCandidate>? availableCandidates = null;
        var warnings = new List<string>();

        if (!string.IsNullOrWhiteSpace(request.WorkstreamId))
        {
            activeWorkstream = workstreams.FirstOrDefault(w => w.Id == request.WorkstreamId);
            if (activeWorkstream is null)
                return (null, new ProjectContextError(ProjectContextErrorCodes.ScopeMismatch, $"Specified workstream {request.WorkstreamId} not found in project."));
        }
        else
        {
            activeWorkstream = workstreams.FirstOrDefault(w => w.Id == project.DefaultWorkstreamId);
            var candidates = workstreams.Where(w => w.WorkspaceId == workspace.Id).ToArray();
            if (candidates.Length == 0)
                candidates = workstreams.Where(w => w.WorkspaceId is null).ToArray();
            if (activeWorkstream is null && candidates.Length == 1)
                activeWorkstream = candidates[0];
            else if (activeWorkstream is null && candidates.Length > 1)
            {
                availableCandidates = candidates.Select(ToCandidate).ToList();
                return BoundOpenResponse(new ProjectContextOpenResponse(
                    ProjectContextConstants.CurrentSchemaVersion,
                    string.Empty,
                    project.Id,
                    project.Name,
                    project.Revision,
                    workspace.Id,
                    null, null, null, null,
                    Array.Empty<RequiredDocumentItem>(),
                    null,
                    new GitObservedState(false, null, null, false),
                    0,
                    ["Multiple active workstreams exist for this workspace. Please select one explicitly."],
                    availableCandidates,
                    Ready: false));
            }
        }

        var resolvedWorkstreamId = activeWorkstream?.Id;
        var clientSessionKey = string.IsNullOrWhiteSpace(request.ClientSessionKey) ? Guid.NewGuid().ToString("N") : request.ClientSessionKey;
        var session = await _repository.FindSessionByClientKeyAsync(credential.Id, clientSessionKey, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            session = await _repository.CreateSessionAsync(
                project.Id,
                workspace.Id,
                resolvedWorkstreamId,
                credential.Id,
                clientSessionKey,
                request.HarnessName ?? "generic",
                ProjectContextConstants.CurrentSchemaVersion,
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (session.WorkspaceId != workspace.Id || session.WorkstreamId != resolvedWorkstreamId)
                return (null, new ProjectContextError(ProjectContextErrorCodes.ScopeMismatch, "ClientSessionKey is already bound to another workspace or workstream; omit it to open a new session."));
            await _repository.TouchSessionAsync(session.Id, cancellationToken).ConfigureAwait(false);
        }

        var gitState = await ProjectWorkspaceInspector.InspectGitStateAsync(workspace.RootPath, cancellationToken).ConfigureAwait(false);

        var allDocs = await _repository.ListDocumentsAsync(project.Id, activeOnly: true, cancellationToken).ConfigureAwait(false);
        var requiredDocs = new List<RequiredDocumentItem>();

        var phase = request.Phase ?? activeWorkstream?.Phase;

        foreach (var doc in allDocs)
        {
            if (!ProjectDocumentPolicy.IsAllowedForExposure(doc))
                continue;

            if (ProjectContextPolicies.MatchesDocument(doc, phase, request.ModuleTags, request.TargetPaths, out var matchReason))
            {
                var sha256 = string.Empty;
                if (doc.SourceKind == DocumentSourceKind.RepositoryFile && !string.IsNullOrWhiteSpace(doc.RelativePath))
                {
                    var hash = await ProjectDocumentReader.HashRepositoryDocumentAsync(
                        workspace.RootPath, doc.RelativePath, cancellationToken).ConfigureAwait(false);
                    if (hash.Success)
                        sha256 = hash.ContentSha256;
                    else
                        warnings.Add($"Could not calculate hash for document file: {doc.RelativePath} ({hash.ErrorCode})");
                }
                else if (doc.SourceKind == DocumentSourceKind.GatewayText && !string.IsNullOrWhiteSpace(doc.TextRevisionId))
                {
                    var content = await _repository.GetGatewayTextRevisionAsync(doc.TextRevisionId, cancellationToken).ConfigureAwait(false);
                    if (content is not null)
                    {
                        var hash = ProjectDocumentReader.HashGatewayTextDocument(content);
                        if (hash.Success)
                            sha256 = hash.ContentSha256;
                        else
                            warnings.Add($"Could not calculate hash for gateway text document {doc.Id} ({hash.ErrorCode})");
                    }
                }

                requiredDocs.Add(new RequiredDocumentItem(
                    doc.Id,
                    doc.Title,
                    doc.SourceKind,
                    doc.RelativePath,
                    doc.ReadMode,
                    doc.Revision,
                    sha256,
                    matchReason));
            }
        }

        var latestCheckpoint = await _repository.GetLatestCheckpointAsync(project.Id, resolvedWorkstreamId, cancellationToken).ConfigureAwait(false);
        if (resolvedWorkstreamId is null && latestCheckpoint?.WorkstreamId is not null)
            latestCheckpoint = null;
        var standards = await _repository.ListCoreStandardsAsync(project.Id, cancellationToken).ConfigureAwait(false);
        var latestCursor = await _repository.GetLatestEventCursorAsync(project.Id, cancellationToken).ConfigureAwait(false);
        var bootstrap = new ProjectContextBootstrap(standards,
            new ProjectContextFocus(resolvedWorkstreamId, Preview(activeWorkstream?.Title, 160),
                Preview(activeWorkstream?.Objective, 512), Preview(activeWorkstream?.Phase, 80),
                latestCheckpoint?.Id, Preview(latestCheckpoint?.Payload.Summary, 512), latestCheckpoint?.CreatedAtUtc),
            BootstrapWorkflow);

        var response = new ProjectContextOpenResponse(
            ProjectContextConstants.CurrentSchemaVersion,
            session.Id,
            project.Id,
            project.Name,
            project.Revision,
            workspace.Id,
            activeWorkstream?.Id,
            activeWorkstream?.Title,
            activeWorkstream?.Revision,
            activeWorkstream?.ConfirmedPlan,
            requiredDocs,
            latestCheckpoint?.Payload,
            gitState,
            latestCursor,
            warnings,
            availableCandidates,
            Ready: true,
            Bootstrap: bootstrap);

        return BoundOpenResponse(response);
    }

    private static bool CanReadContext(ContextCredential credential) =>
        credential.Scopes.Contains(ProjectContextScopes.ContextRead) || credential.Scopes.Contains("context:read") || credential.Scopes.Contains("*");

    private static string? Preview(string? value, int limit)
    {
        if (value is null || value.Length <= limit)
            return value;
        var end = char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit;
        return value[..end] + "...";
    }

    private static (ProjectContextOpenResponse?, ProjectContextError?) BoundOpenResponse(ProjectContextOpenResponse response)
    {
        static bool Fits(ProjectContextOpenResponse value) =>
            JsonSerializer.SerializeToUtf8Bytes(value).Length <= ProjectContextConstants.MaxOpenContextBudgetBytes;

        if (Fits(response))
            return (response, null);

        var checkpoint = response.LatestCheckpoint;
        response = response with
        {
            ConfirmedPlan = Preview(response.ConfirmedPlan, 512),
            LatestCheckpoint = checkpoint is null ? null : new CheckpointPayload(
                Preview(checkpoint.Summary, 512)!, [], [], [],
                checkpoint.NextSteps.Take(3).Select(step => Preview(step, 160)!).ToArray(), [], [], null),
            Warnings = response.Warnings.Take(4).Select(warning => Preview(warning, 160)!)
                .Append("Context exceeded the startup budget; optional details were shortened. RequiredDocuments are complete.").ToArray()
        };
        return Fits(response)
            ? (response, null)
            : (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "Required context exceeds the startup budget. Select a workstream or narrow applicable documents for this task."));
    }

    public async Task<(ProjectDocumentReadResponse? Response, ProjectContextError? Error)> ReadDocumentAsync(
        ContextCredential credential,
        ProjectDocumentReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.SessionId))
            return (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "SessionId is required."));
        if (string.IsNullOrWhiteSpace(request.DocumentId))
            return (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "DocumentId is required."));

        var session = await _repository.GetSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
        if (session is null)
            return (null, new ProjectContextError(ProjectContextErrorCodes.SessionNotFound, "Session not found."));

        if (session.CredentialId != credential.Id || session.ProjectId != credential.ProjectId)
            return (null, new ProjectContextError(ProjectContextErrorCodes.AccessDenied, "Session does not match caller credential."));

        var workspace = await _repository.GetWorkspaceAsync(session.WorkspaceId, cancellationToken).ConfigureAwait(false);
        if (workspace is null || !workspace.IsActive)
            return (null, new ProjectContextError(ProjectContextErrorCodes.WorkspaceNotRegistered, "Workspace is invalid or inactive."));

        var doc = await _repository.GetDocumentAsync(request.DocumentId, cancellationToken).ConfigureAwait(false);
        if (doc is null || doc.IsArchived || doc.ProjectId != credential.ProjectId)
            return (null, new ProjectContextError(ProjectContextErrorCodes.DocumentUnavailable, "Document not found in project or is archived."));
        if (!ProjectDocumentPolicy.IsAllowedForExposure(doc))
            return (null, new ProjectContextError(ProjectContextErrorCodes.AccessDenied, "Document path is excluded by project document policy."));

        await _repository.TouchSessionAsync(session.Id, cancellationToken).ConfigureAwait(false);

        if (doc.SourceKind == DocumentSourceKind.RepositoryFile)
        {
            if (string.IsNullOrWhiteSpace(doc.RelativePath))
                return (null, new ProjectContextError(ProjectContextErrorCodes.DocumentUnavailable, "Document path is not specified."));

            var read = await ProjectDocumentReader.ReadRepositoryDocumentAsync(
                workspace.RootPath, doc.RelativePath, request.PageToken, cancellationToken).ConfigureAwait(false);

            if (!read.Success)
                return (null, new ProjectContextError(read.ErrorCode ?? ProjectContextErrorCodes.DocumentUnavailable, read.ErrorMessage ?? "Document read failed."));

            return (new ProjectDocumentReadResponse(
                ProjectContextConstants.CurrentSchemaVersion,
                doc.Id,
                doc.Title,
                doc.SourceKind,
                doc.RelativePath,
                doc.Revision,
                read.ContentSha256,
                read.PageIndex,
                read.TotalBytes,
                read.Content,
                read.IsComplete,
                read.NextPageToken), null);
        }
        else
        {
            var content = string.Empty;
            if (!string.IsNullOrWhiteSpace(doc.TextRevisionId))
            {
                content = await _repository.GetGatewayTextRevisionAsync(doc.TextRevisionId, cancellationToken).ConfigureAwait(false) ?? string.Empty;
            }

            var read = ProjectDocumentReader.ReadGatewayTextDocument(content, doc.Revision, request.PageToken);
            if (!read.Success)
                return (null, new ProjectContextError(read.ErrorCode ?? ProjectContextErrorCodes.DocumentUnavailable, read.ErrorMessage ?? "Document read failed."));

            return (new ProjectDocumentReadResponse(
                ProjectContextConstants.CurrentSchemaVersion,
                doc.Id,
                doc.Title,
                doc.SourceKind,
                null,
                doc.Revision,
                read.ContentSha256,
                read.PageIndex,
                read.TotalBytes,
                read.Content,
                read.IsComplete,
                read.NextPageToken), null);
        }
    }

    public async Task<(ProjectContextChangesResponse? Response, ProjectContextError? Error)> GetChangesAsync(
        ContextCredential credential,
        ProjectContextChangesRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.SessionId))
            return (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "SessionId is required."));

        var session = await _repository.GetSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
        if (session is null)
            return (null, new ProjectContextError(ProjectContextErrorCodes.SessionNotFound, "Session not found."));

        if (session.CredentialId != credential.Id || session.ProjectId != credential.ProjectId)
            return (null, new ProjectContextError(ProjectContextErrorCodes.AccessDenied, "Session does not match caller credential."));

        var workspace = await _repository.GetWorkspaceAsync(session.WorkspaceId, cancellationToken).ConfigureAwait(false);
        if (workspace is null || !workspace.IsActive)
            return (null, new ProjectContextError(ProjectContextErrorCodes.WorkspaceNotRegistered, "Workspace is invalid or inactive."));

        var project = await _repository.GetProjectAsync(credential.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project is null)
            return (null, new ProjectContextError(ProjectContextErrorCodes.AccessDenied, "Project not found."));

        ContextWorkstream? workstream = null;
        if (!string.IsNullOrWhiteSpace(session.WorkstreamId))
        {
            workstream = await _repository.GetWorkstreamAsync(session.WorkstreamId, cancellationToken).ConfigureAwait(false);
        }

        await _repository.TouchSessionAsync(session.Id, cancellationToken).ConfigureAwait(false);

        var limit = Math.Clamp(request.Limit, 1, 100);
        var events = await _repository.GetEventsAsync(project.Id, request.AfterCursor, limit + 1, cancellationToken).ConfigureAwait(false);

        var hasMore = events.Count > limit;
        var resultEvents = events.Take(limit).ToList();
        var nextCursor = resultEvents.Count > 0 ? resultEvents[^1].Cursor : request.AfterCursor;

        var changedDocs = new List<DocumentChangedItem>();
        var visibleEvents = new List<ContextEvent>(resultEvents.Count);
        foreach (var evt in resultEvents)
        {
            if (evt.EventType is not ("DocumentCreated" or "DocumentUpdated" or "DocumentArchived"))
            {
                visibleEvents.Add(evt);
                continue;
            }

            var doc = await _repository.GetDocumentAsync(evt.EntityId, cancellationToken).ConfigureAwait(false);
            if (doc is null || !ProjectDocumentPolicy.IsAllowedForExposure(doc) || !IsDocumentEventPayloadAllowed(evt.PayloadJson))
                continue;

            visibleEvents.Add(evt);
            if (!doc.IsArchived)
            {
                var sha256 = string.Empty;
                if (doc.SourceKind == DocumentSourceKind.RepositoryFile && !string.IsNullOrWhiteSpace(doc.RelativePath))
                {
                    var hash = await ProjectDocumentReader.HashRepositoryDocumentAsync(
                        workspace.RootPath, doc.RelativePath, cancellationToken).ConfigureAwait(false);
                    if (hash.Success)
                        sha256 = hash.ContentSha256;
                }
                else if (doc.SourceKind == DocumentSourceKind.GatewayText && !string.IsNullOrWhiteSpace(doc.TextRevisionId))
                {
                    var content = await _repository.GetGatewayTextRevisionAsync(doc.TextRevisionId, cancellationToken).ConfigureAwait(false);
                    if (content is not null)
                    {
                        var hash = ProjectDocumentReader.HashGatewayTextDocument(content);
                        if (hash.Success)
                            sha256 = hash.ContentSha256;
                    }
                }

                changedDocs.Add(new DocumentChangedItem(
                    doc.Id,
                    doc.Title,
                    doc.Revision - 1,
                    doc.Revision,
                    sha256));
            }
        }

        var response = new ProjectContextChangesResponse(
            ProjectContextConstants.CurrentSchemaVersion,
            nextCursor,
            hasMore,
            visibleEvents,
            changedDocs,
            project.Revision,
            workstream?.Revision);

        return (response, null);
    }

    private static bool IsDocumentEventPayloadAllowed(string payloadJson)
    {
        try
        {
            using var payload = JsonDocument.Parse(payloadJson);
            var root = payload.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !TryGetPropertyIgnoreCase(root, "SourceKind", out var sourceKind) ||
                !TryGetPropertyIgnoreCase(root, "RelativePath", out var relativePath))
            {
                return false;
            }

            DocumentSourceKind parsedSourceKind;
            if (sourceKind.ValueKind == JsonValueKind.Number && sourceKind.TryGetInt32(out var numericSourceKind))
            {
                parsedSourceKind = (DocumentSourceKind)numericSourceKind;
            }
            else if (sourceKind.ValueKind == JsonValueKind.String &&
                     Enum.TryParse(sourceKind.GetString(), true, out parsedSourceKind))
            {
            }
            else
            {
                return false;
            }

            if (parsedSourceKind is not (DocumentSourceKind.RepositoryFile or DocumentSourceKind.GatewayText))
                return false;

            if (relativePath.ValueKind == JsonValueKind.Null && parsedSourceKind == DocumentSourceKind.GatewayText)
                return true;

            return relativePath.ValueKind == JsonValueKind.String &&
                   !ProjectDocumentPolicy.IsSensitiveRepositoryPath(relativePath.GetString());
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string propertyName, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    public async Task<(ProjectCheckpointAppendResponse? Response, ProjectContextError? Error)> AppendCheckpointAsync(
        ContextCredential credential,
        ProjectCheckpointAppendRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(request);

        if (!credential.Scopes.Contains("checkpoint.append") && !credential.Scopes.Contains("*") && !credential.Scopes.Contains("context:write"))
            return (null, new ProjectContextError(ProjectContextErrorCodes.AccessDenied, "Credential lacks checkpoint.append scope."));

        if (string.IsNullOrWhiteSpace(request.SessionId))
            return (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "SessionId is required."));
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
            return (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "IdempotencyKey is required."));
        if (request.Payload is null)
            return (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "Payload is required."));

        var session = await _repository.GetSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
        if (session is null)
            return (null, new ProjectContextError(ProjectContextErrorCodes.SessionNotFound, "Session not found."));

        if (session.CredentialId != credential.Id || session.ProjectId != credential.ProjectId)
            return (null, new ProjectContextError(ProjectContextErrorCodes.AccessDenied, "Session does not match caller credential."));

        await _repository.TouchSessionAsync(session.Id, cancellationToken).ConfigureAwait(false);

        // Sanitize payload evidence to AgentReported
        var sanitizedEvidence = (request.Payload.Evidence ?? Array.Empty<CheckpointEvidence>())
            .Select(e => new CheckpointEvidence(
                e.Kind,
                e.Status,
                e.WorkspaceId ?? session.WorkspaceId,
                e.CommitSha,
                e.CommandSummary,
                e.ArtifactReference,
                EvidenceOrigin.AgentReported))
            .ToList();

        var sanitizedPayload = new CheckpointPayload(
            request.Payload.Summary ?? string.Empty,
            request.Payload.Completed ?? Array.Empty<string>(),
            request.Payload.Remaining ?? Array.Empty<string>(),
            request.Payload.Blockers ?? Array.Empty<string>(),
            request.Payload.NextSteps ?? Array.Empty<string>(),
            request.Payload.ChangedPaths ?? Array.Empty<string>(),
            sanitizedEvidence,
            request.Payload.ReportedGitState);

        var existing = await _repository.FindCheckpointByIdempotencyKeyAsync(credential.ProjectId, credential.Id, request.IdempotencyKey, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            var cursor = await _repository.GetLatestEventCursorAsync(credential.ProjectId, cancellationToken).ConfigureAwait(false);
            return (new ProjectCheckpointAppendResponse(
                ProjectContextConstants.CurrentSchemaVersion,
                existing.Id,
                existing.CreatedAtUtc,
                cursor), null);
        }

        var latestCheckpoint = await _repository.GetLatestCheckpointAsync(credential.ProjectId, session.WorkstreamId, cancellationToken).ConfigureAwait(false);

        var checkpoint = await _repository.AppendCheckpointAsync(
            credential.ProjectId,
            session.WorkstreamId,
            session.Id,
            request.IdempotencyKey,
            sanitizedPayload,
            latestCheckpoint?.Id,
            cancellationToken).ConfigureAwait(false);

        var latestCursor = await _repository.GetLatestEventCursorAsync(credential.ProjectId, cancellationToken).ConfigureAwait(false);

        return (new ProjectCheckpointAppendResponse(
            ProjectContextConstants.CurrentSchemaVersion,
            checkpoint.Id,
            checkpoint.CreatedAtUtc,
            latestCursor), null);
    }

    public async Task<(ProjectChangeProposeResponse? Response, ProjectContextError? Error)> ProposeChangeAsync(
        ContextCredential credential,
        ProjectChangeProposeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(request);

        if (!credential.Scopes.Contains("proposal.create") && !credential.Scopes.Contains("*") && !credential.Scopes.Contains("context:write"))
            return (null, new ProjectContextError(ProjectContextErrorCodes.AccessDenied, "Credential lacks proposal.create scope."));

        if (string.IsNullOrWhiteSpace(request.SessionId))
            return (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "SessionId is required."));
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
            return (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "IdempotencyKey is required."));

        var session = await _repository.GetSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
        if (session is null)
            return (null, new ProjectContextError(ProjectContextErrorCodes.SessionNotFound, "Session not found."));

        if (session.CredentialId != credential.Id || session.ProjectId != credential.ProjectId)
            return (null, new ProjectContextError(ProjectContextErrorCodes.AccessDenied, "Session does not match caller credential."));

        await _repository.TouchSessionAsync(session.Id, cancellationToken).ConfigureAwait(false);

        var existing = await _repository.FindProposalByIdempotencyKeyAsync(credential.ProjectId, credential.Id, request.IdempotencyKey, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            var currentRev = await GetCurrentEntityRevisionAsync(credential.ProjectId, existing.TargetKind, existing.TargetId, cancellationToken).ConfigureAwait(false);
            return (new ProjectChangeProposeResponse(
                ProjectContextConstants.CurrentSchemaVersion,
                existing.Id,
                existing.Status,
                currentRev,
                existing.CreatedAtUtc), null);
        }

        var currentTargetRevision = await GetCurrentEntityRevisionAsync(credential.ProjectId, request.TargetKind, request.TargetId, cancellationToken).ConfigureAwait(false);
        if (currentTargetRevision != request.ExpectedRevision)
        {
            return (null, new ProjectContextError(
                ProjectContextErrorCodes.RevisionConflict,
                $"Revision conflict: expected {request.ExpectedRevision}, current target revision is {currentTargetRevision}."));
        }

        var proposal = await _repository.CreateProposalAsync(
            credential.ProjectId,
            session.WorkstreamId,
            session.Id,
            request.IdempotencyKey,
            request.TargetKind,
            request.TargetId,
            request.ExpectedRevision,
            request.ProposedPayloadJson,
            request.Justification,
            cancellationToken).ConfigureAwait(false);

        return (new ProjectChangeProposeResponse(
            ProjectContextConstants.CurrentSchemaVersion,
            proposal.Id,
            proposal.Status,
            currentTargetRevision,
            proposal.CreatedAtUtc), null);
    }

    private async Task<int> GetCurrentEntityRevisionAsync(string projectId, ProposalTargetKind targetKind, string? targetId, CancellationToken cancellationToken)
    {
        switch (targetKind)
        {
            case ProposalTargetKind.Project:
                var project = await _repository.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false);
                return project?.Revision ?? 0;
            case ProposalTargetKind.Workstream:
                if (string.IsNullOrWhiteSpace(targetId)) return 0;
                var stream = await _repository.GetWorkstreamAsync(targetId, cancellationToken).ConfigureAwait(false);
                return stream?.Revision ?? 0;
            case ProposalTargetKind.Document:
                if (string.IsNullOrWhiteSpace(targetId)) return 0;
                var doc = await _repository.GetDocumentAsync(targetId, cancellationToken).ConfigureAwait(false);
                return doc?.Revision ?? 0;
            default:
                return 0;
        }
    }

    private static WorkstreamCandidate ToCandidate(ContextWorkstream w) =>
        new(w.Id, w.Title, w.Objective, w.Phase, w.TargetBranch, w.Revision);

    public async Task<(ContextMemoryStoreResponse? Response, ProjectContextError? Error)> StoreMemoryAsync(
        ContextCredential credential,
        string sessionId,
        string content,
        string[]? tags = null,
        CancellationToken cancellationToken = default,
        string scope = "workspace")
    {
        if (!credential.Scopes.Contains(ProjectContextScopes.MemoryStore) &&
            !credential.Scopes.Contains(ProjectContextScopes.CheckpointAppend) &&
            !credential.Scopes.Contains("*") && !credential.Scopes.Contains("context:write"))
            return (null, new ProjectContextError(ProjectContextErrorCodes.AccessDenied, "Credential lacks memory.store scope."));

        if (string.IsNullOrWhiteSpace(sessionId))
            return (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "SessionId is required."));
        if (scope is not ("project" or "workspace"))
            return (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "Memory scope must be project or workspace."));

        if (string.IsNullOrWhiteSpace(content) || System.Text.Encoding.UTF8.GetByteCount(content) > ProjectContextConstants.MaxMemoryContentBytes)
            return (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "Content is required and must be at most 16 KiB in UTF-8."));
        if (tags is { Length: > ProjectContextConstants.MaxMemoryTags } ||
            tags?.Any(static tag => tag is not null && tag.Trim().Length > ProjectContextConstants.MaxMemoryTagLength) == true)
            return (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "Memory tags are limited to 32 values of at most 64 characters."));

        var session = await _repository.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null)
            return (null, new ProjectContextError(ProjectContextErrorCodes.SessionNotFound, "Session not found."));

        if (session.ProjectId != credential.ProjectId || session.CredentialId != credential.Id)
            return (null, new ProjectContextError(ProjectContextErrorCodes.AccessDenied, "Session does not match caller credential."));

        float[]? embedding = null;
        string? modelKey = null;
        string? warning = null;
        if (_embedder is not null)
        {
            try
            {
                (embedding, modelKey, warning) = await _embedder.GenerateAsync(content, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                warning = ProjectContextErrorCodes.EmbeddingFailed;
            }
        }
        else
        {
            warning = ProjectContextErrorCodes.EmbeddingModelUnavailable;
        }

        var item = await _repository.StoreMemoryAsync(
            credential.ProjectId,
            scope == "project" ? null : session.WorkspaceId,
            scope == "project" ? null : session.WorkstreamId,
            content,
            modelKey,
            embedding,
            tags,
            cancellationToken).ConfigureAwait(false);

        return (new ContextMemoryStoreResponse(
            ProjectContextConstants.CurrentSchemaVersion,
            item.Id,
            item.CreatedAtUtc,
            item.EmbeddingDimensions > 0,
            warning), null);
    }

    public async Task<(ContextMemorySearchResponse? Response, ProjectContextError? Error)> SearchMemoriesAsync(
        ContextCredential credential,
        string sessionId,
        string queryText,
        int limit = 10,
        float minScore = 0.0f,
        bool restrictToWorkspace = false,
        CancellationToken cancellationToken = default)
    {
        if (!credential.Scopes.Contains(ProjectContextScopes.MemoryRead) &&
            !credential.Scopes.Contains(ProjectContextScopes.ContextRead) &&
            !credential.Scopes.Contains("*") && !credential.Scopes.Contains("context:read"))
            return (null, new ProjectContextError(ProjectContextErrorCodes.AccessDenied, "Credential lacks memory.read scope."));

        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(queryText) ||
            System.Text.Encoding.UTF8.GetByteCount(queryText) > ProjectContextConstants.MaxMemoryContentBytes)
            return (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "SessionId and a query of at most 16 KiB are required."));

        var session = await _repository.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null)
            return (null, new ProjectContextError(ProjectContextErrorCodes.SessionNotFound, "Session not found."));
        if (session.ProjectId != credential.ProjectId || session.CredentialId != credential.Id)
            return (null, new ProjectContextError(ProjectContextErrorCodes.AccessDenied, "Session does not match caller credential."));

        var workspaceId = restrictToWorkspace ? session.WorkspaceId : null;
        string? warning = null;
        if (_embedder is not null)
        {
            try
            {
                var (queryEmbedding, modelKey, embeddingWarning) = await _embedder.GenerateAsync(queryText, cancellationToken).ConfigureAwait(false);
                warning = embeddingWarning;
                if (queryEmbedding is { Length: > 0 } && !string.IsNullOrWhiteSpace(modelKey))
                {
                    var vectorResults = await _repository.SearchMemoriesAsync(
                        credential.ProjectId,
                        modelKey,
                        queryEmbedding,
                        limit,
                        Math.Clamp(minScore, -1.0f, 1.0f),
                        workspaceId,
                        cancellationToken).ConfigureAwait(false);
                    if (vectorResults.Count > 0)
                    {
                        return (new ContextMemorySearchResponse(
                            ProjectContextConstants.CurrentSchemaVersion,
                            "vector",
                            vectorResults), null);
                    }
                }
                else
                {
                    warning ??= ProjectContextErrorCodes.EmbeddingModelUnavailable;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                warning = ProjectContextErrorCodes.EmbeddingFailed;
            }
        }
        else
        {
            warning = ProjectContextErrorCodes.EmbeddingModelUnavailable;
        }

        var keywordResults = await _repository.SearchMemoriesByTextAsync(
            credential.ProjectId,
            queryText,
            limit,
            Math.Clamp(minScore, 0.0f, 1.0f),
            workspaceId,
            cancellationToken).ConfigureAwait(false);
        return (new ContextMemorySearchResponse(
            ProjectContextConstants.CurrentSchemaVersion,
            "keyword",
            keywordResults,
            warning), null);
    }

    public async Task<(bool Response, ProjectContextError? Error)> ForgetMemoryAsync(
        ContextCredential credential,
        string sessionId,
        string memoryId,
        CancellationToken cancellationToken = default)
    {
        if (!credential.Scopes.Contains(ProjectContextScopes.MemoryStore) &&
            !credential.Scopes.Contains(ProjectContextScopes.CheckpointAppend) &&
            !credential.Scopes.Contains("*") && !credential.Scopes.Contains("context:write"))
            return (false, new ProjectContextError(ProjectContextErrorCodes.AccessDenied, "Credential lacks memory.store scope."));
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(memoryId))
            return (false, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "SessionId and MemoryId are required."));

        var session = await _repository.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null)
            return (false, new ProjectContextError(ProjectContextErrorCodes.SessionNotFound, "Session not found."));
        if (session.ProjectId != credential.ProjectId || session.CredentialId != credential.Id)
            return (false, new ProjectContextError(ProjectContextErrorCodes.AccessDenied, "Session does not match caller credential."));

        var archived = await _repository.ForgetMemoryAsync(credential.ProjectId, memoryId, cancellationToken).ConfigureAwait(false);
        return archived
            ? (true, null)
            : (false, new ProjectContextError(ProjectContextErrorCodes.MemoryNotFound, "Memory was not found in this project."));
    }

}
