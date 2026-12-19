using System.Text.Json;
using LLMGateway.App;
using LLMGateway.Server.Mcp;

namespace LLMGateway.Tests;

public sealed class McpCredentialDialogPresentationTests
{
    private const string FakeLocalKey = "sk-local-unit-test-fake-0123456789";
    private const string FakeProjectKey = "sk-project-unit-test-fake-0123456789";

    [Fact]
    public void FormatOptions_ExposeCodexDshAndGenericJsonInOrder()
    {
        Assert.Equal(
            [McpConnectionFormat.CodexToml, McpConnectionFormat.DshJson, McpConnectionFormat.ClaudeJson],
            McpCredentialDialogPresentation.FormatOptions.Select(option => option.Format));
        Assert.Equal(
            ["Codex 添加条目 / TOML", "DSH 添加条目 / 配置", "通用 JSON（Claude 等）"],
            McpCredentialDialogPresentation.FormatOptions.Select(option => option.DisplayName));
        Assert.Equal(
            ["复制 Codex TOML", "复制 DSH 配置", "复制 JSON"],
            McpCredentialDialogPresentation.FormatOptions.Select(option => option.PrimaryButtonText));
    }

    [Theory]
    [InlineData(McpCredentialKind.LocalApiKey, null, null, "LG-MCP", "http://127.0.0.1:8317/mcp")]
    [InlineData(McpCredentialKind.LocalApiKey, McpToolGroup.Vision, null, "LG-Vision", "http://127.0.0.1:8317/mcp/vision")]
    [InlineData(McpCredentialKind.LocalApiKey, McpToolGroup.Search, null, "LG-Search", "http://127.0.0.1:8317/mcp/search")]
    [InlineData(McpCredentialKind.LocalApiKey, McpToolGroup.Inspiration, null, "LG-Inspiration", "http://127.0.0.1:8317/mcp/inspiration")]
    [InlineData(McpCredentialKind.ProjectCredential, null, null, "LG-Project", "http://127.0.0.1:8317/mcp")]
    [InlineData(McpCredentialKind.ProjectCredential, McpToolGroup.ProjectMemory, null, "LG-ProjectMemory", "http://127.0.0.1:8317/mcp/project-memory")]
    public void DshFields_MatchVerifiedFormOrderAndLabels_ForEveryGroup(
        McpCredentialKind credentialKind,
        McpToolGroup? group,
        string? projectId,
        string expectedName,
        string expectedUrl)
    {
        var rawKey = credentialKind == McpCredentialKind.ProjectCredential ? FakeProjectKey : FakeLocalKey;
        var state = new McpCredentialDialogState(8317, credentialKind, rawKey, group, projectId);
        state.SelectedFormat = McpConnectionFormat.DshJson;

        Assert.False(state.ShowCodexPanel);
        Assert.True(state.ShowDshPanel);
        Assert.Equal("复制 DSH 配置", state.PrimaryButtonText);
        Assert.Equal(expectedName, state.DshEntry.ServerName);
        Assert.Equal(expectedUrl, state.DshEntry.Url);
        Assert.True(McpManagementCatalog.IsValidDshServerName(state.DshEntry.ServerName));

        var fields = state.DshFields;
        Assert.Equal(
            ["名称", "连接方式", "URL", "认证", "令牌", "请求头（可选）"],
            fields.Select(field => field.Label));
        Assert.Equal(
            [
                "McpDshField_Name",
                "McpDshField_Transport",
                "McpDshField_Url",
                "McpDshField_Auth",
                "McpDshField_Token",
                "McpDshField_Headers"
            ],
            fields.Select(field => field.AutomationId));
        Assert.Equal(expectedName, fields[0].Value);
        Assert.Equal(expectedName, fields[0].CopyPayload);
        Assert.Equal("URL（streamable-http）", fields[1].Value);
        Assert.Equal(expectedUrl, fields[2].Value);
        Assert.Equal(expectedUrl, fields[2].CopyPayload);
        Assert.Equal("Bearer 令牌", fields[3].Value);
        Assert.False(fields[4].IsOptional);
        Assert.True(fields[4].IsSecret);
        Assert.Equal(rawKey, fields[4].CopyPayload);
        Assert.True(fields[5].IsOptional);
        Assert.True(fields[5].IsSecret);
        Assert.Equal("Bearer " + rawKey, fields[5].CopyPayload);
        Assert.Contains("留空", fields[5].Hint, StringComparison.Ordinal);

        Assert.DoesNotContain(McpManagementCatalog.WorkspaceIdHeaderName, state.RawConfigurationText, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(state.RawConfigurationText);
        var server = json.RootElement.GetProperty("servers").GetProperty(expectedName);
        Assert.Equal("streamable-http", server.GetProperty("transport").GetString());
        Assert.Equal(expectedUrl, server.GetProperty("url").GetString());
        Assert.Equal("Bearer " + rawKey, server.GetProperty("headers").GetProperty("Authorization").GetString());
        Assert.False(server.TryGetProperty("oauth", out _));
    }

    [Fact]
    public void SecretMasking_RevealAndReMask_ProtectDisplayWhilePreservingExplicitCopyPayloads()
    {
        var state = new McpCredentialDialogState(
            8317,
            McpCredentialKind.ProjectCredential,
            FakeProjectKey,
            McpToolGroup.ProjectMemory,
            "proj-alpha");

        Assert.Equal(McpConnectionFormat.CodexToml, state.SelectedFormat);
        Assert.True(state.ShowCodexPanel);
        Assert.False(state.ShowDshPanel);
        Assert.False(state.RevealSecret);
        Assert.DoesNotContain(FakeProjectKey, state.DisplayedRawKey, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeProjectKey, state.DisplayedCodexAuthorizationLine, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeProjectKey, state.DisplayedConfigurationText, StringComparison.Ordinal);

        state.SelectedFormat = McpConnectionFormat.DshJson;
        var maskedDshFields = state.DshFields;
        Assert.DoesNotContain(FakeProjectKey, maskedDshFields[4].Value, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeProjectKey, maskedDshFields[5].Value, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeProjectKey, state.DisplayedConfigurationText, StringComparison.Ordinal);
        Assert.Equal(FakeProjectKey, maskedDshFields[4].CopyPayload);
        Assert.Equal("Bearer " + FakeProjectKey, maskedDshFields[5].CopyPayload);
        Assert.Contains(FakeProjectKey, state.RawConfigurationText, StringComparison.Ordinal);

        state.RevealSecret = true;
        var revealedDshFields = state.DshFields;
        Assert.Equal(FakeProjectKey, revealedDshFields[4].Value);
        Assert.Equal("Authorization: Bearer " + FakeProjectKey, revealedDshFields[5].Value);
        Assert.Contains(FakeProjectKey, state.DisplayedConfigurationText, StringComparison.Ordinal);

        state.RevealSecret = false;
        Assert.DoesNotContain(FakeProjectKey, state.DshFields[4].Value, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeProjectKey, state.DshFields[5].Value, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeProjectKey, state.DisplayedConfigurationText, StringComparison.Ordinal);

        state.SelectedFormat = McpConnectionFormat.ClaudeJson;
        Assert.False(state.ShowCodexPanel);
        Assert.False(state.ShowDshPanel);
        Assert.Equal("复制 JSON", state.PrimaryButtonText);
        Assert.DoesNotContain(FakeProjectKey, state.DisplayedConfigurationText, StringComparison.Ordinal);
        Assert.Contains(FakeProjectKey, state.RawConfigurationText, StringComparison.Ordinal);
        using var claudeJson = JsonDocument.Parse(state.RawConfigurationText);
        var claudeServer = claudeJson.RootElement.GetProperty("mcpServers").GetProperty("LG-ProjectMemory");
        Assert.Equal("http", claudeServer.GetProperty("type").GetString());
        Assert.Equal("Bearer " + FakeProjectKey, claudeServer.GetProperty("headers").GetProperty("Authorization").GetString());
    }

    [Fact]
    public void MaskSecret_HandlesShortValuesWithoutThrowing()
    {
        Assert.Equal("******", McpCredentialDialogPresentation.MaskSecret("short1"));
        Assert.Equal("**********", McpCredentialDialogPresentation.MaskSecret("1234567890"));
        Assert.Equal("sk-loc****************6789", McpCredentialDialogPresentation.MaskSecret("sk-local-01234567890123456789"));
    }
}
