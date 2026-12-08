using System.Xml.Linq;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class ProviderAddAcpDelegationTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Theory]
    [InlineData(0, (int)ProviderAddType.OpenAiCompatible, false, true, true, true, false, false)]
    [InlineData(1, (int)ProviderAddType.Bailian, true, true, false, true, true, false)]
    [InlineData(2, (int)ProviderAddType.Basalt, false, true, true, false, true, false)]
    [InlineData(3, (int)ProviderAddType.AntigravityAcp, false, false, false, false, true, true)]
    [InlineData(-1, (int)ProviderAddType.OpenAiCompatible, false, true, true, true, false, false)]
    public void Provider_add_type_mapping_preserves_normal_providers_and_delegates_antigravity_acp(
        int selectedIndex,
        int expectedTypeValue,
        bool showMode,
        bool showName,
        bool showUrl,
        bool showKey,
        bool showHint,
        bool delegatesToAcp)
    {
        var expectedType = (ProviderAddType)expectedTypeValue;
        var resolved = ProviderAddFlow.ResolveType(selectedIndex);
        Assert.Equal(expectedType, resolved);
        Assert.Equal(delegatesToAcp, ProviderAddFlow.DelegatesToAcpSetup(resolved));

        var visibility = ProviderAddFlow.GetFieldVisibility(resolved);
        Assert.Equal(showMode, visibility.ShowModeBox);
        Assert.Equal(showName, visibility.ShowNameBox);
        Assert.Equal(showUrl, visibility.ShowUrlBox);
        Assert.Equal(showKey, visibility.ShowKeyBox);
        Assert.Equal(showHint, visibility.ShowHint);
        Assert.Equal(delegatesToAcp, visibility.DelegatesToAcpSetup);
    }

    [Fact]
    public async Task Antigravity_acp_delegates_only_after_generic_dialog_closes_with_one_modal_at_a_time()
    {
        var gate = new DialogSerialGateCoordinator();
        var rootKey = new object();
        var events = new List<string>();
        var openDialogs = 0;
        var maxConcurrentDialogs = 0;
        var genericSaved = false;

        var outcome = await ProviderAddFlow.ExecuteAsync(
            () => gate.RunAsync(rootKey, async () =>
            {
                openDialogs++;
                maxConcurrentDialogs = Math.Max(maxConcurrentDialogs, openDialogs);
                events.Add("generic:open");
                await Task.Yield();
                events.Add("generic:close");
                openDialogs--;
                return ProviderAddDialogOutcome.DelegateToAcpSetup;
            }),
            () =>
            {
                genericSaved = true;
                return Task.CompletedTask;
            },
            () => gate.RunAsync(rootKey, async () =>
            {
                Assert.Equal(0, openDialogs);
                openDialogs++;
                maxConcurrentDialogs = Math.Max(maxConcurrentDialogs, openDialogs);
                events.Add("acp:open");
                await Task.Yield();
                events.Add("acp:close");
                openDialogs--;
                return true;
            }));

        Assert.Equal(ProviderAddDialogOutcome.DelegateToAcpSetup, outcome);
        Assert.False(genericSaved);
        Assert.Equal(1, maxConcurrentDialogs);
        Assert.Equal(0, openDialogs);
        Assert.Equal(["generic:open", "generic:close", "acp:open", "acp:close"], events);
    }

    [Fact]
    public async Task Canceling_generic_add_dialog_neither_saves_nor_opens_acp_setup()
    {
        var genericSaved = false;
        var acpOpened = false;

        var outcome = await ProviderAddFlow.ExecuteAsync(
            () => Task.FromResult(ProviderAddDialogOutcome.Canceled),
            () =>
            {
                genericSaved = true;
                return Task.CompletedTask;
            },
            () =>
            {
                acpOpened = true;
                return Task.CompletedTask;
            });

        Assert.Equal(ProviderAddDialogOutcome.Canceled, outcome);
        Assert.False(genericSaved);
        Assert.False(acpOpened);
    }

    [Fact]
    public async Task Normal_provider_flow_runs_generic_save_and_never_opens_acp_setup()
    {
        var genericSaveCount = 0;
        var acpOpened = false;

        var outcome = await ProviderAddFlow.ExecuteAsync(
            () => Task.FromResult(ProviderAddDialogOutcome.SavedGeneric),
            () =>
            {
                genericSaveCount++;
                return Task.CompletedTask;
            },
            () =>
            {
                acpOpened = true;
                return Task.CompletedTask;
            });

        Assert.Equal(ProviderAddDialogOutcome.SavedGeneric, outcome);
        Assert.Equal(1, genericSaveCount);
        Assert.False(acpOpened);
    }

    [Fact]
    public void Separate_add_acp_button_is_removed_and_add_provider_dropdown_delegates_to_original_acp_setup()
    {
        var repoRoot = FindRepositoryRoot();
        var xaml = XDocument.Load(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml"));
        var ui = xaml.Root!.Name.Namespace;
        var providers = Assert.Single(xaml.Descendants(), node =>
            (string?)node.Attribute(Xaml + "Name") == "ProvidersSection");

        Assert.DoesNotContain(providers.Descendants(), node =>
            (string?)node.Attribute("AutomationProperties.AutomationId") == "AddAcpProvider" ||
            (string?)node.Attribute("Click") == "AddAcpProvider_Click");
        Assert.Contains(providers.Descendants(ui + "Button"), node =>
            (string?)node.Attribute(Xaml + "Name") == "AddProviderButton" &&
            (string?)node.Attribute("Click") == "AddProviderButton_Click");
        Assert.Contains(providers.Descendants(ui + "ListView"), node =>
            (string?)node.Attribute(Xaml + "Name") == "ProviderList");

        var acpSource = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.Acp.cs"));
        Assert.DoesNotContain("AddAcpProvider_Click", acpSource, StringComparison.Ordinal);
        Assert.Contains("ShowAcpConfigurationAsync(StoredProvider? provider, string? newProviderId = null)", acpSource, StringComparison.Ordinal);
        Assert.Contains("AcpSetupDefaults.CreateOptionsForProvider(", acpSource, StringComparison.Ordinal);
        Assert.Contains("AcpSetupDefaults.AuthenticationChoices", acpSource, StringComparison.Ordinal);
        Assert.Contains("\"provider-acp-\" + Guid.NewGuid().ToString(\"N\")", acpSource, StringComparison.Ordinal);
        Assert.Contains("AcpConfigurationTransaction.SaveAsync(", acpSource, StringComparison.Ordinal);

        var mainSource = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var start = mainSource.IndexOf("private async Task ShowAddProviderDialogAsync()", StringComparison.Ordinal);
        var end = mainSource.IndexOf("private static void ReportProviderAddStatus(", start + 1, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var addMethod = mainSource[start..end];

        Assert.Contains("kindBox.Items.Add(\"OpenAI 兼容 API\");", addMethod, StringComparison.Ordinal);
        Assert.Contains("kindBox.Items.Add(\"阿里云百炼\");", addMethod, StringComparison.Ordinal);
        Assert.Contains("kindBox.Items.Add(\"Basalt（网关托管）\");", addMethod, StringComparison.Ordinal);
        Assert.Contains("kindBox.Items.Add(\"Antigravity ACP\");", addMethod, StringComparison.Ordinal);
        Assert.Contains("ProviderAddFlow.ExecuteAsync(", addMethod, StringComparison.Ordinal);
        Assert.Contains("await GatewayDialog.ShowWorkAsync(dialog, XamlRoot);", addMethod, StringComparison.Ordinal);
        Assert.Contains("() => ShowAcpConfigurationAsync(null)", addMethod, StringComparison.Ordinal);
        Assert.Contains("ProviderKind.OpenAiCompatibleApiKey", addMethod, StringComparison.Ordinal);
        Assert.Contains("ProviderKind.Basalt", addMethod, StringComparison.Ordinal);
        Assert.Contains("BuiltInProviderCatalog.AntigravityAcpProviderId", mainSource, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "LLMGateway.slnx"))) return directory.FullName;
        }

        throw new DirectoryNotFoundException("Could not find the repository root.");
    }
}
