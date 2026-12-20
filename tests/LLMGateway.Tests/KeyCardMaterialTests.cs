using System.Xml.Linq;

namespace LLMGateway.Tests;

public sealed class KeyCardMaterialTests
{
    [Fact]
    public void All_four_key_guide_panels_opt_into_in_flow_liquid_glass_only()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "LLMGateway.App", "MainPage.xaml")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var app = Path.Combine(dir.FullName, "src", "LLMGateway.App");
        var page = XDocument.Load(Path.Combine(app, "MainPage.xaml"));
        XNamespace w = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Named(string id) => Assert.Single(page.Descendants(), e => (string?)e.Attribute(x + "Name") == id);

        const string styleName = "KeyProtocolCodeSurfaceStyle";
        var style = Assert.Single(page.Descendants(w + "Style"), e => (string?)e.Attribute(x + "Key") == styleName);
        var setters = style.Elements(w + "Setter").ToDictionary(e => (string)e.Attribute("Property")!, e => (string)e.Attribute("Value")!);
        Assert.Equal("{ThemeResource ControlFillColorSecondaryBrush}", setters["Background"]);
        Assert.Equal("8", setters["CornerRadius"]);
        Assert.Equal("12", setters["Padding"]);

        var examples = Named("KeyProtocolExamples");
        var surfaces = page.Descendants(w + "Border").Where(e =>
            (string?)e.Attribute("Style") == "{StaticResource " + styleName + "}").ToArray();
        Assert.Equal(new[]
        {
            "KeyTextExampleDocument", "KeySearchExampleDocument", "KeyMediaExampleDocument", "KeyBailianExampleDocument"
        }, surfaces.Select(surface => (string?)Assert.Single(surface.Elements(w + "TextBlock")).Attribute(x + "Name")));
        Assert.All(surfaces, surface =>
        {
            Assert.Contains(examples, surface.Ancestors());
            XNamespace card = "using:LLMGateway.App";
            Assert.Equal("True", (string?)surface.Attribute(card + "ContentCard.IsSurface"));
            Assert.Equal("True", (string?)surface.Attribute(card + "ContentCard.IsLiquidGlassOnly"));
            Assert.Null(surface.Attribute(card + "ContentCard.IsFloatingSurface"));
            Assert.Null(surface.Attribute("Margin"));
        });

        // The existing key rows and endpoint stay on the standard (all materials) path.
        var row = Assert.Single(Named("ApiKeyList").Descendants(w + "DataTemplate").SelectMany(e => e.Elements(w + "Border")));
        foreach (var card in new[] { row, Named("KeyApiEndpointCard") })
        {
            Assert.Equal("MaterialCard_Loaded", (string?)card.Attribute("Loaded"));
            Assert.Equal("MaterialCard_Unloaded", (string?)card.Attribute("Unloaded"));
            Assert.Null(card.Attribute(XName.Get("ContentCard.IsLiquidGlassOnly", "using:LLMGateway.App")));
        }

        var code = File.ReadAllText(Path.Combine(app, "MainPage.xaml.cs"));
        Assert.Contains("liquidGlassOnly: ContentCard.GetIsLiquidGlassOnly(card)", code, StringComparison.Ordinal);
    }
}
