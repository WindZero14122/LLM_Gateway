using System.Xml.Linq;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class DialogAppearanceAndModalPickerTests
{
    [Fact]
    public void Private_desktop_settings_failure_does_not_block_other_listeners_or_leave_callbacks_live()
    {
        var refreshes = 0;
        var cleanup = new List<string>();
        var subscriptions = new AppearanceSettingsSubscriptions(() => refreshes++);
        Action<object, object> callback = subscriptions.Changed;
        subscriptions.Listen(() => { }, () =>
        {
            cleanup.Add("transparency");
            throw NotFound();
        });
        subscriptions.Listen(() => throw NotFound(), () => cleanup.Add("not registered"));
        subscriptions.Listen(() => { }, () => cleanup.Add("animations"));
        callback(this, EventArgs.Empty);
        Assert.Equal(1, refreshes);
        subscriptions.Dispose();
        subscriptions.Dispose();
        callback(this, EventArgs.Empty);
        Assert.Equal(1, refreshes);
        Assert.Equal(["transparency", "animations"], cleanup);

        static Exception NotFound() => new System.Runtime.InteropServices.COMException(
            "Element not found", unchecked((int)0x80070490));
    }

    [Fact]
    public void Unavailable_settings_use_safe_defaults_without_masking_application_errors()
    {
        Assert.Null(AppearanceSettingsSubscriptions.Read<object?>(() => throw new NotSupportedException(), null));
        Assert.True(AppearanceSettingsSubscriptions.Read<bool>(() => throw new UnauthorizedAccessException(), true));
        Assert.False(AppearanceSettingsSubscriptions.Read<bool>(() => throw new InvalidOperationException(), false));
        Assert.False(AppearanceSettingsSubscriptions.Read(() => false, true));
        Assert.True(AppearanceSettingsSubscriptions.Read(() => true, false));
        using var listeners = new AppearanceSettingsSubscriptions(() => throw new InvalidOperationException("render"));
        Assert.Throws<InvalidOperationException>(() => listeners.Changed(this, EventArgs.Empty));
        Assert.Throws<FormatException>(() => listeners.Listen(() => throw new FormatException(), () => { }));
    }

    [Fact]
    public void Dialog_appearance_policy_uses_solid_fallback_when_high_contrast_or_transparency_off()
    {
        var hc = DialogAppearancePolicy.Resolve(new DialogAppearanceInput(
            WindowMaterialStyle.LiquidGlass,
            MainWindowBackgroundMode.LiquidRainbow,
            IsLightTheme: false,
            IsHighContrast: true,
            SystemTransparencyEnabled: true));
        Assert.True(hc.UseSolidSystemFallback);
        Assert.Equal(DialogSurfaceKind.SolidSystemFallback, hc.SurfaceKind);

        var transparencyOff = DialogAppearancePolicy.Resolve(new DialogAppearanceInput(
            WindowMaterialStyle.FrostedGlass,
            MainWindowBackgroundMode.Default,
            IsLightTheme: true,
            IsHighContrast: false,
            SystemTransparencyEnabled: false));
        Assert.True(transparencyOff.UseSolidSystemFallback);
        Assert.Equal(DialogSurfaceKind.SolidSystemFallback, transparencyOff.SurfaceKind);
        Assert.Equal(1.0, transparencyOff.TintOpacity);
    }

    [Theory]
    [InlineData(nameof(WindowMaterialStyle.Mica), nameof(MainWindowBackgroundMode.Default), false, nameof(DialogSurfaceKind.MicaTranslucent))]
    [InlineData(nameof(WindowMaterialStyle.FrostedGlass), nameof(MainWindowBackgroundMode.Default), true, nameof(DialogSurfaceKind.FrostedGlass))]
    [InlineData(nameof(WindowMaterialStyle.LiquidGlass), nameof(MainWindowBackgroundMode.LiquidRainbow), false, nameof(DialogSurfaceKind.LiquidGlass))]
    public void Dialog_appearance_policy_resolves_translucent_specs_and_raises_scrim_over_dynamic_backdrops(
        string styleName,
        string modeName,
        bool isLightTheme,
        string expectedKindName)
    {
        var style = Enum.Parse<WindowMaterialStyle>(styleName);
        var mode = Enum.Parse<MainWindowBackgroundMode>(modeName);
        var expectedKind = Enum.Parse<DialogSurfaceKind>(expectedKindName);
        var baseSpec = DialogAppearancePolicy.Resolve(new DialogAppearanceInput(
            style,
            MainWindowBackgroundMode.Default,
            isLightTheme,
            IsHighContrast: false,
            SystemTransparencyEnabled: true));
        var dynamicSpec = DialogAppearancePolicy.Resolve(new DialogAppearanceInput(
            style,
            mode,
            isLightTheme,
            IsHighContrast: false,
            SystemTransparencyEnabled: true));

        Assert.Equal(expectedKind, dynamicSpec.SurfaceKind);
        Assert.False(dynamicSpec.UseSolidSystemFallback);
        Assert.InRange(dynamicSpec.TintOpacity, 0.35, 0.90);
        Assert.True(dynamicSpec.SmokeA >= baseSpec.SmokeA);
    }

    [Fact]
    public void Liquid_glass_dialog_has_a_clearer_surface_than_frosted_glass_and_both_are_neutral()
    {
        foreach (var isLight in new[] { false, true })
        foreach (var mode in new[] { MainWindowBackgroundMode.Default, MainWindowBackgroundMode.LiquidRainbow })
        {
            var liquid = DialogAppearancePolicy.Resolve(new DialogAppearanceInput(
                WindowMaterialStyle.LiquidGlass,
                mode,
                isLight,
                IsHighContrast: false,
                SystemTransparencyEnabled: true));
            var frosted = DialogAppearancePolicy.Resolve(new DialogAppearanceInput(
                WindowMaterialStyle.FrostedGlass,
                mode,
                isLight,
                IsHighContrast: false,
                SystemTransparencyEnabled: true));

            Assert.True(liquid.TintOpacity < frosted.TintOpacity);
            Assert.Equal(0.0, liquid.LuminosityOpacity);
            Assert.Equal(0.0, frosted.LuminosityOpacity);

            foreach (var spec in new[] { liquid, frosted })
            {
                Assert.Equal(spec.TintR, spec.TintG);
                Assert.Equal(spec.TintG, spec.TintB);
                Assert.Equal(spec.FallbackR, spec.FallbackG);
                Assert.Equal(spec.FallbackG, spec.FallbackB);
                Assert.Equal(spec.BorderR, spec.BorderG);
                Assert.Equal(spec.BorderG, spec.BorderB);
            }
        }
    }

    [Fact]
    public void Shared_dialog_style_and_modal_picker_protections_are_wired_in_sources()
    {
        var repoRoot = FindRepositoryRoot();
        var appDir = Path.Combine(repoRoot, "src", "LLMGateway.App");
        var appXaml = File.ReadAllText(Path.Combine(appDir, "App.xaml"));
        var coordinator = File.ReadAllText(Path.Combine(appDir, "WindowBackdropCoordinator.cs"));
        var gatewayDialog = File.ReadAllText(Path.Combine(appDir, "GatewayDialog.cs"));
        var elementMarker = File.ReadAllText(Path.Combine(appDir, "ElementMarker.cs"));

        var appDoc = XDocument.Parse(appXaml);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        Assert.Contains(appDoc.Descendants(), el => (string?)el.Attribute(x + "Key") == "GatewayContentDialogStyle");
        Assert.Contains("GatewayDialogBackgroundBrush", appXaml, StringComparison.Ordinal);

        Assert.Contains("ApplySharedDialogAppearance", coordinator, StringComparison.Ordinal);
        Assert.Contains("AttachSharedDialogAppearance", coordinator, StringComparison.Ordinal);
        Assert.Contains("AdvancedEffectsEnabledChanged", coordinator, StringComparison.Ordinal);
        Assert.Contains("GatewayDialog.AttachDialogAppearance", File.ReadAllText(Path.Combine(appDir, "App.xaml.cs")), StringComparison.Ordinal);
        Assert.Contains("AttachDialogAppearance", gatewayDialog, StringComparison.Ordinal);

        Assert.Contains("dialog.Closing +=", elementMarker, StringComparison.Ordinal);
        Assert.Contains("UIElement.PreviewKeyDownEvent", elementMarker, StringComparison.Ordinal);
        Assert.Contains("TryFindTargetWithSource", elementMarker, StringComparison.Ordinal);
        Assert.Contains("NumberBox", elementMarker, StringComparison.Ordinal);
        Assert.Contains("SelectorItem", elementMarker, StringComparison.Ordinal);
        Assert.Contains("SmokeLayerBorder", elementMarker, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        for (var current = AppContext.BaseDirectory; !string.IsNullOrEmpty(current); current = Directory.GetParent(current)?.FullName)
        {
            if (File.Exists(Path.Combine(current, "LLMGateway.slnx")))
                return current;
        }
        throw new DirectoryNotFoundException("Could not find the repository root.");
    }
}
