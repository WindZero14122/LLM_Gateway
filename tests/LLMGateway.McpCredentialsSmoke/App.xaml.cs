using System.Text.Json;
using LLMGateway.App;
using LLMGateway.Server.Mcp;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.McpCredentialsSmoke;

public partial class App : Application
{
    private const string FakeLocalKey = "sk-local-smoke-fake-key-1234567890";
    private const string FakeProjectKey = "sk-pmem-smoke-fake-key-1234567890";
    private readonly List<string> _checks = [];
    private string _report = Path.Combine(AppContext.BaseDirectory, "last-result.json");
    private Window? _window;
    private bool _finished;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) => Finish(args.Exception);
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var arguments = Environment.GetCommandLineArgs();
        var reportIndex = Array.IndexOf(arguments, "--report");
        _report = reportIndex >= 0 && reportIndex + 1 < arguments.Length
            ? Path.GetFullPath(arguments[reportIndex + 1])
            : _report;

        try
        {
            var host = new Grid();
            _window = new Window
            {
                Title = "MCP credentials UI acceptance (isolated)",
                Content = new ScrollViewer
                {
                    Content = host,
                    Padding = new Thickness(24),
                    Background = (Brush)Resources["ApplicationPageBackgroundThemeBrush"]
                }
            };
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(720, 900));
            _window.Activate();

            await RunScenarioAsync(
                host,
                "local-vision",
                McpCredentialKind.LocalApiKey,
                FakeLocalKey,
                McpToolGroup.Vision,
                projectId: null,
                includeIssuedKeySection: false,
                expectedServerName: "LG-Vision",
                expectedUrl: "http://127.0.0.1:8317/mcp/vision");

            await RunScenarioAsync(
                host,
                "local-search",
                McpCredentialKind.LocalApiKey,
                FakeLocalKey,
                McpToolGroup.Search,
                projectId: null,
                includeIssuedKeySection: false,
                expectedServerName: "LG-Search",
                expectedUrl: "http://127.0.0.1:8317/mcp/search");

            await RunScenarioAsync(
                host,
                "local-inspiration",
                McpCredentialKind.LocalApiKey,
                FakeLocalKey,
                McpToolGroup.Inspiration,
                projectId: null,
                includeIssuedKeySection: false,
                expectedServerName: "LG-Inspiration",
                expectedUrl: "http://127.0.0.1:8317/mcp/inspiration");

            var projectExpectedName = McpManagementCatalog.GetDshEntry(
                8317, McpCredentialKind.ProjectCredential, McpToolGroup.ProjectMemory).ServerName;
            await RunScenarioAsync(
                host,
                "project-memory",
                McpCredentialKind.ProjectCredential,
                FakeProjectKey,
                McpToolGroup.ProjectMemory,
                projectId: null,
                includeIssuedKeySection: true,
                expectedServerName: projectExpectedName,
                expectedUrl: "http://127.0.0.1:8317/mcp/project-memory");

            await RunScenarioAsync(
                host,
                "reopened-project-memory",
                McpCredentialKind.ProjectCredential,
                FakeProjectKey,
                McpToolGroup.ProjectMemory,
                projectId: null,
                includeIssuedKeySection: true,
                expectedServerName: projectExpectedName,
                expectedUrl: "http://127.0.0.1:8317/mcp/project-memory");

            Finish(null);
        }
        catch (Exception ex)
        {
            Finish(ex);
        }
    }

    private async Task RunScenarioAsync(
        Grid host,
        string scenario,
        McpCredentialKind kind,
        string fakeKey,
        McpToolGroup group,
        string? projectId,
        bool includeIssuedKeySection,
        string expectedServerName,
        string expectedUrl)
    {
        var copied = new List<string>();
        var actionErrors = new List<Exception>();
        var state = new McpCredentialDialogState(8317, kind, fakeKey, group, projectId);
        var binding = McpCredentialDialogView.Create(
            state,
            new McpCredentialDialogViewOptions(
                FormatComboAutomationId: includeIssuedKeySection ? "McpIssuedCredentialFormatComboBox" : "McpConnectionFormatComboBox",
                RevealCheckBoxAutomationId: includeIssuedKeySection ? "McpIssuedCredentialRevealKeyCheckBox" : "McpConfigRevealKeyCheckBox",
                IncludeIssuedKeySection: includeIssuedKeySection,
                IntroText: includeIssuedKeySection ? "Isolated issued credential check" : "Isolated local MCP check",
                CopySecret: copied.Add,
                OnActionError: actionErrors.Add));

        string? latestPrimaryButton = state.PrimaryButtonText;
        binding.PrimaryButtonTextChanged += text => latestPrimaryButton = text;

        host.Children.Clear();
        host.Children.Add(binding.Content);
        await WaitForLayoutAsync(binding.Content);

        Require(binding.CodexEntryPanel.Visibility == Visibility.Visible, $"{scenario}: Codex panel visible initially");
        Require(binding.DshEntryPanel.Visibility == Visibility.Collapsed, $"{scenario}: DSH panel collapsed initially");
        Require(latestPrimaryButton == "复制 Codex TOML", $"{scenario}: Codex primary button text");
        Require(!binding.ConfigurationPreview.Text.Contains(fakeKey, StringComparison.Ordinal), $"{scenario}: Codex preview masked by default");
        if (includeIssuedKeySection)
        {
            Require(!binding.Content.Children.OfType<InfoBar>().Any(info => info.Title == "密钥仅显示这一次"), $"${scenario}: obsolete one-time warning absent");
            Require(binding.IssuedRawKeyTextBlock is not null, $"{scenario}: issued raw key block exists");
            Require(!binding.IssuedRawKeyTextBlock!.Text.Contains(fakeKey, StringComparison.Ordinal), $"{scenario}: issued raw key masked by default");
        }

        // Switch to DSH format.
        SelectFormat(binding.FormatComboBox, McpConnectionFormat.DshJson);
        await WaitForLayoutAsync(binding.Content);
        Require(binding.CodexEntryPanel.Visibility == Visibility.Collapsed, $"{scenario}: Codex panel collapsed on DSH");
        Require(binding.DshEntryPanel.Visibility == Visibility.Visible, $"{scenario}: DSH panel visible on DSH");
        Require(latestPrimaryButton == "复制 DSH 配置", $"{scenario}: DSH primary button text");

        var expectedOrder = new[]
        {
            "McpDshField_Name",
            "McpDshField_Transport",
            "McpDshField_Url",
            "McpDshField_Auth",
            "McpDshField_Token",
            "McpDshField_Headers"
        };
        var actualBlocks = FindDescendants<TextBlock>(binding.DshEntryPanel)
            .Select(tb => (Id: AutomationProperties.GetAutomationId(tb), tb))
            .Where(item => expectedOrder.Contains(item.Id, StringComparer.Ordinal))
            .ToList();
        Require(actualBlocks.Select(x => x.Id).SequenceEqual(expectedOrder), $"{scenario}: DSH field order matches verified UI");

        var byId = actualBlocks.ToDictionary(x => x.Id, x => x.tb, StringComparer.Ordinal);
        Require(byId["McpDshField_Name"].Text == expectedServerName, $"{scenario}: DSH server name rendered");
        Require(expectedServerName.Length <= McpManagementCatalog.MaxServerNameLength, $"{scenario}: DSH server name <= 32 chars");
        Require(McpManagementCatalog.IsValidDshServerName(expectedServerName), $"{scenario}: DSH server name pattern valid");
        Require(byId["McpDshField_Transport"].Text == "URL（streamable-http）", $"{scenario}: DSH transport rendered");
        Require(byId["McpDshField_Url"].Text == expectedUrl, $"{scenario}: DSH URL rendered");
        Require(byId["McpDshField_Auth"].Text == "Bearer 令牌", $"{scenario}: DSH auth rendered");
        Require(!byId["McpDshField_Token"].Text.Contains(fakeKey, StringComparison.Ordinal), $"{scenario}: DSH token masked initially");
        Require(!byId["McpDshField_Headers"].Text.Contains(fakeKey, StringComparison.Ordinal), $"{scenario}: DSH headers masked initially");
        Require(!binding.ConfigurationPreview.Text.Contains(fakeKey, StringComparison.Ordinal), $"{scenario}: DSH JSON preview masked initially");
        Require(!binding.ConfigurationPreview.Text.Contains(McpManagementCatalog.WorkspaceIdHeaderName, StringComparison.Ordinal), $"{scenario}: no workspace header");

        // Verify explicit copy buttons work while masked without leaking to preview.
        InvokeCopyButton(binding.DshEntryPanel, "McpDshCopyNameButton");
        InvokeCopyButton(binding.DshEntryPanel, "McpDshCopyUrlButton");
        InvokeCopyButton(binding.DshEntryPanel, "McpDshCopyTokenButton");
        InvokeCopyButton(binding.DshEntryPanel, "McpDshCopyAuthorizationButton");
        await WaitForLayoutAsync(binding.Content);
        Require(actionErrors.Count == 0, $"{scenario}: copy actions had no errors");
        Require(copied.Count == 4, $"{scenario}: all 4 DSH copy buttons invoked");
        Require(copied[0] == expectedServerName, $"{scenario}: copied DSH name matches");
        Require(copied[1] == expectedUrl, $"{scenario}: copied DSH URL matches");
        Require(copied[2] == fakeKey, $"{scenario}: copied DSH token is raw key");
        Require(copied[3] == "Bearer " + fakeKey, $"{scenario}: copied DSH Authorization header value");

        // Reveal secret and verify all secret blocks update, then re-mask.
        binding.RevealCheckBox.IsChecked = true;
        await WaitForLayoutAsync(binding.Content);
        Require(byId["McpDshField_Token"].Text == fakeKey, $"{scenario}: DSH token revealed");
        Require(byId["McpDshField_Headers"].Text == "Authorization: Bearer " + fakeKey, $"{scenario}: DSH header revealed");
        Require(binding.ConfigurationPreview.Text.Contains(fakeKey, StringComparison.Ordinal), $"{scenario}: DSH preview revealed");
        if (includeIssuedKeySection)
            Require(binding.IssuedRawKeyTextBlock!.Text == fakeKey, $"{scenario}: issued raw key revealed");

        binding.RevealCheckBox.IsChecked = false;
        await WaitForLayoutAsync(binding.Content);
        Require(!byId["McpDshField_Token"].Text.Contains(fakeKey, StringComparison.Ordinal), $"{scenario}: DSH token re-masked");
        Require(!byId["McpDshField_Headers"].Text.Contains(fakeKey, StringComparison.Ordinal), $"{scenario}: DSH header re-masked");
        Require(!binding.ConfigurationPreview.Text.Contains(fakeKey, StringComparison.Ordinal), $"{scenario}: DSH preview re-masked");
        if (includeIssuedKeySection)
            Require(!binding.IssuedRawKeyTextBlock!.Text.Contains(fakeKey, StringComparison.Ordinal), $"{scenario}: issued raw key re-masked");

        // Switch to Claude JSON format.
        SelectFormat(binding.FormatComboBox, McpConnectionFormat.ClaudeJson);
        await WaitForLayoutAsync(binding.Content);
        Require(binding.CodexEntryPanel.Visibility == Visibility.Collapsed, $"{scenario}: Codex panel collapsed on JSON");
        Require(binding.DshEntryPanel.Visibility == Visibility.Collapsed, $"{scenario}: DSH panel collapsed on JSON");
        Require(latestPrimaryButton == "复制 JSON", $"{scenario}: generic JSON primary button text");
        Require(!binding.ConfigurationPreview.Text.Contains(fakeKey, StringComparison.Ordinal), $"{scenario}: generic JSON preview masked");
        Require(state.RawConfigurationText.Contains("\"mcpServers\"", StringComparison.Ordinal), $"{scenario}: generic JSON keeps mcpServers");
    }

    private static void SelectFormat(ComboBox combo, McpConnectionFormat target)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem { Tag: McpConnectionFormat fmt } && fmt == target)
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        throw new InvalidOperationException($"Format option not found: {target}");
    }

    private static void InvokeCopyButton(DependencyObject root, string automationId)
    {
        var button = FindDescendants<Button>(root)
            .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == automationId)
            ?? throw new InvalidOperationException($"Copy button not found: {automationId}");
        var peer = new ButtonAutomationPeer(button);
        var invoke = (IInvokeProvider)peer.GetPattern(PatternInterface.Invoke);
        invoke.Invoke();
    }

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                yield return match;
            foreach (var nested in FindDescendants<T>(child))
                yield return nested;
        }
    }

    private static async Task WaitForLayoutAsync(FrameworkElement element)
    {
        element.UpdateLayout();
        await Task.Delay(80);
        element.UpdateLayout();
    }

    private void Require(bool condition, string checkName)
    {
        if (!condition)
            throw new InvalidOperationException($"Check failed: {checkName}");
        _checks.Add(checkName);
    }

    private void Finish(Exception? error)
    {
        if (_finished) return;
        _finished = true;
        Directory.CreateDirectory(Path.GetDirectoryName(_report)!);
        var payload = new
        {
            Passed = error is null,
            Checks = _checks,
            Error = error?.Message
        };
        File.WriteAllText(_report, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        Environment.ExitCode = error is null ? 0 : 1;
        Exit();
    }
}
