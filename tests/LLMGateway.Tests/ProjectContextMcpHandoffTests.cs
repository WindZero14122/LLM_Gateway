using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.ProjectContext;
using LLMGateway.Server;
using LLMGateway.Server.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LLMGateway.Tests;

public sealed class ProjectContextMcpHandoffTests
{
    private static readonly TimeSpan AcceptanceTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(5);
    private const string StandardText = "Golden standard: run focused tests before the full Release suite.";
    private const string FocusText = "Finish cross-Harness startup bootstrap and verify the handoff.";
    private const string CheckpointText = "A stored the project standard and the current focus checkpoint.";
    private const string AWorkspacePrivateText = "Workspace A private note: standard cross-Harness must not cross into workspace B.";
    private const string BWorkspacePrivateText = "Workspace B private note: standard cross-Harness is visible only here.";

    [Fact]
    public async Task Project_context_open_and_workspace_scoped_search_hand_off_between_two_real_mcp_clients()
    {
        using var timeout = new CancellationTokenSource(AcceptanceTimeout);
        var cancellationToken = timeout.Token;
        var root = Directory.CreateTempSubdirectory("llmgateway-project-mcp-handoff-").FullName;
        var workspaceA = Path.Combine(root, "workspace-a");
        var workspaceB = Path.Combine(root, "workspace-b");
        var dataDirectories = new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(root, "data"));

