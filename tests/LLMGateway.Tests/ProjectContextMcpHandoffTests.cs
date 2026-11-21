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
            var (rawKeyA, hashA) = credentialService.GenerateCredential();
            var (rawKeyB, hashB) = credentialService.GenerateCredential();
            await projectRepository.CreateCredentialAsync(
                project.Id,
                "Client A",
                hashA,
                ProjectContextScopes.DefaultScopes,
                cancellationToken: cancellationToken);
            await projectRepository.CreateCredentialAsync(
                project.Id,
                "Client B",
                hashB,
                ProjectContextScopes.DefaultScopes,
                cancellationToken: cancellationToken);

            app = GatewayHost.CreateHost("http://127.0.0.1:0", dataDirectories);
            await app.StartAsync(cancellationToken);

            (clientA, httpA) = await ConnectMcpClientAsync(app, rawKeyA, "client-a", cancellationToken);
            (clientB, httpB) = await ConnectMcpClientAsync(app, rawKeyB, "client-b", cancellationToken);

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
    public async Task Project_context_open_imports_a_sidebar_workspace_before_the_project_memory_page_loads()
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
            var (rawKey, hash) = credentialService.GenerateCredential();
            await projectRepository.CreateCredentialAsync(
                sidebarProject.Id,
                "Fresh client",
                hash,
                ProjectContextScopes.DefaultScopes,
                cancellationToken: cancellationToken);

            app = GatewayHost.CreateHost("http://127.0.0.1:0", dataDirectories);
            await app.StartAsync(cancellationToken);
            (client, http) = await ConnectMcpClientAsync(app, rawKey, "sidebar-import-client", cancellationToken);

            var open = await CallToolAsync(client, ProjectContextMcpConstants.OpenToolName, cancellationToken,
                new Dictionary<string, object?>
                {
                    ["workspacePath"] = workspace,
                    ["harnessName"] = "fresh-default-harness"
                });

            Assert.Equal(sidebarProject.Id, open.GetProperty("ProjectId").GetString());
            Assert.False(string.IsNullOrWhiteSpace(open.GetProperty("WorkspaceId").GetString()));
            Assert.Equal("Development",
                open.GetProperty("Bootstrap").GetProperty("Focus").GetProperty("Phase").GetString());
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

    private static async Task<(McpClient Client, HttpClient TransportHttpClient)> ConnectMcpClientAsync(
        WebApplication app,
        string apiKey,
        string clientName,
        CancellationToken cancellationToken)
    {
        var transportHttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(app.Urls.First() + "/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                Name = clientName,
                ConnectionTimeout = TimeSpan.FromSeconds(15),
                AdditionalHeaders = new Dictionary<string, string>
                {
                    ["Authorization"] = "Bearer " + apiKey,
                    ["Accept"] = "application/json, text/event-stream"
                }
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
            result.Content is null ? null : string.Join("\n", result.Content.OfType<TextContentBlock>().Select(item => item.Text)));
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

    private static void DeleteVerifiedTemporaryRoot(string root)
    {
        try
        {
            var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (string.Equals(Path.GetDirectoryName(fullRoot), tempRoot, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(fullRoot).StartsWith("llmgateway-project-mcp-handoff-", StringComparison.Ordinal))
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
