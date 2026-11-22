using System.Text.Json;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Server;
using LLMGateway.Server.Mcp;

namespace LLMGateway.Tests;

public sealed class McpManagementCatalogTests
{
    private readonly McpManagementCatalog _catalog = new();

    [Fact]
    public void Catalog_Lists_Registered_Local_And_Project_Tools_With_Settings_Destinations()
    {
        var localItems = _catalog.Items.Where(item => item.CredentialKind == McpCredentialKind.LocalApiKey).ToArray();
        var projectItems = _catalog.Items.Where(item => item.CredentialKind == McpCredentialKind.ProjectCredential).ToArray();

        Assert.Equal(12, _catalog.Items.Length);
        Assert.Equal(
            new[]
            {
                ProtocolName(nameof(ImageRecognitionTools.DescribeImageAsync)),
                ProtocolName(nameof(SearchTools.WebSearchAsync)),
                ProtocolName(nameof(InspirationTools.ListInspirationProjectsAsync)),
                ProtocolName(nameof(InspirationTools.CreateInspirationAsync))
            }.OrderBy(name => name, StringComparer.Ordinal),
            localItems.Select(item => item.ToolName).OrderBy(name => name, StringComparer.Ordinal));
        Assert.Equal(ProjectContextMcpConstants.AllToolNames.OrderBy(name => name, StringComparer.Ordinal),
            projectItems.Select(item => item.ToolName).OrderBy(name => name, StringComparer.Ordinal));

        Assert.Equal(
            new[]
            {
                "识别图片", "网页搜索", "列出灵感项目", "创建灵感", "打开项目上下文", "读取项目文档",
                "读取项目变更", "追加开发检查点", "提议项目变更", "保存项目记忆", "搜索项目记忆", "归档项目记忆"
            },
            _catalog.Items.Select(item => item.DisplayName));
        Assert.All(_catalog.Items, item =>
        {
            Assert.False(string.IsNullOrWhiteSpace(item.ToolName));
            Assert.False(string.IsNullOrWhiteSpace(item.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(item.Description));
            Assert.False(string.IsNullOrWhiteSpace(item.ParameterSummary));
            Assert.EndsWith("。", item.Description, StringComparison.Ordinal);
        });

        Assert.Equal(McpSettingsDestination.VisionModels, Find("describe_image").SettingsDestination);
        Assert.Equal(McpSettingsDestination.SearchProxy, Find("web_search").SettingsDestination);
        Assert.All(localItems.Where(item => item.ToolName is "list_inspiration_projects" or "create_inspiration"),
            item => Assert.Equal(McpSettingsDestination.InspirationSidebar, item.SettingsDestination));
        Assert.All(projectItems.Where(item => item.ToolName is "project_memory_store" or "project_memory_search" or "project_memory_forget"),
            item => Assert.Equal(McpSettingsDestination.ProjectMemory, item.SettingsDestination));
        Assert.Contains(McpSettingsDestination.McpGeneral, Enum.GetValues<McpSettingsDestination>());
    }

    [Fact]
    public void Catalog_Items_Are_Immutable_And_Do_Not_Contain_Credentials()
    {
        const string secret = "sk-local-never-store-this";

        Assert.True(_catalog.Items.IsDefaultOrEmpty is false);
        Assert.DoesNotContain(_catalog.Items, item =>
            item.ToolName.Contains(secret, StringComparison.Ordinal) ||
            item.DisplayName.Contains(secret, StringComparison.Ordinal) ||
            item.Description.Contains(secret, StringComparison.Ordinal) ||
            item.ParameterSummary.Contains(secret, StringComparison.Ordinal));

        var replacement = _catalog.Items.SetItem(0, _catalog.Items[0] with { ToolName = secret });
        Assert.NotEqual(secret, _catalog.Items[0].ToolName);
        Assert.Equal(secret, replacement[0].ToolName);
    }

    [Fact]
    public void GenerateConnectionJson_Creates_Loopback_Local_Mcp_Configuration()
    {
        const string key = "sk-local-test-key";

        using var json = JsonDocument.Parse(_catalog.GenerateConnectionJson(9234, McpCredentialKind.LocalApiKey, key));
        var server = json.RootElement.GetProperty("mcpServers").GetProperty("LLMGateway-MCP");

        Assert.Equal("http", server.GetProperty("type").GetString());
        Assert.Equal(GatewayHost.BuildMcpEndpointUrl(9234), server.GetProperty("url").GetString());
        Assert.Equal("http://127.0.0.1:9234/mcp", server.GetProperty("url").GetString());
        Assert.Equal("Bearer " + key, server.GetProperty("headers").GetProperty("Authorization").GetString());
        Assert.False(server.TryGetProperty("workspaceId", out _));
    }

    [Fact]
    public void GenerateConnectionJson_Creates_Project_Configuration_With_Workspace()
    {
        const string key = "sk-project-test-key";
        const string workspaceId = "workspace-123";

        using var json = JsonDocument.Parse(_catalog.GenerateConnectionJson(
            14567, McpCredentialKind.ProjectCredential, key, workspaceId));
        var server = json.RootElement.GetProperty("mcpServers").GetProperty("LLMGateway-Project");

        Assert.Equal("http", server.GetProperty("type").GetString());
        Assert.Equal("http://127.0.0.1:14567/mcp", server.GetProperty("url").GetString());
        Assert.Equal("Bearer " + key, server.GetProperty("headers").GetProperty("Authorization").GetString());
        Assert.Equal(workspaceId, server.GetProperty("headers").GetProperty(McpManagementCatalog.WorkspaceIdHeaderName).GetString());
        Assert.False(server.TryGetProperty("workspaceId", out _));
    }

    [Fact]
    public void GenerateConnectionText_CodexJson_Uses_Http_Transport_And_Preserves_Project_Headers()
    {
        const string key = "sk-project-test-key";
        const string workspaceId = "workspace-123";

        var text = _catalog.GenerateConnectionText(
            9234,
            McpCredentialKind.ProjectCredential,
            key,
            workspaceId,
            McpConnectionFormat.CodexJson);
        using var json = JsonDocument.Parse(text);
        var server = json.RootElement.GetProperty("mcpServers").GetProperty("LLMGateway-Project");

        Assert.Equal("http", server.GetProperty("type").GetString());
        Assert.Equal("Bearer " + key, server.GetProperty("headers").GetProperty("Authorization").GetString());
        Assert.Equal(workspaceId, server.GetProperty("headers").GetProperty(McpManagementCatalog.WorkspaceIdHeaderName).GetString());
    }

    [Fact]
    public void GenerateConnectionText_Local_CodexJson_Uses_Http_Transport_Without_Workspace_Header()
    {
        const string key = "sk-local-test-key";

        var text = _catalog.GenerateConnectionText(
            9234,
            McpCredentialKind.LocalApiKey,
            key,
            format: McpConnectionFormat.CodexJson);
        using var json = JsonDocument.Parse(text);
        var server = json.RootElement.GetProperty("mcpServers").GetProperty("LLMGateway-MCP");

        Assert.Equal("http", server.GetProperty("type").GetString());
        Assert.Equal("Bearer " + key, server.GetProperty("headers").GetProperty("Authorization").GetString());
        Assert.False(server.GetProperty("headers").TryGetProperty(McpManagementCatalog.WorkspaceIdHeaderName, out _));
    }

    [Fact]
    public void GenerateConnectionText_Local_CodexToml_Includes_Authorization_Without_Workspace_Header()
    {
        const string key = "sk-local-test-key";

        var text = _catalog.GenerateConnectionText(
            9234,
            McpCredentialKind.LocalApiKey,
            key,
            format: McpConnectionFormat.CodexToml);

        Assert.Contains("[mcp_servers.LLMGateway-MCP]", text, StringComparison.Ordinal);
        Assert.Contains("url = \"http://127.0.0.1:9234/mcp\"", text, StringComparison.Ordinal);
        Assert.Contains("http_headers = { Authorization = \"Bearer " + key + "\" }", text, StringComparison.Ordinal);
        Assert.DoesNotContain(McpManagementCatalog.WorkspaceIdHeaderName, text, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateConnectionText_CodexToml_Includes_Authorization_And_Workspace_Headers()
    {
        const string key = "sk-project-test-key";
        const string workspaceId = "workspace-123";

        var text = _catalog.GenerateConnectionText(
            9234,
            McpCredentialKind.ProjectCredential,
            key,
            workspaceId,
            McpConnectionFormat.CodexToml);

        Assert.Contains("[mcp_servers.LLMGateway-Project]", text, StringComparison.Ordinal);
        Assert.Contains("url = \"http://127.0.0.1:9234/mcp\"", text, StringComparison.Ordinal);
        Assert.Contains("[mcp_servers.LLMGateway-Project.http_headers]", text, StringComparison.Ordinal);
        Assert.Contains("Authorization = \"Bearer " + key + "\"", text, StringComparison.Ordinal);
        Assert.Contains(McpManagementCatalog.WorkspaceIdHeaderName + " = \"" + workspaceId + "\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateConnectionText_CodexToml_Escapes_Quoted_Project_Workspace()
    {
        const string key = "sk-project-test-key";
        const string workspaceId = "workspace\\\"quoted";

        var text = _catalog.GenerateConnectionText(
            9234,
            McpCredentialKind.ProjectCredential,
            key,
            workspaceId,
            McpConnectionFormat.CodexToml);

        Assert.Contains(McpManagementCatalog.WorkspaceIdHeaderName + " = \"workspace\\\\\\\"quoted\"", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(McpCredentialKind.LocalApiKey, "LLMGateway-MCP", "sk-local-test-key")]
    [InlineData(McpCredentialKind.ProjectCredential, "LLMGateway-Project", "sk-project-test-key")]
    public void GenerateConnectionText_Produces_One_Stable_Server_Per_Credential_Kind_In_Each_Format(
        McpCredentialKind credentialKind,
        string expectedServerName,
        string bearerKey)
    {
        const int port = 9234;
        const string workspaceId = "workspace-123";
        var expectedUrl = GatewayHost.BuildMcpEndpointUrl(port);

        foreach (var format in Enum.GetValues<McpConnectionFormat>())
        {
            var text = _catalog.GenerateConnectionText(port, credentialKind, bearerKey, workspaceId, format);
            string actualServerName;
            string? actualUrl;

            if (format == McpConnectionFormat.CodexToml)
            {
                var lines = text.Split(Environment.NewLine, StringSplitOptions.None);
                var serverNames = lines
                    .Where(line => line.StartsWith("[mcp_servers.", StringComparison.Ordinal) &&
                                   line.EndsWith("]", StringComparison.Ordinal))
                    .Select(line => line["[mcp_servers.".Length..^1])
                    .Where(name => !name.Contains('.', StringComparison.Ordinal))
                    .ToArray();

                Assert.Equal(new[] { expectedServerName }, serverNames);
                actualServerName = Assert.Single(serverNames);

                var urlLine = Assert.Single(lines, line => line.StartsWith("url = ", StringComparison.Ordinal));
                const string urlPrefix = "url = \"";
                Assert.StartsWith(urlPrefix, urlLine, StringComparison.Ordinal);
                Assert.EndsWith("\"", urlLine, StringComparison.Ordinal);
                actualUrl = urlLine[urlPrefix.Length..^1];

                if (credentialKind == McpCredentialKind.ProjectCredential)
                {
                    Assert.Contains($"[mcp_servers.{expectedServerName}.http_headers]", lines);
                    Assert.Contains(
                        McpManagementCatalog.WorkspaceIdHeaderName + $" = \"{workspaceId}\"",
                        lines);
                }
                else
                {
                    Assert.DoesNotContain(lines, line =>
                        line.StartsWith(McpManagementCatalog.WorkspaceIdHeaderName + " = ", StringComparison.Ordinal));
                }
            }
            else
            {
                using var json = JsonDocument.Parse(text);
                var server = Assert.Single(json.RootElement.GetProperty("mcpServers").EnumerateObject());
                actualServerName = server.Name;
                actualUrl = server.Value.GetProperty("url").GetString();

                var headers = server.Value.GetProperty("headers");
                if (credentialKind == McpCredentialKind.ProjectCredential)
                {
                    Assert.Equal(workspaceId,
                        headers.GetProperty(McpManagementCatalog.WorkspaceIdHeaderName).GetString());
                }
                else
                {
                    Assert.False(headers.TryGetProperty(McpManagementCatalog.WorkspaceIdHeaderName, out _));
                }
            }

            Assert.Equal(expectedServerName, actualServerName);
            Assert.Equal(expectedUrl, actualUrl);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public void GenerateConnectionJson_Rejects_Invalid_Ports(int port)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            _catalog.GenerateConnectionJson(port, McpCredentialKind.LocalApiKey, "sk-local-test-key"));
    }

    [Fact]
    public void GenerateConnectionJson_Rejects_Mismatched_Credential_And_Missing_Workspace()
    {
        Assert.Throws<ArgumentException>(() =>
            _catalog.GenerateConnectionJson(8317, McpCredentialKind.LocalApiKey, "sk-project-test-key"));
        Assert.Throws<ArgumentException>(() =>
            _catalog.GenerateConnectionJson(8317, McpCredentialKind.ProjectCredential, "sk-project-test-key"));
        Assert.Throws<ArgumentException>(() =>
            _catalog.GenerateConnectionJson(8317, McpCredentialKind.ProjectCredential, "sk-local-test-key", "workspace-123"));
    }

    [Fact]
    public void GroupedExports_HaveUniqueServerNamesAndEndpointsAcrossAllFormats()
    {
        var groups = new[]
        {
            (McpToolGroup.Vision, "LLMGateway-Vision", "/mcp/vision"),
            (McpToolGroup.Search, "LLMGateway-Search", "/mcp/search"),
            (McpToolGroup.Inspiration, "LLMGateway-Inspiration", "/mcp/inspiration"),
            (McpToolGroup.ProjectMemory, "LLMGateway-ProjectMemory", "/mcp/project-memory")
        };
        Assert.Equal(_catalog.Items.Select(item => item.ToolName).Order(StringComparer.Ordinal),
            groups.SelectMany(group => _catalog.ItemsForGroup(group.Item1)).Select(item => item.ToolName).Order(StringComparer.Ordinal));
        foreach (var (group, serverName, path) in groups)
        foreach (var format in Enum.GetValues<McpConnectionFormat>())
        {
            var project = group == McpToolGroup.ProjectMemory;
            var credential = project ? McpCredentialKind.ProjectCredential : McpCredentialKind.LocalApiKey;
            var text = _catalog.GenerateConnectionText(9234, credential, project ? "sk-project-test" : "sk-local-test", "workspace-123", format, group);
            var url = "http://127.0.0.1:9234" + path;
            if (format == McpConnectionFormat.CodexToml)
            {
                Assert.StartsWith($"[mcp_servers.{serverName}]", text, StringComparison.Ordinal);
                Assert.Contains($"url = \"{url}\"", text, StringComparison.Ordinal);
            }
            else
            {
                using var json = JsonDocument.Parse(text);
                var server = Assert.Single(json.RootElement.GetProperty("mcpServers").EnumerateObject());
                Assert.Equal(serverName, server.Name);
                Assert.Equal(url, server.Value.GetProperty("url").GetString());
            }
            Assert.Equal(project, text.Contains(McpManagementCatalog.WorkspaceIdHeaderName, StringComparison.Ordinal));
        }
        Assert.Throws<ArgumentException>(() => _catalog.GenerateConnectionText(9234, McpCredentialKind.LocalApiKey, "sk-local-test", group: McpToolGroup.ProjectMemory));
    }

    private McpToolCatalogItem Find(string name) => _catalog.Items.Single(item => item.ToolName == name);

    private static string ProtocolName(string methodName)
    {
        const string asyncSuffix = "Async";
        var publicName = methodName.EndsWith(asyncSuffix, StringComparison.Ordinal)
            ? methodName[..^asyncSuffix.Length]
            : methodName;
        return JsonNamingPolicy.SnakeCaseLower.ConvertName(publicName);
    }
}
