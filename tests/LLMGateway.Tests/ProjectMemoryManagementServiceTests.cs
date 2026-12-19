using System.Text.Json;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.ProjectContext;
using LLMGateway.Server.ProjectContext;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Tests;

public sealed class ProjectMemoryManagementServiceTests
{
    [Fact]
    public async Task Workspace_list_includes_project_shared_memories()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, null, null, "Project architecture standard", null, null, ["development-standard"]);
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, fixture.WorkspaceA, null, "Workspace A note", null, null, ["temporary"]);
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());

        var (response, error) = await service.ListMemoriesAsync(fixture.ProjectId, fixture.WorkspaceA);

        Assert.Null(error);
        Assert.NotNull(response);
        Assert.Contains(response.Memories, item => item.WorkspaceId is null && item.Content == "Project architecture standard");
        Assert.Contains(response.Memories, item => item.WorkspaceId == fixture.WorkspaceA && item.Content == "Workspace A note");
        Assert.DoesNotContain(response.Memories, item => item.WorkspaceId == fixture.WorkspaceB);
    }

    [Fact]
    public async Task Workspace_list_excludes_other_workspace_memories()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, fixture.WorkspaceA, null, "Private A", null, null, []);
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, fixture.WorkspaceB, null, "Private B", null, null, []);
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());

        var (response, error) = await service.ListMemoriesAsync(fixture.ProjectId, fixture.WorkspaceA);

        Assert.Null(error);
        Assert.NotNull(response);
        var item = Assert.Single(response.Memories);
        Assert.Equal("Private A", item.Content);
    }

    [Fact]
    public async Task Shared_list_excludes_workspace_private_memories()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, null, null, "Shared standard", null, null, []);
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, fixture.WorkspaceA, null, "Private A", null, null, []);
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());

        var (response, error) = await service.ListMemoriesAsync(
            fixture.ProjectId,
            workspaceId: null,
            query: null,
            includeWorkspaceMemories: false);

        Assert.Null(error);
        Assert.NotNull(response);
        var item = Assert.Single(response.Memories);
        Assert.Equal("Shared standard", item.Content);
        Assert.Null(item.WorkspaceId);
    }

    [Fact]
    public async Task Host_management_search_filters_content_and_tags_before_limit()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, null, null, "Newer unrelated", null, null, []);
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, null, null, "Older matching content", null, null, []);
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, null, null, "Tagged fact", null, null, ["architecture-rule"]);
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());

        var (contentResponse, contentError) = await service.ListMemoriesAsync(
            fixture.ProjectId,
            query: "matching",
            limit: 1);
        var (tagResponse, tagError) = await service.ListMemoriesAsync(
            fixture.ProjectId,
            query: "architecture-rule",
            limit: 1);

        Assert.Null(contentError);
        Assert.Equal("Older matching content", Assert.Single(contentResponse!.Memories).Content);
        Assert.Null(tagError);
        Assert.Equal("Tagged fact", Assert.Single(tagResponse!.Memories).Content);
    }

    [Fact]
    public async Task Workspace_id_must_belong_to_selected_project()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());

        var (response, error) = await service.ListMemoriesAsync(fixture.ProjectId, "other-workspace");

        Assert.Null(response);
        Assert.Equal(ProjectContextErrorCodes.ScopeMismatch, error?.Code);
    }

    [Fact]
    public async Task Workspace_list_rejects_unknown_project()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());

        var (workspaces, error) = await service.ListWorkspacesAsync("missing-project");

        Assert.Null(workspaces);
        Assert.Equal(ProjectContextErrorCodes.InvalidArgument, error?.Code);
        Assert.Equal("Project was not found.", error?.Message);
    }

    [Fact]
    public async Task Workspace_list_returns_all_project_workspaces()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());

        var (workspaces, error) = await service.ListWorkspacesAsync(fixture.ProjectId);

        Assert.Null(error);
        Assert.NotNull(workspaces);
        Assert.Equal(2, workspaces.Count);
        Assert.All(workspaces, workspace => Assert.Equal(fixture.ProjectId, workspace.ProjectId));
        Assert.Contains(workspaces, workspace => workspace.Id == fixture.WorkspaceA);
        Assert.Contains(workspaces, workspace => workspace.Id == fixture.WorkspaceB);
    }

    [Fact]
    public async Task Store_and_forget_are_available_to_host_management_service()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());

        var (stored, storeError) = await service.StoreMemoryAsync(
            fixture.ProjectId, "Current focus is GUI memory management", "project", null, ["focus"]);
        Assert.Null(storeError);
        Assert.NotNull(stored);

        var (listed, listError) = await service.ListMemoriesAsync(fixture.ProjectId, fixture.WorkspaceA);
        Assert.Null(listError);
        Assert.Contains(listed!.Memories, item => item.Id == stored.MemoryId);

        var (forgotten, forgetError) = await service.ForgetMemoryAsync(fixture.ProjectId, stored.MemoryId);
        Assert.Null(forgetError);
        Assert.True(forgotten);

        var (after, afterError) = await service.ListMemoriesAsync(fixture.ProjectId, fixture.WorkspaceA);
        Assert.Null(afterError);
        Assert.DoesNotContain(after!.Memories, item => item.Id == stored.MemoryId);
    }

    [Fact]
    public async Task Development_standard_tag_is_returned_by_project_memory_list_for_gui()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());

        var (stored, error) = await service.StoreMemoryAsync(
            fixture.ProjectId,
            "Every Harness must read AGENTS.md before editing.",
            "project",
            null,
            [ProjectContextConstants.CoreStandardTag]);
        Assert.Null(error);
        Assert.NotNull(stored);

        var (listed, listError) = await service.ListMemoriesAsync(fixture.ProjectId);
        Assert.Null(listError);
        var item = Assert.Single(listed!.Memories);
        Assert.Contains(ProjectContextConstants.CoreStandardTag, item.Tags, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Issue_credential_returns_key_once_and_list_contains_only_safe_metadata()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder(), secretProtector: new FixtureProtector());
        var expiresAtUtc = DateTime.UtcNow.AddDays(7);

        var (issued, issueError) = await service.IssueUnboundCredentialAsync(
            "  Codex worktree  ",
            expiresAtUtc);

        Assert.Null(issueError);
        Assert.NotNull(issued);
        Assert.StartsWith(ProjectContextConstants.UnboundCredentialPrefix, issued.RawKey);
        Assert.Equal("Codex worktree", issued.Credential.Name);
        Assert.Equal(ProjectContextScopes.DefaultScopes, issued.Credential.Scopes);
        Assert.True(issued.Credential.IsActive);
        Assert.False(issued.Credential.IsExpired);
        Assert.False(issued.Credential.IsRevoked);
        Assert.Equal(expiresAtUtc, issued.Credential.ExpiresAtUtc);

        var stored = await fixture.Repository.GetUnboundCredentialByHashAsync(ProjectContextCredentialService.ComputeKeyHash(issued.RawKey), default);
        Assert.NotNull(stored);
        Assert.NotEqual(issued.RawKey, stored.KeyHash);
        Assert.True(ProjectContextCredentialService.VerifyCredential(issued.RawKey, stored.KeyHash));

        var listed = await service.ListUnboundCredentialsAsync();
        Assert.NotNull(listed);
        var listedJson = JsonSerializer.Serialize(listed);
        Assert.DoesNotContain(issued.RawKey, listedJson, StringComparison.Ordinal);
        Assert.DoesNotContain(stored.KeyHash, listedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("KeyHash", listedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("RawKey", listedJson, StringComparison.Ordinal);
        var listedCredential = Assert.Single(listed);
        Assert.Equal(issued.Credential.Id, listedCredential.Id);
        Assert.Equal(issued.Credential.ProjectId, listedCredential.ProjectId);
        Assert.Equal(issued.Credential.Name, listedCredential.Name);
        Assert.Equal(issued.Credential.Scopes, listedCredential.Scopes);
        Assert.Equal(issued.Credential.IsActive, listedCredential.IsActive);
        Assert.Equal(issued.Credential.IsExpired, listedCredential.IsExpired);
        Assert.Equal(issued.Credential.IsRevoked, listedCredential.IsRevoked);
        Assert.Equal(issued.Credential.CreatedAtUtc, listedCredential.CreatedAtUtc);
        Assert.Equal(issued.Credential.ExpiresAtUtc, listedCredential.ExpiresAtUtc);
    }

    [Fact]
    public async Task Credential_list_keeps_expired_and_deletes_revoked()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder(), secretProtector: new FixtureProtector());
        var (active, activeError) = await service.IssueUnboundCredentialAsync( "active", DateTime.UtcNow.AddDays(1));
        var (expired, expiredError) = await service.IssueUnboundCredentialAsync( "expired", DateTime.UtcNow.AddMinutes(-1));
        var (revoked, revokedError) = await service.IssueUnboundCredentialAsync( "revoked", DateTime.UtcNow.AddDays(1));

        Assert.Null(activeError);
        Assert.Null(expiredError);
        Assert.Null(revokedError);
        Assert.NotNull(active);
        Assert.NotNull(expired);
        Assert.NotNull(revoked);
        Assert.True(await service.RevokeUnboundCredentialAsync(revoked.Credential.Id));

        var credentials = await service.ListUnboundCredentialsAsync();
        Assert.NotNull(credentials);
        Assert.True(Assert.Single(credentials, item => item.Id == active.Credential.Id).IsActive);
        var expiredInfo = Assert.Single(credentials, item => item.Id == expired.Credential.Id);
        Assert.False(expiredInfo.IsActive);
        Assert.True(expiredInfo.IsExpired);
        Assert.False(expiredInfo.IsRevoked);
        Assert.DoesNotContain(credentials, item => item.Id == revoked.Credential.Id);
        Assert.Null(await fixture.Repository.GetCredentialByIdAsync(revoked.Credential.Id));
    }

    [Fact]
    public async Task Revoke_credential_requires_project_ownership_and_rejects_repeat_revocation()
    {
        await using var fixture = await Fixture.CreateAsync();
        var otherProject = await fixture.Repository.CreateProjectAsync("Other project");
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());
        var (rawKey, keyHash) = new ProjectContextCredentialService().GenerateCredential();
        var issued = new ProjectMemoryCredentialIssue(new ProjectMemoryCredentialInfo(
            (await fixture.Repository.CreateCredentialAsync(fixture.ProjectId, "fixture", keyHash,
                ProjectContextScopes.DefaultScopes)).Id, fixture.ProjectId, "fixture",
            ProjectContextScopes.DefaultScopes, true, false, false, DateTime.UtcNow, null), rawKey);

        var (crossProjectRevoked, crossProjectError) = await service.RevokeCredentialAsync(
            otherProject.Id, issued.Credential.Id);
        Assert.False(crossProjectRevoked);
        Assert.Equal(ProjectContextErrorCodes.ScopeMismatch, crossProjectError?.Code);
        var stored = await fixture.Repository.GetCredentialByIdAsync(issued.Credential.Id);
        Assert.NotNull(stored);
        Assert.DoesNotContain(issued.RawKey, crossProjectError!.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(stored.KeyHash, crossProjectError.Message, StringComparison.Ordinal);
        Assert.True(stored.IsActive);

        var (revoked, revokeError) = await service.RevokeCredentialAsync(fixture.ProjectId, issued.Credential.Id);
        Assert.True(revoked);
        Assert.Null(revokeError);

        var (revokedAgain, repeatError) = await service.RevokeCredentialAsync(fixture.ProjectId, issued.Credential.Id);
        Assert.False(revokedAgain);
        Assert.Equal(ProjectContextErrorCodes.InvalidArgument, repeatError?.Code);
        Assert.Contains("not found", repeatError!.Message, StringComparison.Ordinal);
        Assert.Null(await fixture.Repository.GetCredentialByHashAsync(stored.KeyHash));
    }

    [Fact]
    public async Task Issue_credential_rejects_empty_and_overlong_names()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder(), secretProtector: new FixtureProtector());

        var (emptyName, emptyError) = await service.IssueUnboundCredentialAsync( "  ");
        var (longName, longError) = await service.IssueUnboundCredentialAsync( new string('x', 256));
        var (trimmedLongName, trimmedLongError) = await service.IssueUnboundCredentialAsync(
            " " + new string('x', 257) + " ");

        Assert.Null(emptyName);
        Assert.Equal(ProjectContextErrorCodes.InvalidArgument, emptyError?.Code);
        Assert.Null(longName);
        Assert.Equal(ProjectContextErrorCodes.InvalidArgument, longError?.Code);
        Assert.Null(trimmedLongName);
        Assert.Equal(ProjectContextErrorCodes.InvalidArgument, trimmedLongError?.Code);
        Assert.Empty(await fixture.Repository.ListCredentialsAsync(fixture.ProjectId));
    }

    [Fact]
    public async Task Issue_credential_rejects_legacy_project_bound_requests()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());

        var (missing, missingError) = await service.IssueCredentialAsync("missing-project", "worktree");
        var project = await fixture.Repository.GetProjectAsync(fixture.ProjectId);
        Assert.NotNull(project);
        await fixture.Repository.UpdateProjectAsync(
            fixture.ProjectId,
            project.Revision,
            newName: null,
            newDefaultWorkstreamId: null,
            isArchived: true);
        var (archived, archivedError) = await service.IssueCredentialAsync(fixture.ProjectId, "worktree");

        Assert.Null(missing);
        Assert.Equal(ProjectContextErrorCodes.InvalidArgument, missingError?.Code);
        Assert.Null(archived);
        Assert.Equal(ProjectContextErrorCodes.InvalidArgument, archivedError?.Code);
        Assert.Contains("retired", archivedError!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await fixture.Repository.ListCredentialsAsync(fixture.ProjectId));
    }

    [Fact]
    public async Task Create_project_normalizes_valid_workspace_root_before_persisting()
    {
        await using var fixture = await Fixture.CreateAsync(createWorkspaces: false);
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());
        var baseRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.MemoryManagement", Guid.NewGuid().ToString("N"));
        var root = Path.Combine(baseRoot, "workspace");
        Directory.CreateDirectory(root);
        try
        {
            var (project, workstream, error) = await service.CreateProjectAsync(
                "Normalized GUI root", root + Path.DirectorySeparatorChar + "..", "memory-management-machine");

            Assert.NotNull(project);
            Assert.NotNull(workstream);
            Assert.Null(error);
            Assert.Equal(Path.GetFullPath(baseRoot), Assert.Single(await fixture.Repository.ListWorkspacesAsync(project.Id)).RootPath);
        }
        finally
        {
            if (Directory.Exists(baseRoot)) Directory.Delete(baseRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Create_project_initializes_workspace_and_default_active_workstream()
    {
        await using var fixture = await Fixture.CreateAsync(createWorkspaces: false);
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());
        var root = Path.Combine(Path.GetTempPath(), "LLMGateway.MemoryManagement", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var (project, workstream, error) = await service.CreateProjectAsync(
                "GUI bootstrap project", root, "memory-management-machine");

            Assert.Null(error);
            Assert.NotNull(project);
            Assert.NotNull(workstream);
            Assert.Equal(workstream.Id, project.DefaultWorkstreamId);
            Assert.Equal("Main Development", workstream.Title);
            Assert.Equal(ProjectContextWorkstreamStatus.Active, workstream.Status);
            var workspaces = await fixture.Repository.ListWorkspacesAsync(project.Id);
            var workspace = Assert.Single(workspaces);
            Assert.Equal(Path.GetFullPath(root), workspace.RootPath);
            Assert.Equal(workstream.Id, Assert.Single(await fixture.Repository.ListWorkstreamsAsync(project.Id)).Id);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Legacy_create_project_overload_still_resolves_with_default_token()
    {
        await using var fixture = await Fixture.CreateAsync(createWorkspaces: false);
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());
        var root = Path.Combine(Path.GetTempPath(), "LLMGateway.MemoryManagement", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var (project, workstream, error) = await service.CreateProjectAsync(
                "Legacy overload",
                root,
                "memory-management-machine",
                default);

            Assert.Null(error);
            Assert.NotNull(project);
            Assert.NotNull(workstream);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task NewlyIssuedCredentialCanBeRevealedAndRevocationRemovesIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var fixture = await Fixture.CreateAsync();
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder(),
            secretProtector: new LLMGateway.Infrastructure.WindowsDpapiSecretProtector());
        var (issue, issueError) = await service.IssueUnboundCredentialAsync( "local fixture");
        Assert.Null(issueError);
        Assert.NotNull(issue);
        var id = issue.Credential.Id;
        var restarted = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder(),
            secretProtector: new LLMGateway.Infrastructure.WindowsDpapiSecretProtector());
        var (raw, error) = await restarted.RevealUnboundCredentialAsync(id);
        Assert.Null(error);
        Assert.Equal(issue.RawKey, raw);
        Assert.Null((await restarted.RevealCredentialAsync(fixture.ProjectId, id)).RawKey);
        Assert.True(await restarted.RevokeUnboundCredentialAsync(id));
        Assert.Null((await restarted.RevealUnboundCredentialAsync(id)).RawKey);
        Assert.Null((await fixture.Repository.GetRevealableUnboundCredentialAsync(id, default)).Envelope);
    }

    [Fact]
    public async Task HashOnlyAndExpiredCredentialsCannotBeRevealed()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var fixture = await Fixture.CreateAsync();
        var legacy = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());
        var modern = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder(),
            secretProtector: new LLMGateway.Infrastructure.WindowsDpapiSecretProtector());
        var old = new ProjectContextCredentialService().GenerateCredential();
        var oldRow = await fixture.Repository.CreateCredentialAsync(fixture.ProjectId, "legacy fixture", old.KeyHash, ProjectContextScopes.DefaultScopes);
        var expired = (await modern.IssueUnboundCredentialAsync( "expired fixture", DateTime.UtcNow.AddDays(-1))).Credential!;
        Assert.NotNull(await fixture.Repository.GetCredentialByHashAsync(
            LLMGateway.Infrastructure.ProjectContext.ProjectContextCredentialService.ComputeKeyHash(old.RawKey)));
        Assert.Null((await modern.RevealCredentialAsync(fixture.ProjectId, oldRow.Id)).RawKey);
        Assert.Null((await modern.RevealUnboundCredentialAsync(expired.Credential.Id)).RawKey);
    }

    private sealed class FixtureProtector : LLMGateway.Infrastructure.IReversibleSecretProtector
    {
        public string Protect(string plaintext) => "synthetic-envelope";
        public string Unprotect(string protectedValue) => throw new NotSupportedException();
    }

    private sealed class FakeEmbedder : IProjectContextEmbedder
    {
        public Task<(float[]? Embedding, string? ModelKey, string? Warning)> GenerateAsync(
            string text,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<(float[]?, string?, string?)>(([1f, 0f, 0f], "provider/model", null));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly string _rootA;
        private readonly string _rootB;

        private Fixture(
            SqliteConnection connection,
            SqliteProjectContextRepository repository,
            string projectId,
            string workspaceA,
            string workspaceB,
            string rootA,
            string rootB)
        {
            _connection = connection;
            Repository = repository;
            ProjectId = projectId;
            WorkspaceA = workspaceA;
            WorkspaceB = workspaceB;
            _rootA = rootA;
            _rootB = rootB;
        }

        public SqliteProjectContextRepository Repository { get; }
        public string ProjectId { get; }
        public string WorkspaceA { get; }
        public string WorkspaceB { get; }

        public static async Task<Fixture> CreateAsync(bool createWorkspaces = true)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<GatewayDbContext>().UseSqlite(connection).Options;
            await using (var db = new GatewayDbContext(options))
                await db.Database.EnsureCreatedAsync();

            var repository = new SqliteProjectContextRepository(options);
            var project = await repository.CreateProjectAsync("Memory management project");
            var rootA = Path.Combine(Path.GetTempPath(), "LLMGateway.MemoryManagement", Guid.NewGuid().ToString("N"), "a");
            var rootB = Path.Combine(Path.GetTempPath(), "LLMGateway.MemoryManagement", Guid.NewGuid().ToString("N"), "b");
            if (!createWorkspaces)
                return new Fixture(connection, repository, project.Id, string.Empty, string.Empty, rootA, rootB);
            Directory.CreateDirectory(rootA);
            Directory.CreateDirectory(rootB);
            var workspaceA = await repository.RegisterWorkspaceAsync(project.Id, "memory-management-machine", rootA);
            var workspaceB = await repository.RegisterWorkspaceAsync(project.Id, "memory-management-machine", rootB);
            return new Fixture(connection, repository, project.Id, workspaceA.Id, workspaceB.Id, rootA, rootB);
        }

        public ValueTask DisposeAsync()
        {
            _connection.Dispose();
            var root = Path.GetDirectoryName(_rootA);
            if (root is not null && Directory.Exists(root))
                Directory.Delete(root, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
