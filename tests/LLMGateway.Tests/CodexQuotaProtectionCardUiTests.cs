using System.Xml.Linq;

namespace LLMGateway.Tests;

public sealed class CodexQuotaProtectionCardUiTests
{
    [Fact]
    public void Quota_controls_are_always_visible_in_a_card_but_neighbouring_help_is_still_collapsible()
    {
        var path = Path.Combine("src", "LLMGateway.App", "Controls", "CodexConnectionPanel.xaml");
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, path))) dir = dir.Parent;
        Assert.NotNull(dir);
        var xml = XDocument.Load(Path.Combine(dir.FullName, path));
        var w = xml.Root!.Name.Namespace;
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var card = Assert.Single(xml.Descendants(w + "Border"),
            e => (string?)e.Attribute("AutomationProperties.AutomationId") == "CodexQuotaProtectionCard");
        Assert.Equal("{ThemeResource CardBackgroundFillColorDefaultBrush}", (string?)card.Attribute("Background"));
        Assert.Null(card.Attribute("Visibility"));
        Assert.DoesNotContain(card.Ancestors(), element => element.Name == w + "Expander");
        Assert.Contains(card.Descendants(w + "TextBlock"), e => (string?)e.Attribute("Text") == "OpenAI 额度保护");
        var toggleRow = Assert.Single(card.Descendants(w + "Grid"),
            e => (string?)e.Attribute("ColumnDefinitions") == "*,*");
        var mainToggle = Assert.Single(toggleRow.Elements(w + "ToggleSwitch"),
            e => (string?)e.Attribute("AutomationProperties.AutomationId") == "CodexQuotaProtectionSwitch");
        Assert.Null(mainToggle.Attribute("Grid.Column"));
        var smartToggle = Assert.Single(toggleRow.Elements(w + "ToggleSwitch"),
            e => (string?)e.Attribute("AutomationProperties.AutomationId") == "CodexQuotaProtectionSmartSwitch");
        Assert.Equal("1", (string?)smartToggle.Attribute("Grid.Column"));
        Assert.Equal("False", (string?)smartToggle.Attribute("IsEnabled"));
        Assert.Single(card.Descendants(w + "TextBlock"),
            e => (string?)e.Attribute(x + "Name") == "CodexQuotaProtectionModeText");
        foreach (var id in new[] { "CodexQuotaProtectionFiveHourThresholdBox", "CodexQuotaProtectionWeeklyThresholdBox" })
        {
            var threshold = Assert.Single(card.Descendants(w + "NumberBox"),
                e => (string?)e.Attribute("AutomationProperties.AutomationId") == id);
            Assert.Equal("0", (string?)threshold.Attribute("Minimum"));
            Assert.Equal("100", (string?)threshold.Attribute("Maximum"));
            Assert.Equal("0.5", (string?)threshold.Attribute("SmallChange"));
        }
        var help = Assert.Single(card.ElementsAfterSelf(w + "Expander"));
        Assert.Equal("CodexIntegrationHelpExpander", (string?)help.Attribute("AutomationProperties.AutomationId"));
    }
}