        WebApplication? app = null;
        McpClient? clientA = null;
        McpClient? clientB = null;
        HttpClient? httpA = null;
        HttpClient? httpB = null;
        try
        {
            Directory.CreateDirectory(workspaceA);
            Directory.CreateDirectory(workspaceB);
            var configurationRepository = new SqliteGatewayConfigurationRepository(dataDirectories);
            await configurationRepository.InitializeAsync(cancellationToken);
            await configurationRepository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "setting-up-key",
                "Project context handoff setup",
                LocalApiKey.ComputeSecretHash("sk-local-mcp-handoff-setup"),
                true,
                DateTime.UtcNow,
                null), cancellationToken);

            var projectRepository = new SqliteProjectContextRepository(dataDirectories);
            var project = await projectRepository.CreateProjectAsync("Cross-Harness Handoff", cancellationToken: cancellationToken);
            var registeredWorkspaceA = await projectRepository.RegisterWorkspaceAsync(project.Id, "machine-a", workspaceA, cancellationToken);
            var registeredWorkspaceB = await projectRepository.RegisterWorkspaceAsync(project.Id, "machine-b", workspaceB, cancellationToken);
            var workspaceAWorkstream = await projectRepository.CreateWorkstreamAsync(
                project.Id,
                "Workspace A handoff",
                FocusText,
                "development",
                ["MCP project context"],
                ["Fresh Harness receives the standard and current focus"],
                workspaceId: registeredWorkspaceA.Id,
                cancellationToken: cancellationToken);
            var workspaceBWorkstream = await projectRepository.CreateWorkstreamAsync(
                project.Id,
                "Workspace B local work",
                "Workspace B local objective",
                "development",
                ["MCP project context"],
                ["Workspace B remains isolated"],
                workspaceId: registeredWorkspaceB.Id,
                cancellationToken: cancellationToken);
            project = await projectRepository.UpdateProjectAsync(
                project.Id,
                project.Revision,
                newName: null,
                newDefaultWorkstreamId: workspaceAWorkstream.Id,
                cancellationToken: cancellationToken);
            await projectRepository.StoreMemoryAsync(
                project.Id,
                registeredWorkspaceB.Id,
                workspaceBWorkstream.Id,
                BWorkspacePrivateText,
                embeddingModelKey: null,
                embedding: null,
                tags: ["workspace-private"],
                cancellationToken: cancellationToken);

            var credentialService = new ProjectContextCredentialService();
            var (rawKeyA, hashA) = credentialService.GenerateCredential(unbound: true);
            var (rawKeyB, hashB) = credentialService.GenerateCredential(unbound: true);
            await projectRepository.CreateUnboundCredentialAsync("Client A", hashA, ProjectContextScopes.DefaultScopes, "synthetic-envelope", null, cancellationToken);
            await projectRepository.CreateUnboundCredentialAsync("Client B", hashB, ProjectContextScopes.DefaultScopes, "synthetic-envelope", null, cancellationToken);

            app = GatewayHost.CreateHost("http://127.0.0.1:0", dataDirectories);
            await app.StartAsync(cancellationToken);

            var port = new Uri(app.Urls.First()).Port;
            using var exported = JsonDocument.Parse(new McpManagementCatalog().GenerateConnectionJson(
                port, McpCredentialKind.ProjectCredential, rawKeyA, group: McpToolGroup.ProjectMemory));
            var server = exported.RootElement.GetProperty("mcpServers").GetProperty("LG-ProjectMemory");
            var headers = server.GetProperty("headers").EnumerateObject().ToDictionary(item => item.Name, item => item.Value.GetString()!);
            Assert.Equal("Authorization", Assert.Single(headers).Key);
            var projectEndpoint = new Uri(server.GetProperty("url").GetString()!).AbsolutePath;

            (clientA, httpA) = await ConnectMcpClientAsync(app, rawKeyA, "client-a", cancellationToken, headers, projectEndpoint);
            (clientB, httpB) = await ConnectMcpClientAsync(app, rawKeyB, "client-b", cancellationToken);
            var noWorkspace = await clientA.CallToolAsync(ProjectContextMcpConstants.OpenToolName,
                new Dictionary<string, object?>(), cancellationToken: cancellationToken);
            string ErrorText(CallToolResult result, string code)
            {
                Assert.True(result.IsError == true);
                var raw = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
                using var json = JsonDocument.Parse(raw);
                Assert.Equal(code, json.RootElement.GetProperty("code").GetString());
                Assert.False(string.IsNullOrWhiteSpace(json.RootElement.GetProperty("guidance").GetString()));
                return raw;
            }
            ErrorText(noWorkspace, "workspace_required");
            var nonexistent = await clientA.CallToolAsync(ProjectContextMcpConstants.OpenToolName,
                new Dictionary<string, object?> { ["workspaceId"] = "unknown-test-workspace" }, cancellationToken: cancellationToken);
            var wrongProject = await clientA.CallToolAsync(ProjectContextMcpConstants.OpenToolName,
                new Dictionary<string, object?> { ["workspaceId"] = registeredWorkspaceA.Id, ["projectId"] = "not-this-project" },
                cancellationToken: cancellationToken);
            Assert.Equal(ErrorText(nonexistent, "workspace_not_registered"), ErrorText(wrongProject, "workspace_not_registered"));
            var wrongSession = await clientA.CallToolAsync(ProjectContextMcpConstants.SearchMemoryToolName,
                new Dictionary<string, object?> { ["sessionId"] = "unknown-test-session", ["query"] = "test query" }, cancellationToken: cancellationToken);
            Assert.DoesNotContain("unknown-test-session", ErrorText(wrongSession, "session_not_found"), StringComparison.Ordinal);
            var missingSession = await clientA.CallToolAsync(ProjectContextMcpConstants.SearchMemoryToolName,
                new Dictionary<string, object?> { ["sessionId"] = "", ["query"] = "test query" }, cancellationToken: cancellationToken);
            ErrorText(missingSession, "session_required");

            var aOpen = await CallToolAsync(clientA, ProjectContextMcpConstants.OpenToolName, cancellationToken, new Dictionary<string, object?>
            {
                ["workspaceId"] = registeredWorkspaceA.Id,
                ["clientSessionKey"] = "client-a-session",
                ["workstreamId"] = workspaceAWorkstream.Id,
                ["harnessName"] = "codex",
                ["task"] = "Store the standard and hand off the current focus"
            });
            Assert.Equal(registeredWorkspaceA.Id, aOpen.GetProperty("WorkspaceId").GetString());
            var sessionA = aOpen.GetProperty("SessionId").GetString();
            var foreignSession = await clientB.CallToolAsync(ProjectContextMcpConstants.SearchMemoryToolName,
                new Dictionary<string, object?> { ["sessionId"] = sessionA, ["query"] = "test query" }, cancellationToken: cancellationToken);
            Assert.Equal(ErrorText(wrongSession, "session_not_found"), ErrorText(foreignSession, "session_not_found"));
            Assert.False(string.IsNullOrWhiteSpace(sessionA));

            var standard = await CallToolAsync(clientA, ProjectContextMcpConstants.StoreMemoryToolName, cancellationToken, new Dictionary<string, object?>
            {
                ["sessionId"] = sessionA,
                ["content"] = StandardText,
                ["scope"] = "project",
                ["tags"] = new[] { ProjectContextConstants.CoreStandardTag }
            });
            var standardMemoryId = standard.GetProperty("MemoryId").GetString();
            Assert.False(string.IsNullOrWhiteSpace(standardMemoryId));

            await CallToolAsync(clientA, ProjectContextMcpConstants.StoreMemoryToolName, cancellationToken, new Dictionary<string, object?>
            {
                ["sessionId"] = sessionA,
                ["content"] = AWorkspacePrivateText,
                ["tags"] = new[] { "workspace-private" }
            });

            var checkpoint = await CallToolAsync(clientA, ProjectContextMcpConstants.AppendCheckpointToolName, cancellationToken, new Dictionary<string, object?>
            {
                ["sessionId"] = sessionA,
                ["idempotencyKey"] = "handoff-checkpoint-1",
                ["summary"] = CheckpointText,
                ["completed"] = new[] { "Stored the project development standard." },
                ["remaining"] = new[] { "Fresh Harness verifies startup context." },
                ["nextSteps"] = new[] { "Read the standard and continue the current focus." }
            });
            var checkpointId = checkpoint.GetProperty("CheckpointId").GetString();
            Assert.False(string.IsNullOrWhiteSpace(checkpointId));

            var bOpen = await CallToolAsync(clientB, ProjectContextMcpConstants.OpenToolName, cancellationToken, new Dictionary<string, object?>
            {
                ["workspacePath"] = registeredWorkspaceB.RootPath,
                ["harnessName"] = "fresh-default-harness"
            });
            Assert.DoesNotContain("workspaceId", bOpen.EnumerateObject().Select(property => property.Name), StringComparer.Ordinal);
            Assert.Equal(registeredWorkspaceB.Id, bOpen.GetProperty("WorkspaceId").GetString());
            var sessionB = bOpen.GetProperty("SessionId").GetString();
            Assert.False(string.IsNullOrWhiteSpace(sessionB));

            var bootstrap = bOpen.GetProperty("Bootstrap");
            Assert.Equal(JsonValueKind.Object, bootstrap.ValueKind);
            var coreStandard = Assert.Single(
                bootstrap.GetProperty("CoreStandards").EnumerateArray(),
                item => item.GetProperty("MemoryId").GetString() == standardMemoryId);
            Assert.Equal(StandardText, coreStandard.GetProperty("Summary").GetString());
            Assert.False(coreStandard.GetProperty("Truncated").GetBoolean());
            Assert.True(coreStandard.TryGetProperty("MemoryId", out _));
            Assert.True(coreStandard.TryGetProperty("Summary", out _));
            Assert.True(coreStandard.TryGetProperty("Truncated", out _));

            var focus = bootstrap.GetProperty("Focus");
            Assert.Equal(workspaceAWorkstream.Id, focus.GetProperty("WorkstreamId").GetString());
            Assert.Equal(FocusText, focus.GetProperty("Objective").GetString());
            Assert.Equal(CheckpointText, focus.GetProperty("CheckpointSummary").GetString());
            Assert.Equal(workspaceAWorkstream.Id, bOpen.GetProperty("WorkstreamId").GetString());
            Assert.NotEqual(workspaceBWorkstream.Id, bOpen.GetProperty("WorkstreamId").GetString());

            var workflow = bootstrap.GetProperty("Workflow").EnumerateArray()
                .Select(item => item.GetString())
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .ToArray();
            Assert.NotEmpty(workflow);
            Assert.Contains(workflow, step => step!.Contains("project_checkpoint_append", StringComparison.Ordinal));
            Assert.Contains(workflow, step => step!.Contains("scope=project", StringComparison.Ordinal) &&
                                              step.Contains(ProjectContextConstants.CoreStandardTag, StringComparison.Ordinal));

            var bSearch = await CallToolAsync(clientB, ProjectContextMcpConstants.SearchMemoryToolName, cancellationToken, new Dictionary<string, object?>
            {
                ["sessionId"] = sessionB,
                ["query"] = "standard cross-Harness",
                ["limit"] = 20,
                ["restrictToWorkspace"] = true
            });
            var bResults = bSearch.GetProperty("Results").EnumerateArray().ToArray();
            Assert.Contains(bResults, item => item.GetProperty("Content").GetString() == BWorkspacePrivateText);
            Assert.Contains(bResults, item => item.GetProperty("MemoryId").GetString() == standardMemoryId);
            Assert.DoesNotContain(bResults, item => item.GetProperty("Content").GetString() == AWorkspacePrivateText);
        }
        finally
        {
            using var cleanupTimeout = new CancellationTokenSource(CleanupTimeout);
            await DisposeClientAsync(clientA);
            await DisposeClientAsync(clientB);
            DisposeHttpClient(httpA);
            DisposeHttpClient(httpB);
            if (app is not null)
            {
                await TryCleanupAsync(() => app.StopAsync(cleanupTimeout.Token).WaitAsync(cleanupTimeout.Token));
                await TryCleanupAsync(() => app.DisposeAsync().AsTask().WaitAsync(cleanupTimeout.Token));
            }
            DeleteVerifiedTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Project_context_open_does_not_import_a_sidebar_only_workspace()
    {
        using var timeout = new CancellationTokenSource(AcceptanceTimeout);
        var cancellationToken = timeout.Token;
        var root = Directory.CreateTempSubdirectory("llmgateway-project-mcp-sidebar-import-").FullName;
        var workspace = Path.Combine(root, "workspace");
        var dataDirectories = new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(root, "data"));

        WebApplication? app = null;
        McpClient? client = null;
        HttpClient? http = null;
        try
        {
            Directory.CreateDirectory(workspace);
            var configurationRepository = new SqliteGatewayConfigurationRepository(dataDirectories);
            await configurationRepository.InitializeAsync(cancellationToken);
            await configurationRepository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "setting-up-key",
                "Project context sidebar import setup",
                LocalApiKey.ComputeSecretHash("sk-local-mcp-sidebar-import-setup"),
                true,
                DateTime.UtcNow,
                null), cancellationToken);

            var sidebarRepository = new SqliteInspirationProjectRepository(dataDirectories);
            var sidebarProject = await sidebarRepository.CreateAsync("Sidebar only project", workspace, cancellationToken);
            var projectRepository = new SqliteProjectContextRepository(dataDirectories);
            var credentialService = new ProjectContextCredentialService();
            var (rawKey, hash) = credentialService.GenerateCredential(unbound: true);
            await projectRepository.CreateUnboundCredentialAsync("Fresh client", hash, ProjectContextScopes.DefaultScopes, "synthetic-envelope", null, cancellationToken);

            app = GatewayHost.CreateHost("http://127.0.0.1:0", dataDirectories);
            await app.StartAsync(cancellationToken);
            (client, http) = await ConnectMcpClientAsync(app, rawKey, "sidebar-import-client", cancellationToken);

            var open = await client.CallToolAsync(ProjectContextMcpConstants.OpenToolName,
                new Dictionary<string, object?> { ["workspacePath"] = workspace }, cancellationToken: cancellationToken);
            Assert.True(open.IsError == true);
            Assert.Null(await projectRepository.FindWorkspaceByPathAsync(workspace, cancellationToken));
        }
        finally
        {
            using var cleanupTimeout = new CancellationTokenSource(CleanupTimeout);
            await DisposeClientAsync(client);
            DisposeHttpClient(http);
            if (app is not null)
            {
                await TryCleanupAsync(() => app.StopAsync(cleanupTimeout.Token).WaitAsync(cleanupTimeout.Token));
                await TryCleanupAsync(() => app.DisposeAsync().AsTask().WaitAsync(cleanupTimeout.Token));
            }
            DeleteVerifiedTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Project_context_open_prefers_explicit_workspace_over_the_connection_header()
    {
        using var timeout = new CancellationTokenSource(AcceptanceTimeout);
        var cancellationToken = timeout.Token;
        var root = Directory.CreateTempSubdirectory("llmgateway-project-mcp-workspace-precedence-").FullName;
        var workspaceA = Path.Combine(root, "workspace-a");
        var workspaceB = Path.Combine(root, "workspace-b");
        var dataDirectories = new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(root, "data"));

        WebApplication? app = null;
        McpClient? client = null;
        HttpClient? http = null;
        try
        {
            Directory.CreateDirectory(workspaceA);
            Directory.CreateDirectory(workspaceB);
            var configurationRepository = new SqliteGatewayConfigurationRepository(dataDirectories);
            await configurationRepository.InitializeAsync(cancellationToken);
            await configurationRepository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "setting-up-key",
                "Workspace precedence setup",
                LocalApiKey.ComputeSecretHash("sk-local-mcp-workspace-precedence-setup"),
                true,
                DateTime.UtcNow,
                null), cancellationToken);

            var projectRepository = new SqliteProjectContextRepository(dataDirectories);
            var project = await projectRepository.CreateProjectAsync("Workspace precedence", cancellationToken: cancellationToken);
            var registeredWorkspaceA = await projectRepository.RegisterWorkspaceAsync(project.Id, "machine-a", workspaceA, cancellationToken);
            var registeredWorkspaceB = await projectRepository.RegisterWorkspaceAsync(project.Id, "machine-b", workspaceB, cancellationToken);
            var workspaceAWorkstream = await projectRepository.CreateWorkstreamAsync(
                project.Id,
                "Workspace A precedence",
                "Header workspace",
                "development",
                ["MCP workspace header"],
                ["Header should be a default"],
                workspaceId: registeredWorkspaceA.Id,
                cancellationToken: cancellationToken);
            var workspaceBWorkstream = await projectRepository.CreateWorkstreamAsync(
                project.Id,
                "Workspace B precedence",
                "Explicit workspace",
                "development",
                ["MCP explicit argument"],
                ["Explicit argument should win"],
                workspaceId: registeredWorkspaceB.Id,
                cancellationToken: cancellationToken);
            await projectRepository.UpdateProjectAsync(
                project.Id,
                project.Revision,
                newName: null,
                newDefaultWorkstreamId: workspaceAWorkstream.Id,
                cancellationToken: cancellationToken);
            var (rawKey, keyHash) = new ProjectContextCredentialService().GenerateCredential(unbound: true);
            await projectRepository.CreateUnboundCredentialAsync("workspace-precedence-client", keyHash, ProjectContextScopes.DefaultScopes, "synthetic-envelope", null, cancellationToken);

            app = GatewayHost.CreateHost("http://127.0.0.1:0", dataDirectories);
            await app.StartAsync(cancellationToken);
            (client, http) = await ConnectMcpClientAsync(
                app,
                rawKey,
                "workspace-precedence-client",
                cancellationToken,
                new Dictionary<string, string>
                {
                    [McpManagementCatalog.WorkspaceIdHeaderName] = registeredWorkspaceA.Id
                });

            var open = await CallToolAsync(client, ProjectContextMcpConstants.OpenToolName, cancellationToken,
                new Dictionary<string, object?>
                {
                    ["workspaceId"] = registeredWorkspaceB.Id,
                    ["workstreamId"] = workspaceBWorkstream.Id,
                    ["harnessName"] = "workspace-precedence-harness"
                });

            Assert.Equal(registeredWorkspaceB.Id, open.GetProperty("WorkspaceId").GetString());
            Assert.Equal("Explicit workspace",
                open.GetProperty("Bootstrap").GetProperty("Focus").GetProperty("Objective").GetString());
        }
        finally
        {
            using var cleanupTimeout = new CancellationTokenSource(CleanupTimeout);
            await DisposeClientAsync(client);
            DisposeHttpClient(http);
            if (app is not null)
            {
                await TryCleanupAsync(() => app.StopAsync(cleanupTimeout.Token).WaitAsync(cleanupTimeout.Token));
                await TryCleanupAsync(() => app.DisposeAsync().AsTask().WaitAsync(cleanupTimeout.Token));
            }
            DeleteVerifiedTemporaryRoot(root, "llmgateway-project-mcp-workspace-precedence-");
        }
    }

    [Fact]
    public async Task Project_credentials_discover_only_project_tools_and_reject_host_tools()
    {
        using var timeout = new CancellationTokenSource(AcceptanceTimeout);
        var cancellationToken = timeout.Token;
        var root = Directory.CreateTempSubdirectory("llmgateway-project-mcp-tool-scope-").FullName;
        var workspace = Path.Combine(root, "workspace");
        var dataDirectories = new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(root, "data"));

        WebApplication? app = null;
        McpClient? projectClient = null;
        McpClient? localClient = null;
        HttpClient? projectHttp = null;
        HttpClient? localHttp = null;
        try
        {
            Directory.CreateDirectory(workspace);
            var configurationRepository = new SqliteGatewayConfigurationRepository(dataDirectories);
            await configurationRepository.InitializeAsync(cancellationToken);
            await configurationRepository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "setting-up-key",
                "Tool scope setup",
                LocalApiKey.ComputeSecretHash("sk-local-mcp-tool-scope-setup"),
                true,
                DateTime.UtcNow,
                null), cancellationToken);

            var projectRepository = new SqliteProjectContextRepository(dataDirectories);
            var project = await projectRepository.CreateProjectAsync("Tool scope project", cancellationToken: cancellationToken);
            await projectRepository.RegisterWorkspaceAsync(project.Id, "machine-a", workspace, cancellationToken);
            await configurationRepository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "tool-scope-local-key",
                "Tool scope Local API Key",
                LocalApiKey.ComputeSecretHash("sk-local-mcp-tool-scope"),
                true,
                DateTime.UtcNow,
                null), cancellationToken);
            var (rawKey, keyHash) = new ProjectContextCredentialService().GenerateCredential(unbound: true);
            await projectRepository.CreateUnboundCredentialAsync("tool-scope-client", keyHash, ProjectContextScopes.DefaultScopes, "synthetic-envelope", null, cancellationToken);

            app = GatewayHost.CreateHost("http://127.0.0.1:0", dataDirectories);
            await app.StartAsync(cancellationToken);
            (localClient, localHttp) = await ConnectMcpClientAsync(
                app,
                "sk-local-mcp-tool-scope",
                "tool-scope-local",
                cancellationToken);
            (projectClient, projectHttp) = await ConnectMcpClientAsync(
                app,
                rawKey,
                "tool-scope-project",
                cancellationToken);

            var localToolNames = (await localClient.ListToolsAsync(cancellationToken: cancellationToken))
                .Select(tool => tool.Name)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
            Assert.Contains("describe_image", localToolNames);
            Assert.Contains("web_search", localToolNames);
            Assert.Contains("list_inspiration_projects", localToolNames);
            Assert.Contains("create_inspiration", localToolNames);
            Assert.All(ProjectContextMcpConstants.AllToolNames, name => Assert.DoesNotContain(name, localToolNames));

            (string Path, string Key, string[] Names, string DeniedTool)[] groups =
            [
                ("/mcp/vision", "sk-local-mcp-tool-scope", ["describe_image"], "web_search"),
                ("/mcp/search", "sk-local-mcp-tool-scope", ["web_search"], "list_inspiration_projects"),
                ("/mcp/inspiration", "sk-local-mcp-tool-scope", ["create_inspiration", "list_inspiration_projects"], "describe_image"),
                ("/mcp/project-memory", rawKey, ProjectContextMcpConstants.AllToolNames.Order(StringComparer.Ordinal).ToArray(), "web_search")
            ];
            foreach (var (path, key, names, deniedTool) in groups)
            {
                var (groupClient, groupHttp) = await ConnectMcpClientAsync(app, key, "group-client", cancellationToken, path: path);
                try
                {
                    var groupTools = await groupClient.ListToolsAsync(cancellationToken: cancellationToken);
                    Assert.Equal(names, groupTools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
                    var rejection = await groupClient.CallToolAsync(deniedTool, new Dictionary<string, object?>(), cancellationToken: cancellationToken);
                    Assert.True(rejection.IsError);
                    Assert.Equal("Tool is not accessible in this MCP group.", Assert.Single(rejection.Content.OfType<TextContentBlock>()).Text);
                }
                finally
                {
                    await DisposeClientAsync(groupClient);
                    DisposeHttpClient(groupHttp);
                }
            }

            foreach (var (path, key) in new[] { ("/mcp/vision", rawKey), ("/mcp/project-memory", "sk-local-mcp-tool-scope") })
            {
                using var invalid = new HttpRequestMessage(HttpMethod.Get, app.Urls.First() + path);
                invalid.Headers.Authorization = new("Bearer", key);
                using var response = await localHttp.SendAsync(invalid, cancellationToken);
                Assert.Equal(System.Net.HttpStatusCode.Forbidden, response.StatusCode);
            }
            using var unknown = await localHttp.GetAsync(app.Urls.First() + "/mcp/unknown-group", cancellationToken);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, unknown.StatusCode);

            var projectToolNames = (await projectClient.ListToolsAsync(cancellationToken: cancellationToken))
                .Select(tool => tool.Name)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(
                ProjectContextMcpConstants.AllToolNames.OrderBy(name => name, StringComparer.Ordinal),
                projectToolNames);
            Assert.DoesNotContain("describe_image", projectToolNames);
            Assert.DoesNotContain("web_search", projectToolNames);
            Assert.DoesNotContain("create_inspiration", projectToolNames);

            var rejectedCalls = new Dictionary<string, IReadOnlyDictionary<string, object?>>
            {
                ["describe_image"] = new Dictionary<string, object?>
                {
                    ["image"] = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Y9Zl1sAAAAASUVORK5CYII="
                },
                ["web_search"] = new Dictionary<string, object?> { ["query"] = "blocked search" },
                ["list_inspiration_projects"] = new Dictionary<string, object?>(),
                ["create_inspiration"] = new Dictionary<string, object?> { ["body"] = "blocked inspiration" }
            };
            foreach (var (toolName, arguments) in rejectedCalls)
            {
                var result = await projectClient.CallToolAsync(toolName, arguments, cancellationToken: cancellationToken);
                Assert.True(result.IsError == true, $"Project credential unexpectedly invoked host tool {toolName}.");
                var message = Assert.Single(result.Content!.OfType<TextContentBlock>()).Text;
                Assert.Equal("Tool is not accessible in this MCP group.", message);
            }
        }
        finally
        {
            using var cleanupTimeout = new CancellationTokenSource(CleanupTimeout);
            await DisposeClientAsync(projectClient);
            await DisposeClientAsync(localClient);
            DisposeHttpClient(projectHttp);
            DisposeHttpClient(localHttp);
            if (app is not null)
            {
                await TryCleanupAsync(() => app.StopAsync(cleanupTimeout.Token).WaitAsync(cleanupTimeout.Token));
                await TryCleanupAsync(() => app.DisposeAsync().AsTask().WaitAsync(cleanupTimeout.Token));
            }
            DeleteVerifiedTemporaryRoot(root, "llmgateway-project-mcp-tool-scope-");
        }
    }

    [Fact]
    public async Task Project_context_open_does_not_use_the_workspace_header_from_the_mcp_connection()
    {
        using var timeout = new CancellationTokenSource(AcceptanceTimeout);
        var cancellationToken = timeout.Token;
        var root = Directory.CreateTempSubdirectory("llmgateway-project-mcp-workspace-header-").FullName;
        var workspace = Path.Combine(root, "workspace");
        var dataDirectories = new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(root, "data"));

        WebApplication? app = null;
        McpClient? client = null;
        HttpClient? http = null;
        try
        {
            Directory.CreateDirectory(workspace);
            var configurationRepository = new SqliteGatewayConfigurationRepository(dataDirectories);
            await configurationRepository.InitializeAsync(cancellationToken);
            await configurationRepository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "setting-up-key",
                "Workspace header setup",
                LocalApiKey.ComputeSecretHash("sk-local-mcp-workspace-header-setup"),
                true,
                DateTime.UtcNow,
                null), cancellationToken);

            var projectRepository = new SqliteProjectContextRepository(dataDirectories);
            var project = await projectRepository.CreateProjectAsync("Workspace header handoff", cancellationToken: cancellationToken);
            var registeredWorkspace = await projectRepository.RegisterWorkspaceAsync(project.Id, "machine-a", workspace, cancellationToken);
            await projectRepository.CreateWorkstreamAsync(
                project.Id,
                "Workspace header handoff",
                FocusText,
                "development",
                ["MCP workspace header"],
                ["Open without an explicit workspaceId"],
                workspaceId: registeredWorkspace.Id,
                cancellationToken: cancellationToken);
            var (rawKey, keyHash) = new ProjectContextCredentialService().GenerateCredential(unbound: true);
            await projectRepository.CreateUnboundCredentialAsync("workspace-header-client", keyHash, ProjectContextScopes.DefaultScopes, "synthetic-envelope", null, cancellationToken);

            app = GatewayHost.CreateHost("http://127.0.0.1:0", dataDirectories);
            await app.StartAsync(cancellationToken);
            (client, http) = await ConnectMcpClientAsync(
                app,
                rawKey,
                "workspace-header-client",
                cancellationToken,
                new Dictionary<string, string>
                {
                    [McpManagementCatalog.WorkspaceIdHeaderName] = registeredWorkspace.Id
                }, path: "/mcp/project-memory");

            var open = await client.CallToolAsync(ProjectContextMcpConstants.OpenToolName,
                new Dictionary<string, object?> { ["harnessName"] = "workspace-header-harness" },
                cancellationToken: cancellationToken);
            Assert.True(open.IsError == true);
        }
        finally
        {
            using var cleanupTimeout = new CancellationTokenSource(CleanupTimeout);
            await DisposeClientAsync(client);
            DisposeHttpClient(http);
            if (app is not null)
            {
                await TryCleanupAsync(() => app.StopAsync(cleanupTimeout.Token).WaitAsync(cleanupTimeout.Token));
                await TryCleanupAsync(() => app.DisposeAsync().AsTask().WaitAsync(cleanupTimeout.Token));
            }
            DeleteVerifiedTemporaryRoot(root, "llmgateway-project-mcp-workspace-header-");
        }
    }

    [Fact]
    public async Task Project_context_open_uses_workspace_path_without_conflicting_with_connection_header()
    {
        using var timeout = new CancellationTokenSource(AcceptanceTimeout);
        var cancellationToken = timeout.Token;
        var root = Directory.CreateTempSubdirectory("llmgateway-project-mcp-header-path-").FullName;
        var headerWorkspace = Path.Combine(root, "header-workspace");
        var pathWorkspace = Path.Combine(root, "path-workspace");
        var dataDirectories = new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(root, "data"));

        WebApplication? app = null;
        McpClient? client = null;
        HttpClient? http = null;
        try
        {
            Directory.CreateDirectory(headerWorkspace);
            Directory.CreateDirectory(pathWorkspace);
            var configurationRepository = new SqliteGatewayConfigurationRepository(dataDirectories);
            await configurationRepository.InitializeAsync(cancellationToken);
            await configurationRepository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "setting-up-key",
                "Workspace path precedence setup",
                LocalApiKey.ComputeSecretHash("sk-local-mcp-workspace-path-setup"),
                true,
                DateTime.UtcNow,
                null), cancellationToken);

            var projectRepository = new SqliteProjectContextRepository(dataDirectories);
            var project = await projectRepository.CreateProjectAsync("Workspace path precedence", cancellationToken: cancellationToken);
            var headerBinding = await projectRepository.RegisterWorkspaceAsync(project.Id, "machine-a", headerWorkspace, cancellationToken);
            var pathBinding = await projectRepository.RegisterWorkspaceAsync(project.Id, "machine-a", pathWorkspace, cancellationToken);
            var pathWorkstream = await projectRepository.CreateWorkstreamAsync(
                project.Id,
                "Path workspace",
                "Use the explicit workspace path",
                "development",
                ["MCP project context"],
                ["Workspace path must win over the connection header"],
                workspaceId: pathBinding.Id,
                cancellationToken: cancellationToken);
            await projectRepository.UpdateProjectAsync(
                project.Id,
                project.Revision,
                newName: null,
                newDefaultWorkstreamId: pathWorkstream.Id,
                cancellationToken: cancellationToken);

            var (rawKey, keyHash) = new ProjectContextCredentialService().GenerateCredential(unbound: true);
            await projectRepository.CreateUnboundCredentialAsync("header-path-client", keyHash, ProjectContextScopes.DefaultScopes, "synthetic-envelope", null, cancellationToken);

            app = GatewayHost.CreateHost("http://127.0.0.1:0", dataDirectories);
            await app.StartAsync(cancellationToken);
            (client, http) = await ConnectMcpClientAsync(
                app,
                rawKey,
                "header-path-client",
                cancellationToken,
                new Dictionary<string, string>
                {
                    [McpManagementCatalog.WorkspaceIdHeaderName] = headerBinding.Id
                });

            var open = await CallToolAsync(client, ProjectContextMcpConstants.OpenToolName, cancellationToken,
                new Dictionary<string, object?>
                {
                    ["workspacePath"] = pathWorkspace,
                    ["harnessName"] = "header-path-harness"
                });

            Assert.Equal(pathBinding.Id, open.GetProperty("WorkspaceId").GetString());
            Assert.Equal("Use the explicit workspace path", open.GetProperty("Bootstrap").GetProperty("Focus").GetProperty("Objective").GetString());
        }
        finally
        {
            using var cleanupTimeout = new CancellationTokenSource(CleanupTimeout);
            await DisposeClientAsync(client);
            DisposeHttpClient(http);
            if (app is not null)
            {
                await TryCleanupAsync(() => app.StopAsync(cleanupTimeout.Token).WaitAsync(cleanupTimeout.Token));
                await TryCleanupAsync(() => app.DisposeAsync().AsTask().WaitAsync(cleanupTimeout.Token));
            }
            DeleteVerifiedTemporaryRoot(root, "llmgateway-project-mcp-header-path-");
        }
    }

    private static async Task<(McpClient Client, HttpClient TransportHttpClient)> ConnectMcpClientAsync(
        WebApplication app,
        string apiKey,
        string clientName,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? additionalHeaders = null,
        string path = "/mcp")
    {
        if (path == "/mcp" && apiKey.StartsWith(ProjectContextConstants.UnboundCredentialPrefix, StringComparison.Ordinal))
            path = "/mcp/project-memory";
        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer " + apiKey,
            ["Accept"] = "application/json, text/event-stream"
        };
        foreach (var (name, value) in additionalHeaders ?? new Dictionary<string, string>())
            headers[name] = value;

        var transportHttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(app.Urls.First() + path),
                TransportMode = HttpTransportMode.StreamableHttp,
                Name = clientName,
                ConnectionTimeout = TimeSpan.FromSeconds(15),
                AdditionalHeaders = headers
            },
            transportHttpClient,
            NullLoggerFactory.Instance,
            ownsHttpClient: false);
        var client = await McpClient.CreateAsync(
            transport,
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = clientName, Version = "1.0.0" },
                InitializationTimeout = TimeSpan.FromSeconds(15)
            },
            NullLoggerFactory.Instance,
            cancellationToken);
        return (client, transportHttpClient);
    }


    private static async Task<JsonElement> CallToolAsync(
        McpClient client,
        string toolName,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, object?> arguments)
    {
        var result = await client.CallToolAsync(toolName, arguments, cancellationToken: cancellationToken);
        Assert.False(result.IsError == true,
            result.Content is null
                ? "MCP tool returned an error without content."
                : System.Text.Json.JsonSerializer.Serialize(result.Content));
        var text = Assert.Single(result.Content!.OfType<TextContentBlock>()).Text;
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task DisposeClientAsync(McpClient? client)
    {
        if (client is null)
            return;
        await TryCleanupAsync(async () => await client.DisposeAsync());
    }

    private static void DisposeHttpClient(HttpClient? client)
    {
        try
        {
            client?.Dispose();
        }
        catch
        {
            // Continue cleanup so the next resource is still released.
        }
    }

    private static async Task TryCleanupAsync(Func<Task> cleanup)
    {
        try
        {
            await cleanup();
        }
        catch
        {
            // Cleanup is best effort and must not replace the acceptance result.
        }
    }

    private static void DeleteVerifiedTemporaryRoot(string root, string expectedPrefix = "llmgateway-project-mcp-handoff-")
    {
        try
        {
            var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (string.Equals(Path.GetDirectoryName(fullRoot), tempRoot, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(fullRoot).StartsWith(expectedPrefix, StringComparison.Ordinal))
            {
                Directory.Delete(fullRoot, recursive: true);
            }
        }
        catch
        {
            // A failed test may still hold a file handle; never delete an unverified path.
        }
    }
}
