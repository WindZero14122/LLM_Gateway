using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.ProjectContext;
using LLMGateway.Server.ProjectContext;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Tests;

public sealed class ProjectContextMemoryServiceTests
{
    [Fact]
    public async Task Store_and_search_generates_embeddings_server_side()
    {
        await using var fixture = await MemoryFixture.CreateAsync();
        var embedder = new FakeEmbedder([1f, 0f, 0f]);
        var service = new ProjectContextService(fixture.Repository, embedder);
        var sessionId = await fixture.OpenSessionAsync("memory-session");

        var (stored, storeError) = await service.StoreMemoryAsync(
            fixture.Credential, sessionId, "Use stable project scoped vector memory", ["architecture"]);
        Assert.Null(storeError);
        Assert.NotNull(stored);
        Assert.True(stored.HasVector);
        Assert.Equal(1, embedder.CallCount);

        var (search, searchError) = await service.SearchMemoriesAsync(
            fixture.Credential, sessionId, "How does project memory work?");
        Assert.Null(searchError);
        Assert.NotNull(search);
        Assert.Equal("vector", search.SearchMode);
        Assert.Single(search.Results);
        Assert.Equal(stored.MemoryId, search.Results[0].MemoryId);
        Assert.Equal(2, embedder.CallCount);
    }

    [Fact]
    public async Task Embedding_failure_preserves_memory_and_uses_keyword_fallback()
    {
        await using var fixture = await MemoryFixture.CreateAsync();
        var service = new ProjectContextService(fixture.Repository, new FakeEmbedder(null, "embedding_model_unavailable"));
        var sessionId = await fixture.OpenSessionAsync("fallback-session");

        var (stored, storeError) = await service.StoreMemoryAsync(
            fixture.Credential, sessionId, "SQLite keeps durable project memory", ["storage"]);
        Assert.Null(storeError);
        Assert.NotNull(stored);
        Assert.False(stored.HasVector);
        Assert.Equal("embedding_model_unavailable", stored.Warning);

        var (search, searchError) = await service.SearchMemoriesAsync(
            fixture.Credential, sessionId, "SQLite project memory");
        Assert.Null(searchError);
        Assert.NotNull(search);
        Assert.Equal("keyword", search.SearchMode);
        Assert.Equal("embedding_model_unavailable", search.Warning);
        Assert.Single(search.Results);
        Assert.Equal(stored.MemoryId, search.Results[0].MemoryId);
    }

    [Fact]
    public async Task Memory_search_and_forget_require_a_session_owned_by_the_credential()
    {
        await using var fixture = await MemoryFixture.CreateAsync();
        var otherCredential = await fixture.CreateCredentialAsync("other-memory-agent");
        var sessionId = await fixture.OpenSessionAsync("owner-session", otherCredential);
        var service = new ProjectContextService(fixture.Repository, new FakeEmbedder([1f, 0f, 0f]));

        var (search, searchError) = await service.SearchMemoriesAsync(fixture.Credential, sessionId, "query");
        Assert.Null(search);
        Assert.Equal(ProjectContextErrorCodes.AccessDenied, searchError?.Code);

        var (forgotten, forgetError) = await service.ForgetMemoryAsync(fixture.Credential, sessionId, "memory-id");
        Assert.False(forgotten);
        Assert.Equal(ProjectContextErrorCodes.AccessDenied, forgetError?.Code);
    }

