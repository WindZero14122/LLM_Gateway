using LLMGateway.App.Controls;
using System.Xml.Linq;

namespace LLMGateway.Tests;

public sealed class SidebarTabChoiceLayoutTests
{
    [Theory]
    [InlineData(240, 100, 1)]
    [InlineData(359, 100, 1)]
    [InlineData(360, 100, 2)]
    [InlineData(547, 140, 2)]
    [InlineData(548, 140, 3)]
    [InlineData(1100, 154, 5)]
    [InlineData(1120, 154, 6)]
    [InlineData(650, 275, 2)]
    [InlineData(530, 275, 1)]
    public void Columns_follow_content_width_and_actual_text_footprint(double available, double natural, int columns)
    {
        var (actual, width) = SidebarTabChoiceLayout.Fit(available, natural, 6);
        Assert.Equal(columns, actual);
        var cell = SidebarTabChoiceLayout.CellWidth(width, actual);
        Assert.Equal(available, cell * actual + (actual - 1) * SidebarTabChoiceLayout.ColumnGap, 6);
        if (actual > 1) Assert.True(cell >= natural);
    }

    [Fact]
    public void Unbounded_measure_uses_one_measured_column()
    {
        Assert.Equal((1, 247d), SidebarTabChoiceLayout.Fit(double.PositiveInfinity, 247, 6));
        Assert.Equal((1, 0d), SidebarTabChoiceLayout.Fit(0, 247, 6));
    }

    [Fact]
    public void Only_tab_choices_use_the_new_layout_and_save_and_reporting_stay_separate()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "src", "LLMGateway.App", "MainPage.xaml")))
            root = root.Parent;
        Assert.NotNull(root);
        var app = Path.Combine(root.FullName, "src", "LLMGateway.App");
        var xaml = XDocument.Load(Path.Combine(app, "MainPage.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Named(string name) => Assert.Single(xaml.Descendants(), e => (string?)e.Attribute(x + "Name") == name);
        var settings = Named("SettingsSidebarPanel");
        var choices = Named("SettingsSidebarTabChoices");
        Assert.Equal("SidebarTabChoicePanel", choices.Name.LocalName);
        Assert.Same(settings, choices.Parent);
        Assert.Same(Named("SaveSidebarTabSettingsButton"), choices.ElementsAfterSelf().First());
        Assert.DoesNotContain(choices, Named("SettingsAgentProgressSwitch").Ancestors());
        var header = Assert.Single(xaml.Descendants(), e => (string?)e.Attribute(x + "Key") == "SidebarTabChoiceHeaderTemplate");
        Assert.Equal("Wrap", (string?)Assert.Single(header.Elements()).Attribute("TextWrapping"));
        var logic = File.ReadAllText(Path.Combine(app, "MainPage.SidebarTabSettings.cs"));
        Assert.Contains("foreach (var tab in SidebarTabStripLogic.DefaultOrder)", logic, StringComparison.Ordinal);
        Assert.Contains("Header = SidebarTabStripLogic.GetLabel(tab)", logic, StringComparison.Ordinal);
        Assert.Contains("SidebarTabEnabled_", logic, StringComparison.Ordinal);
        Assert.Contains("choices.Children.Add(toggle)", logic, StringComparison.Ordinal);
        Assert.Contains("!toggles.Any(item => item.IsOn)", logic, StringComparison.Ordinal);
    }
}
