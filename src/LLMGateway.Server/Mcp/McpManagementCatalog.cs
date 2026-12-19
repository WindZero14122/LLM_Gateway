using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure;

namespace LLMGateway.Server.Mcp;

public enum McpCredentialKind
{
    LocalApiKey,
    ProjectCredential
}

public enum McpSettingsDestination
{
    VisionModels,
    SearchProxy,
    InspirationSidebar,
    ProjectMemory,
    McpGeneral,
    None
}

public enum McpConnectionFormat
{
    ClaudeJson,
    CodexJson,
    CodexToml,
    DshJson
}

public enum McpToolGroup { Vision, Search, Inspiration, ProjectMemory }

public sealed record McpToolCatalogItem(
    string ToolName,
    string DisplayName,
    string Description,
    McpCredentialKind CredentialKind,
    string ParameterSummary,
    McpSettingsDestination SettingsDestination);

public sealed record McpCodexEntry(string ServerName, string Url);

public sealed record McpDshEntry(
    string ServerName,
    string Transport,
    string UiTransportLabel,
    string Url,
    string UiAuthLabel);

public sealed class McpManagementCatalog
{
    private const string LocalServerName = "LG-MCP";
    private const string ProjectServerName = "LG-Project";
    public const int MaxServerNameLength = 32;
    public const string DshTransportName = "streamable-http";
    public const string DshUiTransportLabel = "URL";
    public const string DshUiAuthLabel = "Bearer 令牌";
    public const string AuthorizationHeaderName = "Authorization";
    public const string WorkspaceIdHeaderName = "X-LLMGateway-Workspace-Id";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly ImmutableArray<McpToolCatalogItem> CatalogItems =
    [
        new("describe_image", "识别图片", "读取图片并返回结构化内容描述。", McpCredentialKind.LocalApiKey,
            "image 必填；prompt 可选。", McpSettingsDestination.VisionModels),
        new("web_search", "网页搜索", "聚合已配置的搜索来源，返回网页结果与可选正文。", McpCredentialKind.LocalApiKey,
            "query 必填；count、searchDepth、timeRange、includeRawContent 可选。", McpSettingsDestination.SearchProxy),
        new("list_inspiration_projects", "列出灵感项目", "列出可用于归档灵感的侧边栏项目。", McpCredentialKind.LocalApiKey,
            "无参数。", McpSettingsDestination.InspirationSidebar),
        new("create_inspiration", "创建灵感", "将灵感内容保存到网关的灵感库。", McpCredentialKind.LocalApiKey,
            "body 必填；title、priority、projectId 可选。", McpSettingsDestination.InspirationSidebar),
        new(ProjectContextMcpConstants.OpenToolName, "打开项目上下文", "为当前工作区建立项目上下文会话并返回规范、目标和交接摘要。", McpCredentialKind.ProjectCredential,
            "workspaceId 或 workspacePath；clientSessionKey、workstreamId、task、phase、moduleTags、targetPaths、harnessName 可选。", McpSettingsDestination.None),
        new(ProjectContextMcpConstants.ReadDocumentToolName, "读取项目文档", "按会话读取已登记项目文档，支持分页。", McpCredentialKind.ProjectCredential,
            "sessionId、documentId 必填；pageToken 可选。", McpSettingsDestination.None),
        new(ProjectContextMcpConstants.ChangesToolName, "读取项目变更", "按事件游标读取项目上下文变更。", McpCredentialKind.ProjectCredential,
            "sessionId、afterCursor 必填；limit 可选。", McpSettingsDestination.None),
        new(ProjectContextMcpConstants.AppendCheckpointToolName, "追加开发检查点", "记录工作流检查点、完成项、阻塞和后续步骤。", McpCredentialKind.ProjectCredential,
            "sessionId、idempotencyKey、summary 必填；completed、remaining、blockers、nextSteps、changedPaths 可选。", McpSettingsDestination.None),
        new(ProjectContextMcpConstants.ProposeChangeToolName, "提议项目变更", "提交带目标版本校验的项目上下文变更提案。", McpCredentialKind.ProjectCredential,
            "sessionId、idempotencyKey、targetKind、proposedPayloadJson、justification、expectedRevision 必填；targetId 可选。", McpSettingsDestination.None),
        new(ProjectContextMcpConstants.StoreMemoryToolName, "保存项目记忆", "保存项目共享或当前工作区范围的长期记忆。", McpCredentialKind.ProjectCredential,
            "sessionId、content 必填；tags、scope 可选。", McpSettingsDestination.ProjectMemory),
        new(ProjectContextMcpConstants.SearchMemoryToolName, "搜索项目记忆", "按语义和关键词检索项目记忆。", McpCredentialKind.ProjectCredential,
            "sessionId、query 必填；limit、minScore、restrictToWorkspace 可选。", McpSettingsDestination.ProjectMemory),
        new(ProjectContextMcpConstants.ForgetMemoryToolName, "归档项目记忆", "在当前项目范围内归档指定记忆。", McpCredentialKind.ProjectCredential,
            "sessionId、memoryId 必填。", McpSettingsDestination.ProjectMemory)
    ];