    [Fact]
    public async Task Open_injects_only_bounded_active_core_standards_without_embedding()
    {
        await using var fixture = await MemoryFixture.CreateAsync();
        var embedder = new FakeEmbedder([1f, 0f, 0f]);
        var service = new ProjectContextService(fixture.Repository, embedder);
        for (var i = 0; i < ProjectContextConstants.MaxBootstrapStandards + 2; i++)
            await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, null, null, new string('x', 800), null, null, ["Development-Standard"]);
        var archived = await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, null, null, "Archived", null, null, ["development-standard"]);
        await fixture.Repository.ForgetMemoryAsync(fixture.ProjectId, archived.Id);
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, fixture.WorkspaceId, null, "Workspace only", null, null, ["development-standard"]);
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, null, null, "Not canonical", null, null, ["not-development-standard"]);
        await fixture.Repository.StoreMemoryAsync("other-project", null, null, "Other project", null, null, ["development-standard"]);

        var (opened, error) = await service.OpenAsync(fixture.Credential, new ProjectContextOpenRequest(
            fixture.WorkspaceId, null, null, null, null, null, null, null));

        Assert.Null(error);
        Assert.NotNull(opened?.Bootstrap);
        Assert.NotEmpty(opened.SessionId);
        Assert.Equal(ProjectContextConstants.MaxBootstrapStandards, opened.Bootstrap.CoreStandards.Count);
        Assert.All(opened.Bootstrap.CoreStandards, standard =>
        {
            Assert.True(standard.Truncated);
            Assert.Equal(new string('x', ProjectContextConstants.MaxBootstrapStandardChars), standard.Summary);
        });
        Assert.Equal(0, embedder.CallCount);
    }

    [Fact]
    public async Task Existing_sensitive_document_registration_is_not_exposed_or_readable()
    {
        await using var fixture = await MemoryFixture.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(fixture.WorkspaceRoot, ".env"), "SYNTHETIC_SETTING=value");
        var repositoryDocument = await fixture.Repository.UpsertDocumentAsync(
            fixture.ProjectId, "Environment file", DocumentSourceKind.RepositoryFile, ".env", null,
            DocumentReadMode.Always, [], [], []);
        var textRevisionId = await fixture.Repository.SaveGatewayTextRevisionAsync(fixture.ProjectId, "SYNTHETIC_TEXT=value");
        var legacyTextDocument = await fixture.Repository.UpsertDocumentAsync(
            fixture.ProjectId, "Legacy environment text", DocumentSourceKind.GatewayText, ".env", textRevisionId,
            DocumentReadMode.Always, [], [], []);
        var service = new ProjectContextService(fixture.Repository);

        var (opened, openError) = await service.OpenAsync(fixture.Credential, new ProjectContextOpenRequest(
            fixture.WorkspaceId, null, null, null, null, null, null, null));

        Assert.Null(openError);
        Assert.NotNull(opened);
        Assert.DoesNotContain(opened.RequiredDocuments, item => item.DocumentId == repositoryDocument.Id);
        Assert.DoesNotContain(opened.RequiredDocuments, item => item.DocumentId == legacyTextDocument.Id);

        var (read, readError) = await service.ReadDocumentAsync(
            fixture.Credential, new ProjectDocumentReadRequest(opened.SessionId, repositoryDocument.Id, null));
        Assert.Null(read);
        Assert.Equal(ProjectContextErrorCodes.AccessDenied, readError?.Code);

        var (legacyTextRead, legacyTextReadError) = await service.ReadDocumentAsync(
            fixture.Credential, new ProjectDocumentReadRequest(opened.SessionId, legacyTextDocument.Id, null));
        Assert.Null(legacyTextRead);
        Assert.Equal(ProjectContextErrorCodes.AccessDenied, legacyTextReadError?.Code);

        var (changes, changesError) = await service.GetChangesAsync(
            fixture.Credential, new ProjectContextChangesRequest(opened.SessionId, 0));
        Assert.Null(changesError);
        Assert.NotNull(changes);
        Assert.DoesNotContain(changes.ChangedDocuments, item => item.DocumentId == repositoryDocument.Id);
        Assert.DoesNotContain(changes.ChangedDocuments, item => item.DocumentId == legacyTextDocument.Id);
        Assert.DoesNotContain(changes.Events, item => item.EntityId == repositoryDocument.Id);
        Assert.DoesNotContain(changes.Events, item => item.EntityId == legacyTextDocument.Id);
    }

    [Fact]
    public async Task Open_read_and_change_metadata_enforce_repository_document_size_limit()
    {
        await using var fixture = await MemoryFixture.CreateAsync();
        var relativePath = "ordinary-large-document.txt";
        await File.WriteAllBytesAsync(
            Path.Combine(fixture.WorkspaceRoot, relativePath),
            new byte[ProjectContextConstants.MaxDocumentTotalBytes + 1]);
        var document = await fixture.Repository.UpsertDocumentAsync(
            fixture.ProjectId, "Large document", DocumentSourceKind.RepositoryFile, relativePath, null,
            DocumentReadMode.Always, [], [], []);
        var service = new ProjectContextService(fixture.Repository);

        var (opened, openError) = await service.OpenAsync(fixture.Credential, new ProjectContextOpenRequest(
            fixture.WorkspaceId, null, null, null, null, null, null, null));

        Assert.Null(openError);
        Assert.NotNull(opened);
        var requiredDocument = Assert.Single(opened.RequiredDocuments, item => item.DocumentId == document.Id);
        Assert.Empty(requiredDocument.ContentSha256);
        Assert.Contains(opened.Warnings, warning => warning.Contains(ProjectContextErrorCodes.DocumentTooLarge, StringComparison.Ordinal));

        var (read, readError) = await service.ReadDocumentAsync(
            fixture.Credential, new ProjectDocumentReadRequest(opened.SessionId, document.Id, null));
        Assert.Null(read);
        Assert.Equal(ProjectContextErrorCodes.DocumentTooLarge, readError?.Code);

        var (changes, changesError) = await service.GetChangesAsync(
            fixture.Credential, new ProjectContextChangesRequest(opened.SessionId, 0));
        Assert.Null(changesError);
        Assert.NotNull(changes);
        var changedDocument = Assert.Single(changes.ChangedDocuments, item => item.DocumentId == document.Id);
        Assert.Empty(changedDocument.NewContentSha256);
    }

    [Fact]
    public async Task Invalid_scope_does_not_generate_embedding_and_read_only_scope_cannot_store()
    {
        await using var fixture = await MemoryFixture.CreateAsync();
        var embedder = new FakeEmbedder([1f, 0f, 0f]);
        var service = new ProjectContextService(fixture.Repository, embedder);
        var sessionId = await fixture.OpenSessionAsync("scope-test");
        var (invalid, invalidError) = await service.StoreMemoryAsync(fixture.Credential, sessionId, "Rule", scope: "global");
        Assert.Null(invalid);
        Assert.Equal(ProjectContextErrorCodes.InvalidArgument, invalidError?.Code);
        var (denied, deniedError) = await service.StoreMemoryAsync(
            fixture.Credential with { Scopes = [ProjectContextScopes.ContextRead] }, sessionId, "Rule", scope: "project");
        Assert.Null(denied);
        Assert.Equal(ProjectContextErrorCodes.AccessDenied, deniedError?.Code);
        Assert.Equal(0, embedder.CallCount);
    }

    [Fact]
    public async Task Open_shortens_large_legacy_checkpoint_without_losing_required_documents()
    {
        await using var fixture = await MemoryFixture.CreateAsync();
        var service = new ProjectContextService(fixture.Repository);
        var sessionId = await fixture.OpenSessionAsync("large-checkpoint");
        await fixture.Repository.UpsertDocumentAsync(fixture.ProjectId, "Read me", DocumentSourceKind.RepositoryFile,
            "AGENTS.md", null, DocumentReadMode.Always, [], [], []);
        var checkpoint = await fixture.Repository.AppendCheckpointAsync(fixture.ProjectId, null, sessionId, "large",
            new CheckpointPayload("Continue release validation", [new string('x', 50_000)], [], [], ["Run tests"], [], [], null));

        var (opened, error) = await service.OpenAsync(fixture.Credential, new ProjectContextOpenRequest(
            fixture.WorkspaceId, null, null, null, null, null, null, null));

        Assert.Null(error);
        Assert.NotNull(opened?.Bootstrap);
        Assert.Single(opened.RequiredDocuments);
        Assert.Equal(checkpoint.Id, opened.Bootstrap.Focus.CheckpointId);
        Assert.Equal(checkpoint.Payload.Summary, opened.Bootstrap.Focus.CheckpointSummary);
        Assert.Contains(opened.Warnings, warning => warning.Contains("startup budget", StringComparison.Ordinal));
        Assert.InRange(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(opened).Length, 1, ProjectContextConstants.MaxOpenContextBudgetBytes);
    }

    private sealed class FakeEmbedder(float[]? vector, string? warning = null) : IProjectContextEmbedder
    {
        public int CallCount { get; private set; }

        public Task<(float[]? Embedding, string? ModelKey, string? Warning)> GenerateAsync(
            string text,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult((vector, vector is null ? null : "provider/model", warning));
        }
    }

    private sealed class MemoryFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly string _workspaceRoot;
        public SqliteProjectContextRepository Repository { get; }
        public ContextCredential Credential { get; }
        public string ProjectId { get; }
        public string WorkspaceId { get; }
        public string WorkspaceRoot { get; }

        private MemoryFixture(
            SqliteConnection connection,
            SqliteProjectContextRepository repository,
            ContextCredential credential,
            string projectId,
            string workspaceId,
            string workspaceRoot)
        {
            _connection = connection;
            Repository = repository;
            Credential = credential;
            ProjectId = projectId;
            WorkspaceId = workspaceId;
            WorkspaceRoot = workspaceRoot;
            _workspaceRoot = workspaceRoot;
        }

        public static async Task<MemoryFixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<GatewayDbContext>().UseSqlite(connection).Options;
            await using (var db = new GatewayDbContext(options))
                await db.Database.EnsureCreatedAsync();

            var repository = new SqliteProjectContextRepository(options);
            var project = await repository.CreateProjectAsync("Memory service project");
            var workspaceRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.ProjectContextMemoryServiceTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workspaceRoot);
            var workspace = await repository.RegisterWorkspaceAsync(project.Id, "memory-test-machine", workspaceRoot);
            var credentialService = new ProjectContextCredentialService();
            var (_, keyHash) = credentialService.GenerateCredential();
            var credential = await repository.CreateCredentialAsync(project.Id, "memory-agent", keyHash, ProjectContextScopes.DefaultScopes);
            return new MemoryFixture(connection, repository, credential, project.Id, workspace.Id, workspaceRoot);
        }

        public async Task<ContextCredential> CreateCredentialAsync(string name)
        {
            var credentialService = new ProjectContextCredentialService();
            var (_, keyHash) = credentialService.GenerateCredential();
            return await Repository.CreateCredentialAsync(ProjectId, name, keyHash, ProjectContextScopes.DefaultScopes);
        }

        public async Task<string> OpenSessionAsync(string clientKey, ContextCredential? credential = null)
        {
            var service = new ProjectContextService(Repository);
            var (response, error) = await service.OpenAsync(credential ?? Credential, new ProjectContextOpenRequest(
                WorkspaceId, null, null, null, null, null, clientKey, "memory-test"));
            Assert.Null(error);
            Assert.NotNull(response);
            return response.SessionId;
        }

        public ValueTask DisposeAsync()
        {
            _connection.Dispose();
            if (Directory.Exists(_workspaceRoot))
                Directory.Delete(_workspaceRoot, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
