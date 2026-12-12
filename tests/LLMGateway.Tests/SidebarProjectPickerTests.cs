using System.Xml.Linq;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class SidebarProjectPickerTests
{
    [Theory]
    [InlineData(nameof(SidebarProjectPickerVisualPhase.Closed), true, nameof(SidebarProjectPickerTransitionAction.ShowImmediate))]
    [InlineData(nameof(SidebarProjectPickerVisualPhase.Closed), false, nameof(SidebarProjectPickerTransitionAction.ShowImmediate))]
    [InlineData(nameof(SidebarProjectPickerVisualPhase.Closing), true, nameof(SidebarProjectPickerTransitionAction.AnimateReopen))]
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

    [Fact]
    public void Project_picker_animation_frames_clamp_and_use_short_exit_duration()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(120), SidebarProjectPickerState.ExitDuration);
        Assert.Equal(TimeSpan.FromMilliseconds(120), SidebarProjectPickerState.ReopenDuration);
        Assert.True(SidebarProjectPickerState.ExitGuardMargin > TimeSpan.Zero);
        Assert.InRange(SidebarProjectPickerState.ExitEndOffsetYDip, -16.0, -2.0);

        Assert.Equal(
            new SidebarProjectPickerAnimationFrame(0.45, -3.5),
            SidebarProjectPickerState.ResolveReopenStartFrame(0.45, -3.5));
        Assert.Equal(
            new SidebarProjectPickerAnimationFrame(1.0, 0.0),
            SidebarProjectPickerState.ResolveExitStartFrame(double.NaN, double.PositiveInfinity));
        Assert.Equal(
            new SidebarProjectPickerAnimationFrame(0.0, SidebarProjectPickerState.ExitEndOffsetYDip),
            SidebarProjectPickerState.ResolveExitStartFrame(-0.5, -30.0));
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
