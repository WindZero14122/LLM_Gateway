using System.Net;
using LLMGateway.Core;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.ProjectContext;
using LLMGateway.Server;
using LLMGateway.Server.Mcp;
using LLMGateway.Server.ProgressChecks;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LLMGateway.Tests;

public sealed class ProgressCheckMcpTests
{
    private const string LocalKey = "sk-local-progress-mcp-fixture";
    private const string TempPrefix = "llmgateway-progress-mcp-";

    [Theory]
    [InlineData("127.0.0.1", "local", "/mcp", false, true)]
    [InlineData("::1", "local", "/mcp", false, true)]
    [InlineData("::ffff:127.0.0.1", "local", "/mcp", false, true)]
    [InlineData("192.0.2.2", "local", "/mcp", false, false)]
    [InlineData(null, "local", "/mcp", false, false)]
    [InlineData("127.0.0.1", "local", "/mcp", true, false)]
    [InlineData("127.0.0.1", "codex", "/mcp", false, false)]
    [InlineData("127.0.0.1", null, "/mcp", false, false)]
    [InlineData("127.0.0.1", "project", "/mcp", false, false)]
    [InlineData("127.0.0.1", "local", "/mcp/search", false, false)]
    [InlineData("127.0.0.1", "local", "/not-mcp", false, false)]
    public void Stop_policy_checks_actual_connection_authentication_and_scope(
        string? address, string? authentication, string path, bool browserOrigin, bool allowed)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = address is not null ? IPAddress.Parse(address) : null;
        context.Request.Path = path;
        // A forwarded loopback value is not evidence about the actual connection.
        context.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
        if (browserOrigin)
            context.Request.Headers.Origin = "https://example.invalid";
        if (authentication == "local")
            GatewayAuthenticationPartitionAccessor.Set(context, GatewayAuthenticationPartition.ForLocalApiKey("fixture"));
        else if (authentication == "codex")
            GatewayAuthenticationPartitionAccessor.Set(context, GatewayAuthenticationPartition.ForCodexClientToken("fixture"));

        var state = new ProjectContextMcpCredentialState
        {
            Group = path == "/mcp/search" ? McpToolGroup.Search : null,
            Credential = authentication == "project" ? new ContextCredential(
                "fixture", "project-a", "local test", "fake-hash", [], true, DateTime.UnixEpoch, null) : null
        };
        Assert.Equal(allowed, ProgressCheckTools.IsAllowed(context, state));
        Assert.False(ProgressCheckTools.IsAllowed(context, null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Desktop_tool_can_be_called_only_from_authenticated_loopback_legacy_route(bool desktop)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cancellationToken = cts.Token;
        var temp = Directory.CreateTempSubdirectory(TempPrefix);
        var root = temp.FullName;
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(root, "data"));
        var controller = desktop ? new ProgressCheckController() : null;
        try
        {
            var config = new SqliteGatewayConfigurationRepository(directories);
            await config.InitializeAsync(cancellationToken);
            await config.UpsertLocalApiKeyAsync(new StoredLocalApiKey("fixture-key", "Progress MCP fixture",
                LocalApiKey.ComputeSecretHash(LocalKey), true, DateTime.UtcNow, null), cancellationToken);

            var repository = new SqliteProjectContextRepository(directories);
            var project = await repository.CreateProjectAsync("Fixture project", cancellationToken: cancellationToken);
            var (projectKey, hash) = new ProjectContextCredentialService().GenerateCredential(unbound: true);
            await repository.CreateUnboundCredentialAsync("Project MCP fixture", hash,
                ProjectContextScopes.DefaultScopes, "synthetic-envelope", null, cancellationToken);

            await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories, controller);
            await app.StartAsync(cancellationToken);
            var endpoint = app.Urls.First();

            if (controller is not null)
            {
                Assert.True(controller.TryArm(TimeSpan.FromHours(1), (_, _) =>
                    throw new InvalidOperationException("No real send is permitted for this test.")));
                foreach (var (path, key) in new[] { ("/mcp/search", LocalKey), ("/mcp/project-memory", projectKey) })
                {
                    await using var rejected = await ConnectAsync(endpoint + path, key, cancellationToken);
                    Assert.DoesNotContain(await rejected.ListToolsAsync(cancellationToken: cancellationToken),
                        tool => tool.Name == ProgressCheckTools.StopToolName);
                    var response = await rejected.CallToolAsync(ProgressCheckTools.StopToolName,
                        new Dictionary<string, object?>(), cancellationToken: cancellationToken);
                    Assert.True(response.IsError);
                    Assert.Equal(ProgressCheckState.Armed, controller.State);
                }
            }

            await using var local = await ConnectAsync(endpoint + "/mcp", LocalKey, cancellationToken);
            var localTools = await local.ListToolsAsync(cancellationToken: cancellationToken);
            Assert.Contains(localTools, tool => tool.Name == "web_search");
            Assert.Equal(desktop, localTools.Any(tool => tool.Name == ProgressCheckTools.StopToolName));
            if (controller is not null)
            {
                for (var count = 0; count < 2; count++)
                {
                    var response = await local.CallToolAsync(ProgressCheckTools.StopToolName,
                        new Dictionary<string, object?>(), cancellationToken: cancellationToken);
                    Assert.False(response.IsError == true);
                    Assert.Equal("stopped", Assert.Single(response.Content.OfType<TextContentBlock>()).Text);
                    Assert.Equal(ProgressCheckState.Stopped, controller.State);
                }
            }

            await app.StopAsync(cancellationToken);
        }
        finally
        {
            if (controller is not null)
                await controller.StopAsync();

            var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (string.Equals(Path.GetDirectoryName(fullRoot), tempRoot, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(fullRoot).StartsWith(TempPrefix, StringComparison.Ordinal))
            {
                // Windows SQLite may still hold pooled handles if the transport was torn down early.
                try { Directory.Delete(fullRoot, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static Task<McpClient> ConnectAsync(string endpoint, string key, CancellationToken cancellationToken)
        => McpClient.CreateAsync(
            new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(endpoint),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + key }
            }),
            cancellationToken: cancellationToken);
}
