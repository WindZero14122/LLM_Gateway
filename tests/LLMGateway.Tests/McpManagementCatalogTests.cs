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
    public void GenerateConnectionJson_Creates_Portable_Project_Configuration()
    {
        const string key = "sk-project-test-key";

        using var json = JsonDocument.Parse(_catalog.GenerateConnectionJson(
            14567, McpCredentialKind.ProjectCredential, key));
        var server = json.RootElement.GetProperty("mcpServers").GetProperty("LLMGateway-Project");

        Assert.Equal("http", server.GetProperty("type").GetString());
        Assert.Equal("http://127.0.0.1:14567/mcp", server.GetProperty("url").GetString());
        Assert.Equal("Bearer " + key, server.GetProperty("headers").GetProperty("Authorization").GetString());
        Assert.Equal("Authorization", Assert.Single(server.GetProperty("headers").EnumerateObject()).Name);
        Assert.False(server.TryGetProperty("workspaceId", out _));
    }

    [Fact]
    public void GenerateConnectionText_CodexJson_Uses_Http_And_Only_Project_Authorization()
    {
        const string key = "sk-project-test-key";

        var text = _catalog.GenerateConnectionText(
            9234,
            McpCredentialKind.ProjectCredential,
            key,
            McpConnectionFormat.CodexJson);
        using var json = JsonDocument.Parse(text);
        var server = json.RootElement.GetProperty("mcpServers").GetProperty("LLMGateway-Project");

        Assert.Equal("http", server.GetProperty("type").GetString());
        Assert.Equal("Bearer " + key, server.GetProperty("headers").GetProperty("Authorization").GetString());
        Assert.Equal("Authorization", Assert.Single(server.GetProperty("headers").EnumerateObject()).Name);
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
    public void CodexEntry_ProjectNamesAreStableAndDistinctAndMatchExport()
    {
        var catalog = new McpManagementCatalog();
        const string key = "sk-project-test-credential";
        const int port = 8317;
        var a = McpManagementCatalog.GetCodexEntry(port, McpCredentialKind.ProjectCredential,
            McpToolGroup.ProjectMemory, "project-a");
        var b = McpManagementCatalog.GetCodexEntry(port, McpCredentialKind.ProjectCredential,
            McpToolGroup.ProjectMemory, "project-b");
        var t = McpManagementCatalog.GenerateCodexToml(port, McpCredentialKind.ProjectCredential, key,
            McpToolGroup.ProjectMemory, "project-a");
        Assert.Equal(a, McpManagementCatalog.GetCodexEntry(port, McpCredentialKind.ProjectCredential,
            McpToolGroup.ProjectMemory, "project-a"));
        Assert.NotEqual(a.ServerName, b.ServerName);
        Assert.Equal("http://127.0.0.1:8317/mcp/project-memory", a.Url);
        Assert.Contains($"[mcp_servers.{a.ServerName}]", t);
        Assert.Contains($"[mcp_servers.{a.ServerName}.http_headers]", t);
        Assert.Contains($"url = \"{a.Url}\"", t);
        Assert.Contains($"Authorization = \"Bearer {key}\"", t);
        Assert.DoesNotContain(McpManagementCatalog.WorkspaceIdHeaderName, t);
        Assert.DoesNotContain(b.ServerName, t);

        var local = McpManagementCatalog.GetCodexEntry(port, McpCredentialKind.LocalApiKey, McpToolGroup.Search);
        var ignoredProjectId = McpManagementCatalog.GetCodexEntry(port, McpCredentialKind.LocalApiKey,
            McpToolGroup.Search, "project-a");
        Assert.Equal(local, ignoredProjectId);
        Assert.DoesNotContain("Authorization", a.ToString());
        Assert.NotEmpty(catalog.GenerateConnectionJson(port, McpCredentialKind.ProjectCredential, key,
            McpConnectionFormat.ClaudeJson, McpToolGroup.ProjectMemory));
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
    public void GenerateConnectionText_CodexToml_Includes_Project_Authorization_Without_Workspace()
    {
        const string key = "sk-project-test-key";

        var text = _catalog.GenerateConnectionText(
            9234,
            McpCredentialKind.ProjectCredential,
            key,
            McpConnectionFormat.CodexToml);

        Assert.Contains("[mcp_servers.LLMGateway-Project]", text, StringComparison.Ordinal);
        Assert.Contains("url = \"http://127.0.0.1:9234/mcp\"", text, StringComparison.Ordinal);
        Assert.Contains("[mcp_servers.LLMGateway-Project.http_headers]", text, StringComparison.Ordinal);
        Assert.Contains("Authorization = \"Bearer " + key + "\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain(McpManagementCatalog.WorkspaceIdHeaderName, text, StringComparison.Ordinal);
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
        var expectedUrl = GatewayHost.BuildMcpEndpointUrl(port);

        foreach (var format in Enum.GetValues<McpConnectionFormat>())
        {
            var text = _catalog.GenerateConnectionText(port, credentialKind, bearerKey, format);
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
                    Assert.Contains($"[mcp_servers.{expectedServerName}.http_headers]", lines);
                Assert.DoesNotContain(McpManagementCatalog.WorkspaceIdHeaderName, text, StringComparison.Ordinal);
            }
            else
            {
                using var json = JsonDocument.Parse(text);
                var server = Assert.Single(json.RootElement.GetProperty("mcpServers").EnumerateObject());
                actualServerName = server.Name;
                actualUrl = server.Value.GetProperty("url").GetString();

                var headers = server.Value.GetProperty("headers");
                Assert.Equal("Bearer " + bearerKey, headers.GetProperty("Authorization").GetString());
                Assert.False(headers.TryGetProperty(McpManagementCatalog.WorkspaceIdHeaderName, out _));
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
    public void GenerateConnectionJson_Rejects_Mismatched_Credential()
    {
        Assert.Throws<ArgumentException>(() =>
            _catalog.GenerateConnectionJson(8317, McpCredentialKind.LocalApiKey, "sk-project-test-key"));
        Assert.Throws<ArgumentException>(() =>
            _catalog.GenerateConnectionJson(8317, McpCredentialKind.ProjectCredential, "sk-local-test-key"));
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
            var text = _catalog.GenerateConnectionText(9234, credential, project ? "sk-project-test" : "sk-local-test", format, group);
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
            Assert.DoesNotContain(McpManagementCatalog.WorkspaceIdHeaderName, text, StringComparison.Ordinal);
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