    public ImmutableArray<McpToolCatalogItem> Items => CatalogItems;

    public ImmutableArray<McpToolCatalogItem> ItemsForGroup(McpToolGroup group) =>
        CatalogItems.Where(item => IsToolInGroup(group, item.ToolName)).ToImmutableArray();

    internal static bool IsToolInGroup(McpToolGroup group, string name) => group switch
    {
        McpToolGroup.Vision => name == "describe_image",
        McpToolGroup.Search => name == "web_search",
        McpToolGroup.Inspiration => name is "list_inspiration_projects" or "create_inspiration",
        McpToolGroup.ProjectMemory => ProjectContextMcpConstants.AllToolNames.Contains(name),
        _ => false
    };

    internal static (string Path, string ServerName, McpCredentialKind CredentialKind) GetGroupConnection(McpToolGroup group) => group switch
    {
        McpToolGroup.Vision => ("/mcp/vision", "LG-Vision", McpCredentialKind.LocalApiKey),
        McpToolGroup.Search => ("/mcp/search", "LG-Search", McpCredentialKind.LocalApiKey),
        McpToolGroup.Inspiration => ("/mcp/inspiration", "LG-Inspiration", McpCredentialKind.LocalApiKey),
        McpToolGroup.ProjectMemory => ("/mcp/project-memory", "LG-ProjectMemory", McpCredentialKind.ProjectCredential),
        _ => throw new ArgumentOutOfRangeException(nameof(group))
    };

    private static (string Url, string ServerName) GetConnection(int port, McpCredentialKind credentialKind, McpToolGroup? group)
    {
        if (group is not { } toolGroup)
            return (GatewayHost.BuildMcpEndpointUrl(port), credentialKind == McpCredentialKind.ProjectCredential ? ProjectServerName : LocalServerName);

        var connection = GetGroupConnection(toolGroup);
        if (connection.CredentialKind != credentialKind)
            throw new ArgumentException("The credential kind does not match the MCP tool group.", nameof(credentialKind));
        return (GatewayHost.BuildListenUrl(port) + connection.Path, connection.ServerName);
    }

