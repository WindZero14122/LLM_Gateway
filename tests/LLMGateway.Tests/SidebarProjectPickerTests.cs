using System.Xml.Linq;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class SidebarProjectPickerTests
{
    [Theory]
    [InlineData(nameof(SidebarProjectPickerVisualPhase.Closed), true, nameof(SidebarProjectPickerTransitionAction.AnimateOpen))]
    [InlineData(nameof(SidebarProjectPickerVisualPhase.Closed), false, nameof(SidebarProjectPickerTransitionAction.ShowImmediate))]
    [InlineData(nameof(SidebarProjectPickerVisualPhase.Closing), true, nameof(SidebarProjectPickerTransitionAction.AnimateOpen))]
    [InlineData(nameof(SidebarProjectPickerVisualPhase.Closing), false, nameof(SidebarProjectPickerTransitionAction.ShowImmediate))]
    [InlineData(nameof(SidebarProjectPickerVisualPhase.Opening), false, nameof(SidebarProjectPickerTransitionAction.ShowImmediate))]
    [InlineData(nameof(SidebarProjectPickerVisualPhase.Open), true, nameof(SidebarProjectPickerTransitionAction.None))]
    public void Project_picker_show_action_supports_rapid_reopen_and_reduced_motion(
        string currentPhase,
        bool animationsEnabled,
        string expectedAction)
        => Assert.Equal(
            Enum.Parse<SidebarProjectPickerTransitionAction>(expectedAction),
            SidebarProjectPickerState.ResolveShowAction(
                Enum.Parse<SidebarProjectPickerVisualPhase>(currentPhase),
                animationsEnabled));

    [Theory]
    [InlineData(nameof(SidebarProjectPickerVisualPhase.Open), false, true, false, nameof(SidebarProjectPickerTransitionAction.AnimateClose))]
    [InlineData(nameof(SidebarProjectPickerVisualPhase.Open), false, false, false, nameof(SidebarProjectPickerTransitionAction.HideImmediate))]
    [InlineData(nameof(SidebarProjectPickerVisualPhase.Open), false, true, true, nameof(SidebarProjectPickerTransitionAction.None))]
    [InlineData(nameof(SidebarProjectPickerVisualPhase.Open), true, true, true, nameof(SidebarProjectPickerTransitionAction.HideImmediate))]
    [InlineData(nameof(SidebarProjectPickerVisualPhase.Closing), false, false, false, nameof(SidebarProjectPickerTransitionAction.HideImmediate))]
    [InlineData(nameof(SidebarProjectPickerVisualPhase.Closing), true, true, false, nameof(SidebarProjectPickerTransitionAction.HideImmediate))]
    [InlineData(nameof(SidebarProjectPickerVisualPhase.Closed), false, true, false, nameof(SidebarProjectPickerTransitionAction.None))]
    public void Project_picker_hide_action_preserves_card_during_element_selection_and_respects_reduced_motion(
        string currentPhase,
        bool hideImmediately,
        bool animationsEnabled,
        bool isElementSelectionActive,
        string expectedAction)
        => Assert.Equal(
            Enum.Parse<SidebarProjectPickerTransitionAction>(expectedAction),
            SidebarProjectPickerState.ResolveHideAction(
                Enum.Parse<SidebarProjectPickerVisualPhase>(currentPhase),
                hideImmediately,
                animationsEnabled,
                isElementSelectionActive));

    [Theory]
    [InlineData(446, 600, 446)]
    [InlineData(520, 320, 320)]
    [InlineData(0, 260, 260)]
    [InlineData(double.NaN, 180, 180)]
    [InlineData(450, 0, 0)]
    public void Attached_panels_slide_their_visible_height_and_reverse_without_jumping(
        double height, double viewport, double travel)
    {
        Assert.Equal(new SidebarTopSlide(-travel, 0),
            SidebarTopSlide.Resolve(height, viewport, 0, opening: true, fromClosed: true));
        Assert.Equal(new SidebarTopSlide(0, -travel),
            SidebarTopSlide.Resolve(height, viewport, double.NaN, opening: false));
        Assert.Equal(new SidebarTopSlide(-travel / 2, 0),
            SidebarTopSlide.Resolve(height, viewport, -travel / 2, opening: true));
        Assert.Equal(new SidebarTopSlide(-travel / 2, -travel),
            SidebarTopSlide.Resolve(height, viewport, -travel / 2, opening: false));
        Assert.Equal(-travel, SidebarTopSlide.Resolve(height, viewport, -800, opening: true).From);
    }

    [Fact]
    public void InspirationWindow_and_ElementMarker_preserve_project_card_during_selection_and_keep_pickers_distinct()
    {
        var repoRoot = FindRepositoryRoot();
        var appDir = Path.Combine(repoRoot, "src", "LLMGateway.App");
        var windowXaml = XDocument.Load(Path.Combine(appDir, "InspirationWindow.xaml"));
        var windowCode = File.ReadAllText(Path.Combine(appDir, "InspirationWindow.xaml.cs"));
        var markerCode = File.ReadAllText(Path.Combine(appDir, "ElementMarker.cs"));
        var browserXaml = File.ReadAllText(Path.Combine(appDir, "SidebarBrowserPage.xaml"));

        var ns = windowXaml.Root!.Name.Namespace;
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var pickerBorder = windowXaml.Descendants(ns + "Border")
            .Single(el => (string?)el.Attribute(x + "Name") == "ProjectPickerBorder");
        var transform = pickerBorder
            .Element(ns + "Border.RenderTransform")!
            .Element(ns + "TranslateTransform");
        Assert.Equal("0,0,8,8", (string?)pickerBorder.Attribute("CornerRadius"));
        Assert.Equal("1,0,1,1", (string?)pickerBorder.Attribute("BorderThickness"));
        Assert.Equal("{StaticResource SidebarHeaderInsets}", (string?)pickerBorder.Attribute("Margin"));
        Assert.DoesNotContain("ProjectPickerBorder.Margin =", windowCode, StringComparison.Ordinal);
        Assert.Contains("ContentHost.Clip = new RectangleGeometry", windowCode, StringComparison.Ordinal);
        Assert.Contains("SidebarTopSlide.Resolve(ProjectPickerBorder.DesiredSize.Height", windowCode, StringComparison.Ordinal);
        Assert.Contains("SidebarTopSlide.Resolve(ProjectPickerBorder.ActualHeight", windowCode, StringComparison.Ordinal);
        Assert.NotNull(transform);
        Assert.Equal("ProjectPickerTransform", (string?)transform!.Attribute(x + "Name"));

        Assert.Contains("ActiveChanged?.Invoke(true);", markerCode, StringComparison.Ordinal);
        Assert.Contains("ActiveChanged?.Invoke(false);", markerCode, StringComparison.Ordinal);
        Assert.Contains("_elementMarker.ActiveChanged += OnElementMarkerActiveChanged;", windowCode, StringComparison.Ordinal);
        Assert.Contains("IsElementSelectionActive", windowCode, StringComparison.Ordinal);
        Assert.Contains("EnableDependentAnimation = true", windowCode, StringComparison.Ordinal);
        Assert.Contains("SidebarProjectPickerState.ResolveHideAction", windowCode, StringComparison.Ordinal);
        Assert.Contains("SidebarProjectPickerState.ResolveShowAction", windowCode, StringComparison.Ordinal);

        // Distinct controls: browser tab picker stays in SidebarBrowserPage, project picker stays in InspirationWindow.
        Assert.Contains("SidebarBrowserTabsButton", browserXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ProjectPickerPopup", browserXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SidebarBrowserTabsButton", windowXaml.ToString(), StringComparison.Ordinal);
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
