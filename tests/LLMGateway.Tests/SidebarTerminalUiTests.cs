using System.Xml.Linq;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class SidebarTerminalDisplayLineEndingTests
{
    [Fact]
    public void Transcript_uses_the_winui_text_box_line_break_without_shifting_the_input_prefix()
    {
        var output = SidebarTerminalLogic.NormalizeDisplayLineEndings("first\r\nsecond\nthird\rfourth\r\n");
        Assert.Equal("first\rsecond\rthird\rfourth\r", output);
        Assert.Equal(output, SidebarTerminalLogic.NormalizeDisplayLineEndings(output));
    }
}

public sealed class SidebarTerminalUiTests
{
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void Project_switch_from_other_tabs_only_follows_a_pristine_terminal(bool direct, bool hasContent, bool expected)
        => Assert.Equal(expected, SidebarTerminalActivity.ShouldSwitchProject(direct, hasContent));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Viewing_acknowledges_only_the_result_for_that_terminal(bool succeeded)
    {
        var first = new SidebarTerminalActivity();
        var second = new SidebarTerminalActivity();
        first.Begin();
        first.MarkViewed();
        Assert.Equal(SidebarTerminalAttention.Running, first.Attention);
        first.Complete(succeeded);
        second.MarkViewed();
        Assert.Equal(succeeded ? SidebarTerminalAttention.Succeeded : SidebarTerminalAttention.Failed, first.Attention);
        first.MarkViewed();
        Assert.Equal(SidebarTerminalAttention.None, first.Attention);
        Assert.True(first.HasExecuted);
        Assert.False(second.HasExecuted);
    }

    [Theory]
    [InlineData("WARNING: deprecated", "Warning")]
    [InlineData("警告：过时", "Warning")]
    [InlineData("  [ERROR] broken", "Error")]
    [InlineData("x.cs(1,2): error CS0001: failed", "Error")]
    [InlineData("x.cs(1,2) : error CS0001: failed", "Error")]
    [InlineData("npm ERR! broken", "Error")]
    [InlineData("PS C:\\work> Write-Warning test", "None")]
    [InlineData("zero errors and zero warnings", "None")]
    public void Recognizes_diagnostics_without_coloring_commands_or_summary_text(string line, string expected)
        => Assert.Equal(expected, SidebarTerminalDiagnostics.Classify(line).ToString());

    [Fact]
    public void Ctrl_shift_z_never_conflicts_with_element_picker()
    {
        var action = SidebarTerminalLogic.ResolveShortcut(
            virtualKeyCode: 90, // VirtualKey.Z
            ctrl: true,
            shift: true,
            alt: false,
            hasSelection: false,
            hasInput: true,
            isInInputLine: true);

        Assert.Equal(SidebarTerminalShortcutAction.None, action);
    }