    public string GenerateConnectionJson(
        int port,
        McpCredentialKind credentialKind,
        string bearerKey,
        McpConnectionFormat format = McpConnectionFormat.ClaudeJson,
        McpToolGroup? group = null,
        string? projectId = null)
    {
        if (format == McpConnectionFormat.CodexToml)
            return GenerateCodexToml(port, credentialKind, bearerKey, group, projectId);
        if (format == McpConnectionFormat.DshJson)
            return GenerateDshConfigJson(port, credentialKind, bearerKey, group, projectId);

        if (!Enum.IsDefined(format))
            throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown MCP connection format.");
        ValidateConnectionArguments(port, credentialKind, bearerKey, group);
        var (url, serverName) = GetConnection(port, credentialKind, group);

        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [AuthorizationHeaderName] = "Bearer " + bearerKey
        };
        var server = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["type"] = "http",
            ["url"] = url,
            ["headers"] = headers
        };

        var configuration = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["mcpServers"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                [serverName] = server
            }
        };

        return JsonSerializer.Serialize(configuration, JsonOptions);
    }

    public string GenerateConnectionText(
        int port,
        McpCredentialKind credentialKind,
        string bearerKey,
        McpConnectionFormat format = McpConnectionFormat.ClaudeJson,
        McpToolGroup? group = null,
        string? projectId = null) =>
        format switch
        {
            McpConnectionFormat.CodexToml => GenerateCodexToml(port, credentialKind, bearerKey, group, projectId),
            McpConnectionFormat.DshJson => GenerateDshConfigJson(port, credentialKind, bearerKey, group, projectId),
            _ => GenerateConnectionJson(port, credentialKind, bearerKey, format, group, projectId)
        };

    private static (string ServerName, string Url) ResolveEntry(
        int port,
        McpCredentialKind credentialKind,
        McpToolGroup? group,
        string? projectId)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65_535);
        if (!Enum.IsDefined(credentialKind))
            throw new ArgumentOutOfRangeException(nameof(credentialKind), credentialKind, "Unknown MCP credential kind.");
        var (url, serverName) = GetConnection(port, credentialKind, group);
        if (credentialKind == McpCredentialKind.ProjectCredential && !string.IsNullOrWhiteSpace(projectId))
        {
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(projectId));
            // 6 bytes = 12 hex chars keeps LG-ProjectMemory-<hash> at 29 chars (<= DSH 32-char limit).
            serverName += "-" + Convert.ToHexString(digest.AsSpan(0, 6)).ToLowerInvariant();
        }
        return (serverName, url);
    }

    public static bool IsValidDshServerName(string? serverName)
    {
        if (string.IsNullOrEmpty(serverName) || serverName.Length > MaxServerNameLength)
            return false;

        foreach (var ch in serverName)
        {
            if (ch is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-'))
                return false;
        }
        return true;
    }

    public static string NormalizeDshServerNameKey(string serverName)
    {
        var raw = $"MCP_{serverName}_".ToUpperInvariant();
        var buffer = new char[raw.Length];
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            buffer[i] = ch is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' ? ch : '_';
        }
        return new string(buffer);
    }

    public static McpCodexEntry GetCodexEntry(
        int port,
        McpCredentialKind credentialKind,
        McpToolGroup? group = null,
        string? projectId = null)
    {
        var (serverName, url) = ResolveEntry(port, credentialKind, group, projectId);
        return new McpCodexEntry(serverName, url);
    }

    public static McpDshEntry GetDshEntry(
        int port,
        McpCredentialKind credentialKind,
        McpToolGroup? group = null,
        string? projectId = null)
    {
        var (serverName, url) = ResolveEntry(port, credentialKind, group, projectId);
        return new McpDshEntry(serverName, DshTransportName, DshUiTransportLabel, url, DshUiAuthLabel);
    }

    public static string GenerateDshConfigJson(
        int port,
        McpCredentialKind credentialKind,
        string bearerKey,
        McpToolGroup? group = null,
        string? projectId = null)
    {
        ValidateConnectionArguments(port, credentialKind, bearerKey, group);
        var entry = GetDshEntry(port, credentialKind, group, projectId);

        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [AuthorizationHeaderName] = "Bearer " + bearerKey
        };
        var server = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["transport"] = entry.Transport,
            ["url"] = entry.Url,
            ["headers"] = headers
        };

        var configuration = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["servers"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                [entry.ServerName] = server
            }
        };

        return JsonSerializer.Serialize(configuration, JsonOptions);
    }

    public static string GenerateCodexToml(
        int port,
        McpCredentialKind credentialKind,
        string bearerKey,
        McpToolGroup? group = null,
        string? projectId = null)
    {
        ValidateConnectionArguments(port, credentialKind, bearerKey, group);
        var (serverName, url) = GetCodexEntry(port, credentialKind, group, projectId);
        var lines = new List<string>
        {
            $"[mcp_servers.{serverName}]",
            $"url = \"{url}\"",
            "enabled = true"
        };
        if (credentialKind == McpCredentialKind.ProjectCredential)
        {
            lines.Add(string.Empty);
            lines.Add($"[mcp_servers.{serverName}.http_headers]");
            lines.Add($"Authorization = \"Bearer {EscapeToml(bearerKey)}\"");
        }
        else
        {
            lines.Add($"http_headers = {{ Authorization = \"Bearer {EscapeToml(bearerKey)}\" }}");
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static void ValidateConnectionArguments(
        int port,
        McpCredentialKind credentialKind,
        string bearerKey, McpToolGroup? group)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65_535);
        if (!Enum.IsDefined(credentialKind))
            throw new ArgumentOutOfRangeException(nameof(credentialKind), credentialKind, "Unknown MCP credential kind.");
        ArgumentException.ThrowIfNullOrWhiteSpace(bearerKey);
        if (bearerKey.StartsWith(ProjectContextConstants.UnboundCredentialPrefix, StringComparison.Ordinal))
        {
            if (credentialKind == McpCredentialKind.ProjectCredential && group == McpToolGroup.ProjectMemory)
                return;
            throw new ArgumentException("Project memory credentials require the dedicated project-memory endpoint.", nameof(bearerKey));
        }
        var expectedPrefix = credentialKind == McpCredentialKind.ProjectCredential
            ? ProjectContextConstants.ProjectCredentialPrefix
            : LocalApiKeyService.Prefix;
        if (!bearerKey.StartsWith(expectedPrefix, StringComparison.Ordinal))
            throw new ArgumentException("The bearer key prefix does not match the selected credential kind.", nameof(bearerKey));
    }

    private static string EscapeToml(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}
