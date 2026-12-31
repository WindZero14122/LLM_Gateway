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
        Assert.Equal(ConnectionsNavigationState.GeminiTab, ConnectionsNavigationState.NormalizeTab(" Gemini "));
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
            "ConnectionsGeminiGroup",
            "ConnectionsTodoGroup"
        })
        {
            Assert.Contains(connectionsSection.Descendants(), el => (string?)el.Attribute(x + "Name") == groupName);
        }

        var mcpGroup = connectionsSection.Descendants()
            .Single(el => (string?)el.Attribute(x + "Name") == "ConnectionsMcpGroup");
        Assert.Equal(new[] { "McpManagementCard", "McpToolCatalogItemsControl", "McpProjectMemoryCard", "MediaMcpCard" },
            mcpGroup.Elements().Select(element => (string?)element.Attribute(x + "Name")).ToArray());
        var catalog = mcpGroup.Element(ns + "ItemsControl")!;
        var categorySurface = Assert.Single(catalog.Element(ns + "ItemsControl.ItemTemplate")!
            .Element(ns + "DataTemplate")!.Elements(ns + "Border"));
        Assert.Equal("MaterialCard_Loaded", (string?)categorySurface.Attribute("Loaded"));
        Assert.Equal("MaterialCard_Unloaded", (string?)categorySurface.Attribute("Unloaded"));
        var projectCard = Assert.Single(mcpGroup.Elements(ns + "Border"),
            element => (string?)element.Attribute(x + "Name") == "McpProjectMemoryCard");
        Assert.Equal("McpProjectContextPanel", (string?)projectCard.Elements().Single().Attribute(x + "Name"));
        Assert.Equal("MaterialCard_Loaded", (string?)projectCard.Attribute("Loaded"));
        var mediaCard = mcpGroup.Elements().Last();
        Assert.Equal("MediaMcpCard_Loaded", (string?)mediaCard.Attribute("Loaded"));
        Assert.Equal("MaterialCard_Unloaded", (string?)mediaCard.Attribute("Unloaded"));
        var mediaCode = File.ReadAllText(Path.Combine(appDir, "MainPage.MediaMcp.cs"));
        Assert.Contains("MaterialCard_Loaded(sender, e);", mediaCode, StringComparison.Ordinal);
        var toolDetails = Assert.Single(mediaCard.Descendants(ns + "Expander"));
        Assert.Equal("False", (string?)toolDetails.Attribute("IsExpanded"));
        Assert.Contains(toolDetails.Descendants(), element => (string?)element.Attribute(x + "Name") == "MediaMcpFFmpegStatus");
        var primaryActions = Assert.Single(mediaCard.Descendants(ns + "Grid"),
            element => (string?)element.Attribute(x + "Name") == "MediaMcpPrimaryActions");
        Assert.DoesNotContain(primaryActions.Ancestors(), element => element == toolDetails);
        Assert.Equal(3, primaryActions.Elements(ns + "Button").Count());
        Assert.Contains("Grid.SetRow(second, inline ? 0 : 1);", mediaCode, StringComparison.Ordinal);
        Assert.Contains("Grid.SetColumn(third, inline ? 2 : 0);", mediaCode, StringComparison.Ordinal);
        Assert.DoesNotContain("SettingsApiBaseUrlText", mainPageXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SettingsApiBaseUrlText", mainPageCode, StringComparison.Ordinal);
        Assert.Contains("CopyApiBaseUrlButton", mainPageXaml, StringComparison.Ordinal);
        Assert.Contains("ConnectionsTabs_SelectionChanged", mainPageCode, StringComparison.Ordinal);
        Assert.Contains("SelectConnectionsSubview(ConnectionsNavigationState.McpTab);", mcpCode, StringComparison.Ordinal);
    }

    [Fact]
    public void Gemini_controls_are_grouped_under_their_own_connection_tab()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var page = XDocument.Load(Path.Combine(app, "MainPage.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Named(string name) => Assert.Single(page.Descendants(), e => (string?)e.Attribute(x + "Name") == name);
        var group = Named("ConnectionsGeminiGroup");
        Assert.Same(Named("ConnectionsSection"), group.Parent);
        Assert.Contains(group, Named("GeminiDeveloperToolsSwitch").Ancestors());
        XElement Accessible(string id) => Assert.Single(group.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == id);
        var guide = Accessible("GeminiDeveloperToolsGuide");
        Assert.Equal("Border", guide.Name.LocalName);
        Assert.DoesNotContain(guide.Descendants(), e => e.Name.LocalName == "Expander");
        Assert.Equal("10", (string?)guide.Attribute("CornerRadius"));
        var copyPrompt = Accessible("GeminiDeveloperToolsCopyPrompt");
        var copyPath = Accessible("GeminiDeveloperToolsCopyPath");
        Assert.Same(copyPrompt.Parent, copyPath.Parent);
        Assert.Equal("1", (string?)copyPath.Attribute("Grid.Column"));
    }

    [Fact]
    public void Mcp_controls_are_one_row_and_notifications_are_floating_material_surfaces()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var doc = XDocument.Load(Path.Combine(app, "MainPage.xaml"));
        var x = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        XElement Control(string name) => doc.Descendants().Single(e => (string?)e.Attribute(x + "Name") == name);

        var toggle = Control("McpEnabledSwitch");
        Assert.Null(toggle.Attribute("Header"));
        Assert.Equal("启用 MCP Server", (string?)toggle.Attribute("AutomationProperties.Name"));
        var row = Control("McpEnabledRow");
        Assert.Same(row, toggle.Parent);
        Assert.Equal("Horizontal", (string?)row.Attribute("Orientation"));
        Assert.Equal("Right", (string?)row.Attribute("HorizontalAlignment"));
        Assert.Equal("1", (string?)row.Attribute("Grid.Column"));
        Assert.Equal("MCP Server", (string?)row.Elements().First().Attribute("Text"));
        Assert.DoesNotContain(doc.Descendants(), e => (string?)e.Attribute(x + "Name") == "McpManagementRefreshButton");

        var surface = Control("McpStatusToastSurface");
        Assert.Same(Control("RootContentHost"), surface.Parent);
        Assert.Equal("Right", (string?)surface.Attribute("HorizontalAlignment"));
        Assert.Equal("Bottom", (string?)surface.Attribute("VerticalAlignment"));
        Assert.Equal("Collapsed", (string?)surface.Attribute("Visibility"));
        var toast = Control("McpManagementInfoBar");
        Assert.Same(surface, toast.Parent);
        Assert.Equal("Polite", (string?)toast.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("Transparent", (string?)toast.Attribute("Background"));
        var code = File.ReadAllText(Path.Combine(app, "MainPage.xaml.cs"));
        Assert.Contains("MaterialSurface.Apply(McpStatusToastSurface, state)", code, StringComparison.Ordinal);
        Assert.Contains("LiquidGlassSurface.SetLensSource(McpStatusToastSurface, _lensSource)", code, StringComparison.Ordinal);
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
        Assert.DoesNotContain("McpProjectCombo", connectionsText, StringComparison.Ordinal);
        Assert.DoesNotContain("McpWorkspaceCombo", connectionsText, StringComparison.Ordinal);

        foreach (var requiredId in new[]
        {
            "McpManagementCard",
            "McpEndpointText",
            "McpEnabledSwitch",
            "McpEnabledLabel",
            "McpProjectContextPanel",
            "McpCredentialViewButton",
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
            "CodexCatalogSyncButton",
            "CodexStatisticsModeButton",
            "CodexExternalModeButton",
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

        var panel = XDocument.Parse(codexPanelXaml);
        var actions = panel.Descendants().Single(el => (string?)el.Attribute(x + "Name") == "ConnectionActions");
        Assert.Equal("Horizontal", (string?)actions.Attribute("Orientation"));
        var primary = Assert.Single(actions.Descendants(), el => el.Name.LocalName == "Button");
        Assert.Equal("连接", (string?)primary.Attribute("Content"));
        Assert.Equal(new[] { "统计模式", "外接模式" }, actions.Descendants()
            .Where(el => el.Name.LocalName == "RadioButton").Select(el => (string?)el.Attribute("Content")));
        Assert.DoesNotContain("CodexPortableContextSwitch", codexPanelXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("CodexIntegrationRestoreButton", codexPanelXaml, StringComparison.Ordinal);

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

    [Fact]
    public void Sidebar_reads_connection_state_before_the_connections_section_is_loaded()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var integration = File.ReadAllText(Path.Combine(app, "MainPage.CodexIntegration.cs"));
        var state = integration[integration.IndexOf("internal SidebarCodexConnectionQuickState GetCodexConnectionQuickState()", StringComparison.Ordinal)
            ..integration.IndexOf("internal async Task<CodexConnectionOperationResult> SetCodexConnectionAsync", StringComparison.Ordinal)];
        Assert.Contains("_codexIntegrationManager.GetStatus()", state, StringComparison.Ordinal);
        Assert.DoesNotContain("_codexConnectionControlsInitialized", state, StringComparison.Ordinal);
        Assert.DoesNotContain("_codexSubagentSettingsInitialized", state, StringComparison.Ordinal);
        Assert.DoesNotContain("EnsureCodexConnectionControlsInitializedAsync", state, StringComparison.Ordinal);

        var host = File.ReadAllText(Path.Combine(app, "App.xaml.cs"));
        var refresh = host[host.IndexOf("internal async Task RefreshSidebarCodexQuickControlsAsync()", StringComparison.Ordinal)
            ..host.IndexOf("private void ApplySidebarCodexQuotaProtectionState", StringComparison.Ordinal)];
        Assert.Contains("CurrentPage?.GetCodexConnectionQuickState()", refresh, StringComparison.Ordinal);
        Assert.DoesNotContain("RefreshCodexConnectionQuickStateAsync", refresh, StringComparison.Ordinal);
    }

    [Fact]
    public void Sidebar_action_initializes_deferred_controls_without_showing_the_connections_section()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var main = File.ReadAllText(Path.Combine(app, "MainPage.xaml.cs"));
        var initialization = main[main.IndexOf("private async Task InitializeCodexConnectionControlsAsync()", StringComparison.Ordinal)
            ..main.IndexOf("private async Task LoadSettingsControlsAsync()", StringComparison.Ordinal)];
        var load = initialization.IndexOf("ConnectionsSectionState.EnsureLoaded()", StringComparison.Ordinal);
        Assert.InRange(load, 0, initialization.IndexOf("InitializeCodexConnectionControls();", StringComparison.Ordinal) - 1);
        Assert.DoesNotContain("SetVisible", initialization, StringComparison.Ordinal);

        var integration = File.ReadAllText(Path.Combine(app, "MainPage.CodexIntegration.cs"));
        var operationStart = integration.IndexOf("internal async Task<CodexConnectionOperationResult> SetCodexConnectionAsync", StringComparison.Ordinal);
        var operation = integration[operationStart..];
        var awaitInitialization = operation.IndexOf("await EnsureCodexConnectionControlsInitializedAsync()", StringComparison.Ordinal);
        Assert.InRange(awaitInitialization, 0, operation.IndexOf("if (connect)", StringComparison.Ordinal) - 1);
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