    [Theory]
    [InlineData(67, true, true, false, false, false, false, SidebarTerminalShortcutAction.CopySelection)]   // Ctrl+Shift+C
    [InlineData(67, true, false, false, true, false, false, SidebarTerminalShortcutAction.CopySelection)]   // Ctrl+C with selection
    [InlineData(67, true, false, false, false, true, true, SidebarTerminalShortcutAction.CancelInput)]      // Ctrl+C without selection
    [InlineData(86, true, true, false, false, false, true, SidebarTerminalShortcutAction.Paste)]            // Ctrl+Shift+V
    [InlineData(86, true, false, false, false, false, true, SidebarTerminalShortcutAction.Paste)]           // Ctrl+V
    [InlineData(65, true, true, false, false, false, false, SidebarTerminalShortcutAction.SelectAll)]       // Ctrl+Shift+A
    [InlineData(187, true, false, false, false, false, false, SidebarTerminalShortcutAction.ZoomIn)]        // Ctrl+=
    [InlineData(107, true, false, false, false, false, false, SidebarTerminalShortcutAction.ZoomIn)]        // Ctrl+Numpad+
    [InlineData(189, true, false, false, false, false, false, SidebarTerminalShortcutAction.ZoomOut)]       // Ctrl+-
    [InlineData(109, true, false, false, false, false, false, SidebarTerminalShortcutAction.ZoomOut)]       // Ctrl+Numpad-
    [InlineData(48, true, false, false, false, false, false, SidebarTerminalShortcutAction.ResetZoom)]      // Ctrl+0
    [InlineData(38, true, true, false, false, false, false, SidebarTerminalShortcutAction.ScrollUpLine)]    // Ctrl+Shift+Up
    [InlineData(40, true, true, false, false, false, false, SidebarTerminalShortcutAction.ScrollDownLine)]  // Ctrl+Shift+Down
    [InlineData(33, true, true, false, false, false, false, SidebarTerminalShortcutAction.ScrollUpPage)]    // Ctrl+Shift+PgUp
    [InlineData(34, true, true, false, false, false, false, SidebarTerminalShortcutAction.ScrollDownPage)]  // Ctrl+Shift+PgDn
    [InlineData(36, true, true, false, false, false, false, SidebarTerminalShortcutAction.ScrollToTop)]     // Ctrl+Shift+Home
    [InlineData(35, true, true, false, false, false, false, SidebarTerminalShortcutAction.ScrollToBottom)]  // Ctrl+Shift+End
    [InlineData(76, true, false, false, false, false, true, SidebarTerminalShortcutAction.ClearScreen)]     // Ctrl+L
    [InlineData(38, false, false, false, false, false, true, SidebarTerminalShortcutAction.HistoryPrevious)]
    [InlineData(40, false, false, false, false, false, true, SidebarTerminalShortcutAction.HistoryNext)]
    [InlineData(36, false, false, false, false, false, true, SidebarTerminalShortcutAction.MoveToInputStart)]
    [InlineData(27, false, false, false, false, true, true, SidebarTerminalShortcutAction.ClearInput)]
    public void Windows_terminal_default_shortcuts_map_as_expected(
        int keyCode,
        bool ctrl,
        bool shift,
        bool alt,
        bool hasSelection,
        bool hasInput,
        bool isInInputLine,
        SidebarTerminalShortcutAction expected)
    {
        Assert.Equal(expected, SidebarTerminalLogic.ResolveShortcut(
            keyCode, ctrl, shift, alt, hasSelection, hasInput, isInInputLine));
    }

    [Fact]
    public void Font_zoom_paste_sanitization_and_command_history_are_bounded()
    {
        Assert.Equal(SidebarTerminalLogic.MaxFontSizeDip, SidebarTerminalLogic.AdjustFontSize(28, +1));
        Assert.Equal(SidebarTerminalLogic.MinFontSizeDip, SidebarTerminalLogic.AdjustFontSize(10, -1));
        Assert.Equal(15.0, SidebarTerminalLogic.AdjustFontSize(14.0, +1));

        Assert.Equal("echo hi\recho two", SidebarTerminalLogic.SanitizePasteText("echo hi\r\necho two\r\n", 100));
        Assert.Equal("echo hi\r# comment\recho two", SidebarTerminalLogic.SanitizePasteText("echo hi\n# comment\necho two\n", 100));
        Assert.Equal("abc", SidebarTerminalLogic.SanitizePasteText("abcdef", 3));

        var history = new SidebarTerminalCommandHistory();
        history.Record("git status");
        history.Record("git status");
        history.Record("dotnet test");
        Assert.Equal(2, history.Entries.Count);
        Assert.Equal("dotnet test", history.NavigatePrevious("draft"));
        Assert.Equal("git status", history.NavigatePrevious("draft"));
        Assert.Equal("dotnet test", history.NavigateNext());
        Assert.Equal("draft", history.NavigateNext());
    }

    [Fact]
    public void Startup_directory_resolver_uses_primary_folder_or_user_profile_and_rejects_missing_primary()
    {
        var userProfile = Path.Combine(Path.GetTempPath(), "user-profile");
        var primary = Path.Combine(Path.GetTempPath(), "project-primary");

        var bound = SidebarTerminalStartupResolver.ResolveStartingDirectory(
            primary, userProfile, path => string.Equals(path, primary, StringComparison.OrdinalIgnoreCase));
        Assert.True(bound.Succeeded);
        Assert.Equal(Path.GetFullPath(primary), bound.DirectoryPath);

        var unbound = SidebarTerminalStartupResolver.ResolveStartingDirectory(
            null, userProfile, path => string.Equals(path, userProfile, StringComparison.OrdinalIgnoreCase));
        Assert.True(unbound.Succeeded);
        Assert.Equal(Path.GetFullPath(userProfile), unbound.DirectoryPath);

        var missing = SidebarTerminalStartupResolver.ResolveStartingDirectory(
            primary, userProfile, _ => false);
        Assert.False(missing.Succeeded);
        Assert.NotNull(missing.ErrorMessage);
    }

