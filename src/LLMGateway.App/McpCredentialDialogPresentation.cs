using LLMGateway.Server.Mcp;

namespace LLMGateway.App;

internal sealed record McpDialogFormatOption(
    McpConnectionFormat Format,
    string DisplayName,
    string PrimaryButtonText);

internal sealed record McpOnboardingField(
    string AutomationId,
    string Label,
    string Value,
    bool IsOptional = false,
    bool IsSecret = false,
    string? CopyButtonAutomationId = null,
    string? CopyButtonLabel = null,
    string? CopyPayload = null,
    string? Hint = null);

internal static class McpCredentialDialogPresentation
{
    public const string DefaultRevealLabel = "显示密钥";
    public const string DshNavigationHint = "DSH → 插件 → 连接器 → 添加 MCP 服务器。";
    public const string DshFooterHint = "不要选择 OAuth，也不需要工作区 ID 请求头；如需参考底层 dsh-mcp-manager 配置，可查看或复制下方 JSON。不要把含密钥的条目贴进对话或提交到仓库。";
    public const string CodexNavigationHint = "Codex → 设置 → MCP 服务器 → 添加服务器。";
    public const string CodexFooterHint = "如果客户端没有 HTTP 标头输入框，复制下方 TOML 到本机 ~/.codex/config.toml 后重启。不要把含密钥的条目贴进对话或提交到仓库。";

    public static IReadOnlyList<McpDialogFormatOption> FormatOptions { get; } =
    [
        new(McpConnectionFormat.CodexToml, "Codex 添加条目 / TOML", "复制 Codex TOML"),
        new(McpConnectionFormat.DshJson, "DSH 添加条目 / 配置", "复制 DSH 配置"),
        new(McpConnectionFormat.ClaudeJson, "通用 JSON（Claude 等）", "复制 JSON")
    ];

    public static McpDialogFormatOption GetFormatOption(McpConnectionFormat format) =>
        FormatOptions.FirstOrDefault(option => option.Format == format) ?? FormatOptions[0];

    public static string MaskSecret(string value)
    {
        if (value.Length <= 10)
            return new string('*', value.Length);
        return value[..6] + new string('*', Math.Min(16, value.Length - 10)) + value[^4..];
    }

    public static string MaskSecretText(string value, string secret) =>
        string.IsNullOrEmpty(secret)
            ? value
            : value.Replace(secret, MaskSecret(secret), StringComparison.Ordinal);
}

internal sealed class McpCredentialDialogState
{
    private readonly McpManagementCatalog _catalog;
    private readonly int _port;
    private readonly McpToolGroup? _group;
    private readonly string? _projectId;
    private McpConnectionFormat _selectedFormat = McpConnectionFormat.CodexToml;

    public McpCredentialDialogState(
        int port,
        McpCredentialKind credentialKind,
        string rawKey,
        McpToolGroup? group,
        string? projectId = null,
        McpManagementCatalog? catalog = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65_535);
        ArgumentException.ThrowIfNullOrWhiteSpace(rawKey);
        _port = port;
        CredentialKind = credentialKind;
        RawKey = rawKey;
        _group = group;
        _projectId = projectId;
        _catalog = catalog ?? new McpManagementCatalog();
        CodexEntry = McpManagementCatalog.GetCodexEntry(port, credentialKind, group, projectId);
        DshEntry = McpManagementCatalog.GetDshEntry(port, credentialKind, group, projectId);
    }

    public McpCredentialKind CredentialKind { get; }
    public string RawKey { get; }
    public McpCodexEntry CodexEntry { get; }
    public McpDshEntry DshEntry { get; }
    public bool RevealSecret { get; set; }

    public McpConnectionFormat SelectedFormat
    {
        get => _selectedFormat;
        set
        {
            if (!Enum.IsDefined(value))
                throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown MCP connection format.");
            _selectedFormat = value;
        }
    }

    public bool ShowCodexPanel => _selectedFormat == McpConnectionFormat.CodexToml;
    public bool ShowDshPanel => _selectedFormat == McpConnectionFormat.DshJson;
    public string PrimaryButtonText => McpCredentialDialogPresentation.GetFormatOption(_selectedFormat).PrimaryButtonText;
    public string AuthorizationHeaderValue => "Bearer " + RawKey;
    public string DisplayedRawKey => RevealSecret ? RawKey : McpCredentialDialogPresentation.MaskSecret(RawKey);
    public string DisplayedCodexAuthorizationLine => $"HTTP 标头：Authorization: Bearer {DisplayedRawKey}";

    public string RawConfigurationText =>
        _catalog.GenerateConnectionText(_port, CredentialKind, RawKey, _selectedFormat, _group, _projectId);

    public string DisplayedConfigurationText =>
        RevealSecret
            ? RawConfigurationText
            : McpCredentialDialogPresentation.MaskSecretText(RawConfigurationText, RawKey);

    public string DshNavigationHint => McpCredentialDialogPresentation.DshNavigationHint;
    public string DshFooterHint => McpCredentialDialogPresentation.DshFooterHint;

    public IReadOnlyList<McpOnboardingField> DshFields =>
    [
        new(
            AutomationId: "McpDshField_Name",
            Label: "名称",
            Value: DshEntry.ServerName,
            CopyButtonAutomationId: "McpDshCopyNameButton",
            CopyButtonLabel: "复制名称",
            CopyPayload: DshEntry.ServerName),
        new(
            AutomationId: "McpDshField_Transport",
            Label: "连接方式",
            Value: $"{DshEntry.UiTransportLabel}（{DshEntry.Transport}）"),
        new(
            AutomationId: "McpDshField_Url",
            Label: "URL",
            Value: DshEntry.Url,
            CopyButtonAutomationId: "McpDshCopyUrlButton",
            CopyButtonLabel: "复制 URL",
            CopyPayload: DshEntry.Url),
        new(
            AutomationId: "McpDshField_Auth",
            Label: "认证",
            Value: DshEntry.UiAuthLabel,
            Hint: "选择“Bearer 令牌”（不要选 OAuth）。"),
        new(
            AutomationId: "McpDshField_Token",
            Label: "令牌",
            Value: DisplayedRawKey,
            IsSecret: true,
            CopyButtonAutomationId: "McpDshCopyTokenButton",
            CopyButtonLabel: "复制令牌",
            CopyPayload: RawKey,
            Hint: "填入原始密钥（不含 Bearer 前缀）；DSH 保存后会自动写入 Authorization: Bearer 请求头。"),
        new(
            AutomationId: "McpDshField_Headers",
            Label: "请求头（可选）",
            Value: $"Authorization: Bearer {DisplayedRawKey}",
            IsOptional: true,
            IsSecret: true,
            CopyButtonAutomationId: "McpDshCopyAuthorizationButton",
            CopyButtonLabel: "复制 Authorization 标头值",
            CopyPayload: AuthorizationHeaderValue,
            Hint: "使用“Bearer 令牌”认证时此处留空，不要再重复添加 Authorization 请求头。仅当认证选“无”或手动配置 dsh-mcp-manager headers 时，添加 Authorization 并粘贴此标头值（在表单中勾选“作为密钥”）。")
    ];
}
