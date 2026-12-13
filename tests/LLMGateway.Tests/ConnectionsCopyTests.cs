using System.Xml.Linq;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class ConnectionsCopyTests
{
    [Fact]
    public void Connections_navigation_state_normalizes_tabs_and_preserves_section_visibility()
    {
        Assert.Equal(ConnectionsNavigationState.McpTab, ConnectionsNavigationState.NormalizeTab(null));
        Assert.Equal(ConnectionsNavigationState.McpTab, ConnectionsNavigationState.NormalizeTab("unknown"));
        Assert.Equal(ConnectionsNavigationState.CodexTab, ConnectionsNavigationState.NormalizeTab("Codex"));
        Assert.Equal(ConnectionsNavigationState.DshTab, ConnectionsNavigationState.NormalizeTab("dsh"));
        Assert.Equal(ConnectionsNavigationState.TodoTab, ConnectionsNavigationState.NormalizeTab("todo"));

        Assert.True(ConnectionsNavigationState.IsGroupVisible(true, "codex", ConnectionsNavigationState.CodexTab));
        Assert.False(ConnectionsNavigationState.IsGroupVisible(true, "codex", ConnectionsNavigationState.McpTab));
        Assert.False(ConnectionsNavigationState.IsGroupVisible(false, "codex", ConnectionsNavigationState.CodexTab));
    }

    [Fact]
    public void Connections_page_has_horizontal_selector_bar_and_preserves_mounted_groups()
    {
        var repoRoot = FindRepositoryRoot();
        var appDir = Path.Combine(repoRoot, "src", "LLMGateway.App");
        var mainPageXaml = File.ReadAllText(Path.Combine(appDir, "MainPage.xaml"));
        var mainPageCode = File.ReadAllText(Path.Combine(appDir, "MainPage.xaml.cs"));
        var mcpCode = File.ReadAllText(Path.Combine(appDir, "MainPage.McpManagement.cs"));

        var doc = XDocument.Parse(mainPageXaml);
        var x = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        var ns = doc.Root!.Name.Namespace;
        var connectionsSection = doc.Descendants()
            .Single(el => (string?)el.Attribute(x + "Name") == "ConnectionsSection");

        var selectorBar = connectionsSection.Descendants(ns + "SelectorBar")
            .Single(el => (string?)el.Attribute(x + "Name") == "ConnectionsTabs");
        var tags = selectorBar.Elements(ns + "SelectorBarItem")
            .Select(el => (string?)el.Attribute("Tag") ?? string.Empty)
            .ToArray();
        Assert.Equal(ConnectionsNavigationState.OrderedTabTags, tags);

        foreach (var groupName in new[]
        {
            "ConnectionsMcpGroup",
            "ConnectionsCodexGroup",
            "ConnectionsDshGroup",
            "ConnectionsTodoGroup"
        })
        {
            Assert.Contains(connectionsSection.Descendants(), el => (string?)el.Attribute(x + "Name") == groupName);
        }

        var mcpGroup = connectionsSection.Descendants()
            .Single(el => (string?)el.Attribute(x + "Name") == "ConnectionsMcpGroup");
        Assert.Equal("McpManagementCard", (string?)Assert.Single(mcpGroup.Elements(ns + "Border")).Attribute(x + "Name"));
        Assert.DoesNotContain("SettingsApiBaseUrlText", mainPageXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SettingsApiBaseUrlText", mainPageCode, StringComparison.Ordinal);
        Assert.Contains("CopyApiBaseUrlButton", mainPageXaml, StringComparison.Ordinal);
        Assert.Contains("ConnectionsTabs_SelectionChanged", mainPageCode, StringComparison.Ordinal);
        Assert.Contains("SelectConnectionsSubview(ConnectionsNavigationState.McpTab);", mcpCode, StringComparison.Ordinal);
    }

    [Fact]
    public void Connections_page_preserves_automation_ids_and_consequences_without_defensive_filler()
    {
        var repoRoot = FindRepositoryRoot();
        var appDir = Path.Combine(repoRoot, "src", "LLMGateway.App");
        var mainPageXaml = File.ReadAllText(Path.Combine(appDir, "MainPage.xaml"));
        var codexPanelXaml = File.ReadAllText(Path.Combine(appDir, "Controls", "CodexConnectionPanel.xaml"));
        var codexContextCode = File.ReadAllText(Path.Combine(appDir, "MainPage.CodexContextWindow.cs"));
        var mainPageCode = File.ReadAllText(Path.Combine(appDir, "MainPage.xaml.cs"));

        var doc = XDocument.Parse(mainPageXaml);
        var x = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        var connectionsSection = doc.Descendants()
            .Single(el => (string?)el.Attribute(x + "Name") == "ConnectionsSection");
        var connectionsText = connectionsSection.ToString();

        foreach (var requiredId in new[]
        {
            "McpManagementCard",
            "McpEndpointText",
            "McpEnabledSwitch",
            "McpManagementRefreshButton",
            "McpProjectContextPanel",
            "McpProjectCombo",
            "McpWorkspaceCombo",
            "McpCredentialNameTextBox",
            "McpIssueCredentialButton",
            "McpCredentialItemsControl"
        })
        {
            Assert.Contains(requiredId, connectionsText, StringComparison.Ordinal);
        }

        foreach (var requiredCodexId in new[]
        {
            "CodexIntegrationApplyButton",
            "CodexIntegrationRestoreButton",
            "CodexPortableContextSwitch",
            "CodexUnifiedContextSwitch",
            "CodexUnifiedContextComboBox",
            "CodexModelOrderList",
            "CodexSubagentModeComboBox",
            "CodexQuotaProtectionSwitch",
            "CodexIntegrationHelpExpander"
        })
        {
            Assert.Contains(requiredCodexId, codexPanelXaml, StringComparison.Ordinal);
        }

        // Preserve key permission, backup, and restart consequences.
        Assert.Contains("Local API Key", connectionsText, StringComparison.Ordinal);
        Assert.Contains("cordis.patch.yml.bak-llm-gateway", connectionsText, StringComparison.Ordinal);
        Assert.Contains("Client Secret", connectionsText, StringComparison.Ordinal);
        Assert.Contains("\u91cd\u542f Codex", codexPanelXaml, StringComparison.Ordinal);
        Assert.Contains("DPAPI", codexPanelXaml, StringComparison.Ordinal);

        // Defensive/apologetic filler must stay removed.
        Assert.DoesNotContain("\u5426\u5219\u8bf7\u7b49\u540e\u7eed\u7248\u672c", mainPageCode, StringComparison.Ordinal);
        Assert.DoesNotContain("\u4e0a\u4e0b\u6587\u9884\u7b97\u5c1a\u672a\u9a8c\u8bc1", codexContextCode, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        for (var current = AppContext.BaseDirectory; !string.IsNullOrEmpty(current); current = Directory.GetParent(current)?.FullName)
        {
            if (File.Exists(Path.Combine(current, "LLMGateway.slnx")))
                return current;
        }

        throw new DirectoryNotFoundException("Could not locate the LLM Gateway repository root.");
    }
}
