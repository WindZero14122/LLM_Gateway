using System.Security.Cryptography;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.ProjectContext;
using LLMGateway.Server.Mcp;
using LLMGateway.Server.ProjectContext;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LLMGateway.Tests;

public sealed class ProjectContextUnitTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<GatewayDbContext> _dbOptions;
    private readonly SqliteProjectContextRepository _repository;
    private readonly ProjectContextCredentialService _credentialService;
    private readonly string _tempWorkspaceDir;

    public ProjectContextUnitTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _dbOptions = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite(_connection)
            .Options;

        using (var db = new GatewayDbContext(_dbOptions))
        {
            db.Database.EnsureCreated();
        }

        _repository = new SqliteProjectContextRepository(_dbOptions);
        _credentialService = new ProjectContextCredentialService();
        _tempWorkspaceDir = Path.Combine(Path.GetTempPath(), "LLMGateway.ContextTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempWorkspaceDir);
    }

    [Fact]
    public void CredentialService_Generates_Valid_Key_And_Hash()
    {
        var (rawKey, keyHash) = _credentialService.GenerateCredential();

        Assert.StartsWith(ProjectContextConstants.ProjectCredentialPrefix, rawKey);
        Assert.Equal(64, keyHash.Length); // 32 bytes hex
        Assert.True(ProjectContextCredentialService.VerifyCredential(rawKey, keyHash));
        Assert.False(ProjectContextCredentialService.VerifyCredential(rawKey + "tampered", keyHash));
    }

    [Fact]
    public void Policies_MatchesDocument_Handles_Always_Conditional_And_Reference()
    {
        var alwaysDoc = new ContextDocument(
            "doc-1", "proj-1", "Rules", DocumentSourceKind.RepositoryFile, "AGENTS.md", null,
            DocumentReadMode.Always, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
            1, false, DateTime.UtcNow, DateTime.UtcNow);

        Assert.True(ProjectContextPolicies.MatchesDocument(alwaysDoc, "Execution", null, null, out var reason));
        Assert.Equal("AlwaysRequired", reason);

        var refDoc = new ContextDocument(
            "doc-2", "proj-1", "Ref", DocumentSourceKind.RepositoryFile, "README.md", null,
            DocumentReadMode.Reference, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
            1, false, DateTime.UtcNow, DateTime.UtcNow);

        Assert.False(ProjectContextPolicies.MatchesDocument(refDoc, "Execution", null, null, out _));

        var condDoc = new ContextDocument(
            "doc-3", "proj-1", "Auth Spec", DocumentSourceKind.RepositoryFile, "docs/auth.md", null,
            DocumentReadMode.Conditional,
            new[] { "Execution" },
            new[] { "auth" },
            new[] { "src/auth" },
            1, false, DateTime.UtcNow, DateTime.UtcNow);

        // All dimensions non-empty must match
        Assert.False(ProjectContextPolicies.MatchesDocument(condDoc, "Planning", new[] { "auth" }, new[] { "src/auth/token.cs" }, out _));
        Assert.False(ProjectContextPolicies.MatchesDocument(condDoc, "Execution", new[] { "ui" }, new[] { "src/auth/token.cs" }, out _));
        Assert.False(ProjectContextPolicies.MatchesDocument(condDoc, "Execution", new[] { "auth" }, new[] { "src/ui/button.cs" }, out _));

        Assert.True(ProjectContextPolicies.MatchesDocument(condDoc, "Execution", new[] { "auth" }, new[] { "src/auth/token.cs" }, out var condReason));
        Assert.Equal("MatchedTaskContext", condReason);
    }

    [Fact]
    public void Embedding_model_policy_requires_an_enabled_direct_openai_compatible_embedding_model()
    {
        var provider = new Provider("provider", "Embedding Provider", "https://embedding.example.test/v1");
        var model = new ProviderModel("embedding-model", provider.Id, "text-embedding-model", modelTypes: [ModelType.Embedding]);
        var exposed = ExposedModel.Direct("Embedding Provider/Embedding", "Embedding", new DirectModelMapping(model.Id, true));
        Assert.True(ProjectContextPolicies.CanGenerateEmbeddings(exposed, model, provider));

        var textModel = new ProviderModel("text-model", provider.Id, "chat-model");
        var textExposed = ExposedModel.Direct("Embedding Provider/Text", "Text", new DirectModelMapping(textModel.Id, true));
        Assert.False(ProjectContextPolicies.CanGenerateEmbeddings(textExposed, textModel, provider));

        var oauthProvider = new Provider("oauth", "OAuth Provider", "", ProviderKind.CodexOAuth);
        var oauthModel = new ProviderModel("oauth-model", oauthProvider.Id, "embed", modelTypes: [ModelType.Embedding]);
        var oauthExposed = ExposedModel.Direct("OAuth/Embedding", "Embedding", new DirectModelMapping(oauthModel.Id, true));
        Assert.False(ProjectContextPolicies.CanGenerateEmbeddings(oauthExposed, oauthModel, oauthProvider));
    }

    [Fact]
    public async Task Repository_Lifecycle_Project_Workspace_Workstream_And_Documents()
    {
        var project = await _repository.CreateProjectAsync("GatewayProject");
        Assert.NotNull(project.Id);
        Assert.Equal("GatewayProject", project.Name);
        Assert.Equal(1, project.Revision);

        var workspace = await _repository.RegisterWorkspaceAsync(project.Id, "Machine1", _tempWorkspaceDir);
        Assert.NotNull(workspace.Id);
        Assert.Equal(project.Id, workspace.ProjectId);

        var foundWs = await _repository.FindWorkspaceByPathAsync(_tempWorkspaceDir);
        Assert.NotNull(foundWs);
        Assert.Equal(workspace.Id, foundWs.Id);

        var workstream = await _repository.CreateWorkstreamAsync(
            project.Id,
            "Core Pipeline",
            "Build core memory pipeline",
            "Execution",
            new[] { "memory", "mcp" },
            new[] { "Unit tests pass" },
            workspaceId: workspace.Id);

        Assert.NotNull(workstream.Id);
        Assert.Equal("Core Pipeline", workstream.Title);

        var doc = await _repository.UpsertDocumentAsync(
            project.Id,
            "AGENTS.md",
            DocumentSourceKind.RepositoryFile,
            "AGENTS.md",
            null,
            DocumentReadMode.Always,
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<string>());

        Assert.NotNull(doc.Id);
        Assert.Equal(1, doc.Revision);

        var docs = await _repository.ListDocumentsAsync(project.Id);
        Assert.Single(docs);
        Assert.Equal("AGENTS.md", docs[0].Title);

        // Checkpoint
        var payload = new CheckpointPayload(
            "Initial setup completed",
            new[] { "DB initialized" },
            new[] { "Add tests" },
            Array.Empty<string>(),
            new[] { "Verify MCP" },
            new[] { "src/Core.cs" },
            Array.Empty<CheckpointEvidence>(),
            null);

        var cp = await _repository.AppendCheckpointAsync(project.Id, workstream.Id, "test-session", "idem-1", payload);
        Assert.NotNull(cp.Id);

        var latestCp = await _repository.GetLatestCheckpointAsync(project.Id, workstream.Id);
        Assert.NotNull(latestCp);
        Assert.Equal("Initial setup completed", latestCp.Payload.Summary);

        // Events
        var events = await _repository.GetEventsAsync(project.Id, 0);
        Assert.True(events.Count >= 3); // ProjectCreated, WorkstreamCreated, DocumentUpserted, CheckpointAppended
    }

    [Fact]
    public async Task Service_OpenAsync_Enforces_Workspace_And_Project_Scope()
    {
        var project = await _repository.CreateProjectAsync("ScopedProject");
        var otherProject = await _repository.CreateProjectAsync("OtherProject");

        var workspace = await _repository.RegisterWorkspaceAsync(project.Id, "Machine1", _tempWorkspaceDir);

        var (rawKey, keyHash) = _credentialService.GenerateCredential();
        var credential = await _repository.CreateCredentialAsync(
            project.Id, "test-cred", keyHash, new[] { "context:read", "context:write" });

        var otherCred = await _repository.CreateCredentialAsync(
            otherProject.Id, "other-cred", keyHash + "other", new[] { "context:read" });

        var service = new ProjectContextService(_repository);

        // Mismatched project credential
        var request = new ProjectContextOpenRequest(
            workspace.Id, null, "Test task", "Execution", null, null, "session-key-1", "test-harness");

        var (mismatchResp, mismatchErr) = await service.OpenAsync(otherCred, request);
        Assert.Null(mismatchResp);
        Assert.NotNull(mismatchErr);
        Assert.Equal(ProjectContextErrorCodes.ScopeMismatch, mismatchErr.Code);

        // Matching credential
        var (okResp, okErr) = await service.OpenAsync(credential, request);
        Assert.Null(okErr);
        Assert.NotNull(okResp);
        Assert.Equal(project.Id, okResp.ProjectId);
        Assert.NotEmpty(okResp.SessionId);
    }

    [Fact]
    public async Task Service_ReadDocumentAsync_Reads_Workspace_File_And_Calculates_Sha256()
    {
        var project = await _repository.CreateProjectAsync("DocProject");
        var workspace = await _repository.RegisterWorkspaceAsync(project.Id, "Machine1", _tempWorkspaceDir);

        var testFile = Path.Combine(_tempWorkspaceDir, "AGENTS.md");
        var fileContent = "# Agent Instructions\nMust follow guidelines.";
        await File.WriteAllTextAsync(testFile, fileContent);

        var doc = await _repository.UpsertDocumentAsync(
            project.Id,
            "Agent Rules",
            DocumentSourceKind.RepositoryFile,
            "AGENTS.md",
            null,
            DocumentReadMode.Always,
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<string>());

        var (rawKey, keyHash) = _credentialService.GenerateCredential();
        var credential = await _repository.CreateCredentialAsync(
            project.Id, "doc-cred", keyHash, new[] { "context:read", "context:write" });

        var service = new ProjectContextService(_repository);
        var openReq = new ProjectContextOpenRequest(
            workspace.Id, null, null, null, null, null, "session-read-1", "test-harness");

        var (openResp, _) = await service.OpenAsync(credential, openReq);
        Assert.NotNull(openResp);

        var readReq = new ProjectDocumentReadRequest(openResp.SessionId, doc.Id, null);
        var (readResp, readErr) = await service.ReadDocumentAsync(credential, readReq);

        Assert.Null(readErr);
        Assert.NotNull(readResp);
        Assert.Equal(fileContent, readResp.Content);
        Assert.True(readResp.IsComplete);
        Assert.NotEmpty(readResp.ContentSha256);
    }

    [Fact]
    public async Task Service_AppendCheckpoint_Is_Idempotent()
    {
        var project = await _repository.CreateProjectAsync("CheckpointProject");
        var workspace = await _repository.RegisterWorkspaceAsync(project.Id, "Machine1", _tempWorkspaceDir);

        var (rawKey, keyHash) = _credentialService.GenerateCredential();
        var credential = await _repository.CreateCredentialAsync(
            project.Id, "cp-cred", keyHash, new[] { "context:read", "context:write" });

        var service = new ProjectContextService(_repository);
        var openReq = new ProjectContextOpenRequest(
            workspace.Id, null, null, null, null, null, "session-cp-1", "test-harness");
        var (openResp, _) = await service.OpenAsync(credential, openReq);

        var payload = new CheckpointPayload(
            "Milestone reached",
            new[] { "Step 1" },
            new[] { "Step 2" },
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<CheckpointEvidence>(),
            null);

        var appendReq = new ProjectCheckpointAppendRequest(openResp!.SessionId, "idem-test-key-1", payload);

        var (resp1, err1) = await service.AppendCheckpointAsync(credential, appendReq);
        Assert.Null(err1);
        Assert.NotNull(resp1);

        // Same idempotency key should return exact same checkpoint without duplicating
        var (resp2, err2) = await service.AppendCheckpointAsync(credential, appendReq);
        Assert.Null(err2);
        Assert.NotNull(resp2);
        Assert.Equal(resp1.CheckpointId, resp2.CheckpointId);
    }


    [Fact]
    public async Task Service_ProposeChangeAsync_Creates_Pending_Proposal()
    {
        var project = await _repository.CreateProjectAsync("ProposalProject");
        var workspace = await _repository.RegisterWorkspaceAsync(project.Id, "Machine1", _tempWorkspaceDir);

        var (rawKey, keyHash) = _credentialService.GenerateCredential();
        var credential = await _repository.CreateCredentialAsync(
            project.Id, "prop-cred", keyHash, ProjectContextScopes.DefaultScopes);

        var service = new ProjectContextService(_repository);
        var openReq = new ProjectContextOpenRequest(
            workspace.Id, null, null, null, null, null, "session-prop-1", "test-harness");
        var (openResp, _) = await service.OpenAsync(credential, openReq);

        var propReq = new ProjectChangeProposeRequest(
            openResp!.SessionId,
            "idem-prop-1",
            ProposalTargetKind.Project,
            project.Id,
            project.Revision,
            "{\"Name\":\"UpdatedName\"}",
            "Refactoring project name");

        var (propResp, propErr) = await service.ProposeChangeAsync(credential, propReq);
        Assert.Null(propErr);
        Assert.NotNull(propResp);
        Assert.Equal(ProposalStatus.Pending, propResp.Status);

        var proposal = await _repository.GetProposalAsync(propResp.ProposalId);
        Assert.NotNull(proposal);
        Assert.Equal("Refactoring project name", proposal.Justification);

        var processed = await _repository.ProcessProposalAsync(propResp.ProposalId, ProposalStatus.Accepted);
        Assert.Equal(ProposalStatus.Accepted, processed.Status);
    }

    [Fact]
    public void McpAccessFilter_IsToolAllowed_Checks_Tool_Names_Correctly()
    {
        Assert.Contains("project_context_open", ProjectContextMcpConstants.AllToolNames);
        Assert.Contains("project_document_read", ProjectContextMcpConstants.AllToolNames);
        Assert.Contains("project_context_changes", ProjectContextMcpConstants.AllToolNames);
        Assert.Contains("project_checkpoint_append", ProjectContextMcpConstants.AllToolNames);
        Assert.Contains("project_change_propose", ProjectContextMcpConstants.AllToolNames);
        Assert.Contains("project_memory_store", ProjectContextMcpConstants.AllToolNames);
        Assert.Contains("project_memory_search", ProjectContextMcpConstants.AllToolNames);
        Assert.Contains("project_memory_forget", ProjectContextMcpConstants.AllToolNames);

        Assert.DoesNotContain("describe_image", ProjectContextMcpConstants.AllToolNames);
        Assert.DoesNotContain("web_search", ProjectContextMcpConstants.AllToolNames);
        Assert.DoesNotContain("create_inspiration", ProjectContextMcpConstants.AllToolNames);
    }

    [Fact]
    public void Memory_mcp_tools_accept_text_instead_of_client_generated_vectors()
    {
        var storeParameters = typeof(ProjectContextTools).GetMethod(nameof(ProjectContextTools.StoreMemoryAsync))!
            .GetParameters().Select(parameter => parameter.Name).ToArray();
        var searchParameters = typeof(ProjectContextTools).GetMethod(nameof(ProjectContextTools.SearchMemoriesAsync))!
            .GetParameters().Select(parameter => parameter.Name).ToArray();

        Assert.Contains("content", storeParameters);
        Assert.DoesNotContain("embedding", storeParameters);
        Assert.Contains("query", searchParameters);
        Assert.DoesNotContain("queryEmbedding", searchParameters);
    }
    public void Dispose()
    {
        _connection.Dispose();
        try
        {
            if (Directory.Exists(_tempWorkspaceDir))
                Directory.Delete(_tempWorkspaceDir, recursive: true);
        }
        catch
        {
            // Best effort
        }
    }
}
