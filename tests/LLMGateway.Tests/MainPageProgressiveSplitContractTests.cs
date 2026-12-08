using System.Xml.Linq;

namespace LLMGateway.Tests;

public sealed class MainPageProgressiveSplitContractTests
{
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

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
            ["LogsSection"] = "LogsSectionState",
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

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "LLMGateway.slnx"))) return directory.FullName;
        }

        throw new DirectoryNotFoundException("Could not find the repository root.");
    }
}
