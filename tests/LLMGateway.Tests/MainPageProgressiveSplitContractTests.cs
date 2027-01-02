using System.Xml.Linq;

namespace LLMGateway.Tests;

public sealed class MainPageProgressiveSplitContractTests
{
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void Configuration_reload_does_not_render_codex_controls_before_the_connection_view_exists()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var subagents = File.ReadAllText(Path.Combine(app, "MainPage.CodexSubagents.cs"));
        var refresh = subagents[subagents.IndexOf("private async Task RefreshCodexSubagentModelListIfLoadedAsync()", StringComparison.Ordinal)..];
        Assert.Contains("CodexConnectionView is not { } view", refresh, StringComparison.Ordinal);
        Assert.True(refresh.IndexOf("!ReferenceEquals(view, CodexConnectionView)", StringComparison.Ordinal) <
                    refresh.IndexOf("CodexNativeSubagentModelComboBox.SelectedItem", StringComparison.Ordinal));

        var sync = File.ReadAllText(Path.Combine(app, "MainPage.CodexIntegration.cs"));
        var backgroundSync = sync[sync.IndexOf("private async Task<CodexCatalogSyncOutcome> RefreshCodexCatalogAfterModelSaveAsync(", StringComparison.Ordinal)..];
        Assert.DoesNotContain("CodexIntegrationStatusText.Text =", backgroundSync.Replace("view.CodexIntegrationStatusText.Text =", "", StringComparison.Ordinal), StringComparison.Ordinal);
        var state = File.ReadAllText(Path.Combine(app, "MainPage.CodexConnectionState.cs"));
        Assert.True(state.IndexOf("CodexConnectionView is null) return", StringComparison.Ordinal) <
                    state.IndexOf("CodexUnifiedContextSwitch.IsEnabled", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_non_home_navigation_section_is_loaded_on_first_access_and_kept_loaded()
    {
        var repoRoot = FindRepositoryRoot();
        var document = XDocument.Load(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml"));
        var uiNamespace = document.Root!.Name.Namespace;
        var expectedStates = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ModelSelectorSection"] = "ModelSelectorSectionState",
            ["StatisticsSection"] = "UsageSectionState",
            ["KeysSection"] = "KeysSectionState",
            ["SearchSection"] = "SearchSectionState",
            ["ConnectionsSection"] = "ConnectionsSectionState",
            ["SettingsSection"] = "SettingsSectionState",
            ["AboutSection"] = "AboutSectionState",
            ["ProvidersSection"] = "ProvidersSectionState",
            ["ProjectMemorySection"] = "ProjectMemorySectionState",
            ["SkillsSection"] = "SkillsSectionState",
        };

        Assert.Equal(expectedStates.Count, document.Descendants()
            .Count(element => element.Attribute(XamlNamespace + "Load") is not null));

        foreach (var (elementName, stateName) in expectedStates)
        {
            var element = Assert.Single(document.Descendants(), candidate =>
                (string?)candidate.Attribute(XamlNamespace + "Name") == elementName);
            Assert.Equal($"{{x:Bind {stateName}.IsLoaded, Mode=OneWay}}",
                (string?)element.Attribute(XamlNamespace + "Load"));
            Assert.Equal($"{{x:Bind {stateName}.SectionVisibility, Mode=OneWay}}",
                (string?)element.Attribute("Visibility"));
        }

        var homeSection = Assert.Single(document.Descendants(), candidate =>
            (string?)candidate.Attribute(XamlNamespace + "Name") == "HomeSection");
        Assert.Null(homeSection.Attribute(XamlNamespace + "Load"));
    }

    [Fact]
    public void Usage_controls_and_query_lifecycle_belong_to_the_separate_frame_page()
    {
        var repoRoot = FindRepositoryRoot();
        var mainXaml = XDocument.Load(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml"));
        var usageXaml = XDocument.Load(Path.Combine(repoRoot, "src", "LLMGateway.App", "UsagePage.xaml"));
        var mainCode = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var usageCode = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "UsagePage.xaml.cs"));

        var mainNames = mainXaml.Descendants()
            .Select(element => (string?)element.Attribute(XamlNamespace + "Name"))
            .Where(static name => name is not null)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("UsageFrame", mainNames);
        Assert.DoesNotContain("UsageRangeCombo", mainNames);
        Assert.DoesNotContain("UsageHeatmap", mainNames);
        Assert.DoesNotContain("RaceStatsList", mainNames);

        var usageNames = usageXaml.Descendants()
            .Select(element => (string?)element.Attribute(XamlNamespace + "Name"))
            .Where(static name => name is not null)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("UsageRangeCombo", usageNames);
        Assert.Contains("UsageHeatmap", usageNames);
        Assert.Contains("RaceStatsList", usageNames);
        Assert.Contains("UsageFrame.Navigate(typeof(UsagePage), _usagePageHost)", mainCode, StringComparison.Ordinal);
        Assert.Contains("public void Deactivate()", usageCode, StringComparison.Ordinal);
        Assert.Contains("InvalidateUsageQueries();", usageCode, StringComparison.Ordinal);
        Assert.Contains("UsagePageQueryScheduler", usageCode, StringComparison.Ordinal);
        Assert.Contains("interface IUsagePageHost", File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "UsagePageHost.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public void Provider_visibility_checks_guard_controls_until_the_deferred_section_is_loaded()
    {
        var repoRoot = FindRepositoryRoot();
        var mainCode = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var methodStart = mainCode.IndexOf("private bool IsProviderDetailVisible()", StringComparison.Ordinal);
        Assert.True(methodStart >= 0);
        var methodEnd = mainCode.IndexOf("\n    private ", methodStart + 1, StringComparison.Ordinal);
        Assert.True(methodEnd > methodStart);

        var method = mainCode[methodStart..methodEnd];
        Assert.Contains("ProvidersSectionState.IsLoaded", method, StringComparison.Ordinal);
        Assert.True(method.IndexOf("ProvidersSectionState.IsLoaded", StringComparison.Ordinal) <
                    method.IndexOf("ProvidersSection.Visibility", StringComparison.Ordinal));
    }

    [Fact]
    public void MainPage_publishes_Frosted_hint_opacity_without_materializing_deferred_sections()
    {
        var appDir = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var document = XDocument.Load(Path.Combine(appDir, "MainPage.xaml"));
        var mainCode = File.ReadAllText(Path.Combine(appDir, "MainPage.xaml.cs"));
        var expected = new Dictionary<string, string>
        {
            ["VisionModelHint"] = "ModelSelectorSection",
            ["VoiceInputModelHint"] = "ModelSelectorSection",
            ["InspirationReviewModelHint"] = "ModelSelectorSection",
            ["InspirationPrioritySettingsHint"] = "ModelSelectorSection",
            ["LocalApiUsageHint"] = "KeysSection",
            ["ProjectMemoryEmbeddingModelHint"] = "ModelSelectorSection",
            ["ProviderPerformanceSamplesText"] = "ProvidersSection",
            ["QuotaReferenceDescriptionText"] = "ProvidersSection",
            ["ProviderBalanceHintText"] = "ProvidersSection"
        };
        var affected = document.Descendants()
            .Where(element => (string?)element.Attribute("Opacity") == "{x:Bind FrostedHintOpacity, Mode=OneWay}")
            .ToArray();
        Assert.Equal(expected.Count, affected.Length);
        foreach (var (name, section) in expected)
        {
            var hint = Assert.Single(affected, element => (string?)element.Attribute(XamlNamespace + "Name") == name);
            Assert.Contains(hint.Ancestors(), ancestor =>
                (string?)ancestor.Attribute(XamlNamespace + "Name") == section &&
                ancestor.Attribute(XamlNamespace + "Load") is not null);
        }

        var method = mainCode[mainCode.IndexOf("private void ApplyFrostedHintContrast(", StringComparison.Ordinal)..];
        method = method[..method.IndexOf("private MainWindowBackgroundRenderState?", StringComparison.Ordinal)];
        Assert.Contains("SetValue(FrostedHintOpacityProperty, opacity)", method, StringComparison.Ordinal);
        Assert.DoesNotContain("FindName", method, StringComparison.Ordinal);
        foreach (var name in expected.Keys)
            Assert.DoesNotContain(name, method, StringComparison.Ordinal);
    }

    [Fact]
    public void Service_tier_expansion_is_bound_to_each_virtualized_request_log_entry()
    {
        var appDir = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var document = XDocument.Load(Path.Combine(appDir, "MainPage.xaml"));
        var mainCode = File.ReadAllText(Path.Combine(appDir, "MainPage.xaml.cs"));
        var expander = Assert.Single(document.Descendants(), element =>
            element.Name.LocalName == "Expander" &&
            (string?)element.Attribute("Visibility") == "{x:Bind ServiceTierDetailsVisibility}");
        Assert.Equal("{x:Bind IsServiceTierDetailsExpanded, Mode=TwoWay}", (string?)expander.Attribute("IsExpanded"));
        Assert.Contains(expander.Ancestors(), element => element.Name.LocalName == "ListView" &&
            (string?)element.Attribute(XamlNamespace + "Name") == "LogList");
        Assert.Contains("public bool IsServiceTierDetailsExpanded { get; set; }", mainCode, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(590, 16, 16)]
    [InlineData(960, 28, 28)]
    [InlineData(1192, 28, 28)]
    [InlineData(1200, 28, 28)]
    [InlineData(1376, 28, 28)]
    [InlineData(1192.5, 28, 28)]
    public void Provider_list_inset_uses_the_responsive_outer_margin_without_a_width_cap(
        double paneWidth, double responsiveInset, double expectedInset)
    {
        var inset = LLMGateway.App.ProviderListViewportLayout.ResolveContentInset(paneWidth, responsiveInset);
        Assert.Equal(expectedInset, inset);
        Assert.Equal(paneWidth - 2 * responsiveInset, paneWidth - 2 * inset);
    }

    [Fact]
    public void Provider_list_viewport_stretches_without_replacing_its_native_template()
    {
        var appDir = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var document = XDocument.Load(Path.Combine(appDir, "MainPage.xaml"));
        var list = Assert.Single(document.Descendants(), element =>
            (string?)element.Attribute(XamlNamespace + "Name") == "ProviderList");
        var panel = Assert.IsType<XElement>(list.Parent);
        Assert.Equal("ProviderListPanel", (string?)panel.Attribute(XamlNamespace + "Name"));
        Assert.Null(panel.Attribute("MaxWidth"));
        Assert.Equal("0", (string?)panel.Attribute("Margin"));
        Assert.Equal("ProviderList_SizeChanged", (string?)list.Attribute("SizeChanged"));
        Assert.Equal("ProviderSort_ContainerContentChanging", (string?)list.Attribute("ContainerContentChanging"));
        Assert.DoesNotContain(list.Elements(), element => element.Name.LocalName == "ListView.Template");
        var detail = Assert.Single(document.Descendants(), element =>
            (string?)element.Attribute(XamlNamespace + "Name") == "ProviderDetailContent");
        Assert.Null(detail.Attribute("MaxWidth"));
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