    [Fact]
    public void Terminal_xaml_and_code_behind_remove_chrome_keep_lazy_start_and_never_restart_on_project_change()
    {
        var repoRoot = FindRepositoryRoot();
        var xamlPath = Path.Combine(repoRoot, "src", "LLMGateway.App", "SidebarTerminalPage.xaml");
        var csPath = Path.Combine(repoRoot, "src", "LLMGateway.App", "SidebarTerminalPage.xaml.cs");

        var doc = XDocument.Load(xamlPath);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var names = doc.Descendants()
            .Select(el => (string?)el.Attribute(x + "Name"))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

        Assert.DoesNotContain("StartButton", names);
        Assert.DoesNotContain("StopButton", names);
        Assert.DoesNotContain("DirectoryText", names);
        Assert.DoesNotContain("StatusText", names);
        Assert.DoesNotContain("TerminalProjectTitle", names);
        Assert.DoesNotContain("InteractiveToggle", names);
        Assert.DoesNotContain("TerminalShellButton", names);
        Assert.Contains("TerminalBox", names);
        Assert.Contains("InteractiveHost", names);
        Assert.Contains("ErrorBar", names);

        var inspirationDoc = XDocument.Load(Path.Combine(repoRoot, "src", "LLMGateway.App", "InspirationWindow.xaml"));
        var inspirationNames = inspirationDoc.Descendants()
            .Select(el => (string?)el.Attribute(x + "Name"))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("TerminalMenuCommands", inspirationNames);
        Assert.Contains("TerminalCopyDirectoryButton", inspirationNames);
        Assert.Contains("TerminalClearScreenButton", inspirationNames);
        Assert.Contains("TerminalRestartButton", inspirationNames);
        Assert.Contains("TerminalOpenExternalButton", inspirationNames);
        Assert.Contains("TerminalShellMenuButton", inspirationNames);

        var terminalIndexHtml = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "Assets", "Terminal", "index.html"));
        Assert.Contains(".xterm .xterm-viewport", terminalIndexHtml, StringComparison.Ordinal);
        Assert.Contains("background: transparent !important;", terminalIndexHtml, StringComparison.Ordinal);
        Assert.Contains("overflow-y: auto !important;", terminalIndexHtml, StringComparison.Ordinal);
        Assert.Contains("::-webkit-scrollbar", terminalIndexHtml, StringComparison.Ordinal);

        var terminalJs = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "Assets", "Terminal", "terminal.js"));
        Assert.Contains("cursorStyle: 'bar'", terminalJs, StringComparison.Ordinal);
        Assert.Contains("colorScheme", terminalJs, StringComparison.Ordinal);

        var mainXaml = XDocument.Load(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml"));
        var mainNames = mainXaml.Descendants()
            .Select(el => (string?)el.Attribute(x + "Name"))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("SettingsTerminalProfileComboBox", mainNames);
        Assert.Contains("SettingsTerminalCustomPathBox", mainNames);
        Assert.Contains("SaveTerminalSettingsButton", mainNames);

        var rawXaml = File.ReadAllText(xamlPath);
        Assert.Contains("Cascadia Mono", rawXaml, StringComparison.Ordinal);
        Assert.Contains("HighContrast", rawXaml, StringComparison.Ordinal);
        Assert.Contains("TerminalRootGrid", rawXaml, StringComparison.Ordinal);
        Assert.Contains("Color=\"Transparent\"", rawXaml, StringComparison.Ordinal);
        Assert.Contains("Color=\"#FF1C1E23\"", rawXaml, StringComparison.Ordinal);
        Assert.Contains("Color=\"#FFE8EBF1\"", rawXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("#FF0C0C0C", rawXaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("启动后，在提示符后输入命令", rawXaml, StringComparison.Ordinal);

        var cs = File.ReadAllText(csPath);
        var setProjectStart = cs.IndexOf("internal void SetProject(", StringComparison.Ordinal);
        var onActivatedStart = cs.IndexOf("internal void OnActivated(", StringComparison.Ordinal);
        Assert.True(setProjectStart >= 0 && onActivatedStart > setProjectStart);
        var setProjectBody = cs[setProjectStart..onActivatedStart];
        Assert.DoesNotContain("EndSession", setProjectBody, StringComparison.Ordinal);
        Assert.DoesNotContain("Dispose", setProjectBody, StringComparison.Ordinal);
        Assert.DoesNotContain("SidebarPowerShellSession.Start", setProjectBody, StringComparison.Ordinal);
        Assert.Contains("GetPrimaryFolderPath", setProjectBody, StringComparison.Ordinal);
        Assert.Contains("TryStartSession();", cs[onActivatedStart..], StringComparison.Ordinal);
        Assert.Contains("ApplyAppearanceState(", cs, StringComparison.Ordinal);
        Assert.Contains("ApplyTerminalForeground(new SolidColorBrush", cs, StringComparison.Ordinal);
        Assert.Contains("TextControlForegroundFocused", cs, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(nameof(WindowMaterialStyle.Mica), nameof(MainWindowBackgroundMode.Default), false)]
    [InlineData(nameof(WindowMaterialStyle.FrostedGlass), nameof(MainWindowBackgroundMode.LiquidRainbow), true)]
    [InlineData(nameof(WindowMaterialStyle.LiquidGlass), nameof(MainWindowBackgroundMode.LiquidRainbow), false)]
    [InlineData(nameof(WindowMaterialStyle.LiquidGlass), nameof(MainWindowBackgroundMode.LocalImage), true)]
    public void Terminal_appearance_policy_keeps_high_contrast_readability_over_all_styles(
        string styleName,
        string modeName,
        bool isLightTheme)
    {
        var style = Enum.Parse<WindowMaterialStyle>(styleName);
        var mode = Enum.Parse<MainWindowBackgroundMode>(modeName);
        var state = MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
            RequestedMode: mode,
            HasUsableLocalImage: mode == MainWindowBackgroundMode.LocalImage,
            ImageLoadFailed: false,
            IsHighContrast: false,
            IsLightTheme: isLightTheme,
            SystemAnimationsEnabled: true,
            IsHostVisible: true,
            IsWindowMinimized: false,
            IsWindowOffscreen: false,
            IsSurfaceLoaded: true,
            HasNonZeroBounds: true,
            RequestedMaterialStyle: style));

        var spec = SidebarTerminalAppearancePolicy.Resolve(state, isLightTheme, systemTransparencyEnabled: true);
        Assert.False(spec.UseHighContrastSystemColors);
        Assert.Equal((byte)0, spec.ScrimA);
        Assert.True(SidebarTerminalAppearancePolicy.ComputeContrastRatio(spec, isLightTheme) >= 7.0);
    }

    [Fact]
    public void Terminal_appearance_policy_falls_back_on_high_contrast_and_transparency_off()
    {
        var hcState = MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
            RequestedMode: MainWindowBackgroundMode.LiquidRainbow,
            HasUsableLocalImage: false,
            ImageLoadFailed: false,
            IsHighContrast: true,
            IsLightTheme: false,
            SystemAnimationsEnabled: true,
            IsHostVisible: true,
            IsWindowMinimized: false,
            IsWindowOffscreen: false,
            IsSurfaceLoaded: true,
            HasNonZeroBounds: true,
            RequestedMaterialStyle: WindowMaterialStyle.LiquidGlass));
        Assert.True(SidebarTerminalAppearancePolicy.Resolve(hcState, false, true).UseHighContrastSystemColors);

        var normalState = MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
            RequestedMode: MainWindowBackgroundMode.LiquidRainbow,
            HasUsableLocalImage: false,
            ImageLoadFailed: false,
            IsHighContrast: false,
            IsLightTheme: true,
            SystemAnimationsEnabled: true,
            IsHostVisible: true,
            IsWindowMinimized: false,
            IsWindowOffscreen: false,
            IsSurfaceLoaded: true,
            HasNonZeroBounds: true,
            RequestedMaterialStyle: WindowMaterialStyle.LiquidGlass));
        var solid = SidebarTerminalAppearancePolicy.Resolve(normalState, true, systemTransparencyEnabled: false);
        Assert.False(solid.UseHighContrastSystemColors);
        Assert.Equal((byte)255, solid.ScrimA);
        Assert.True(SidebarTerminalAppearancePolicy.ComputeContrastRatio(solid, isLightTheme: true) >= 7.0);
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
