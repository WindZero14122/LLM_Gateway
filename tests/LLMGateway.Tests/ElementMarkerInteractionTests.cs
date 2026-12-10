using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class ElementMarkerInteractionTests
{
    [Fact]
    public void Only_ctrl_shift_z_matches_launch_shortcut()
    {
        Assert.True(ElementMarkerInteraction.IsLaunchShortcut(
            ElementMarkerInteraction.TriggerVirtualKeyCode,
            controlDown: true,
            shiftDown: true,
            altDown: false));

        // Legacy Ctrl+Shift+M and plain undo/redo shortcuts must never trigger the marker.
        Assert.False(ElementMarkerInteraction.IsLaunchShortcut(0x4D, controlDown: true, shiftDown: true, altDown: false)); // Ctrl+Shift+M
        Assert.False(ElementMarkerInteraction.IsLaunchShortcut(0x5A, controlDown: true, shiftDown: false, altDown: false)); // Ctrl+Z
        Assert.False(ElementMarkerInteraction.IsLaunchShortcut(0x59, controlDown: true, shiftDown: false, altDown: false)); // Ctrl+Y
        Assert.False(ElementMarkerInteraction.IsLaunchShortcut(0x5A, controlDown: false, shiftDown: true, altDown: false)); // Shift+Z
        Assert.False(ElementMarkerInteraction.IsLaunchShortcut(0x5A, controlDown: true, shiftDown: true, altDown: true));   // Ctrl+Alt+Shift+Z
    }

    [Fact]
    public void Launch_shortcut_starts_only_when_enabled_and_second_shortcut_does_not_copy_or_exit()
    {
        var session = new ElementMarkerSessionState();

        var disabled = session.OnLaunchShortcut(isEnabled: false);
        Assert.False(disabled.Handled);
        Assert.False(disabled.Started);
        Assert.False(session.IsActive);

        var first = session.OnLaunchShortcut(isEnabled: true);
        Assert.True(first.Handled);
        Assert.True(first.Started);
        Assert.True(session.IsActive);

        var second = session.OnLaunchShortcut(isEnabled: true);
        Assert.True(second.Handled);
        Assert.False(second.Started);
        Assert.True(session.IsActive);
    }

    [Fact]
    public void Click_on_valid_target_copies_and_exits_while_miss_or_clipboard_failure_keeps_marker_active()
    {
        var session = new ElementMarkerSessionState();
        Assert.Equal(ElementMarkerClickOutcome.Ignored, session.OnPrimaryClick(hasValidTarget: true, () => true));

        session.OnLaunchShortcut(isEnabled: true);

        Assert.Equal(ElementMarkerClickOutcome.NoTarget, session.OnPrimaryClick(hasValidTarget: false, () => true));
        Assert.True(session.IsActive);

        Assert.Equal(ElementMarkerClickOutcome.CopyFailed, session.OnPrimaryClick(hasValidTarget: true, () => false));
        Assert.True(session.IsActive);

        var copied = false;
        Assert.Equal(ElementMarkerClickOutcome.CopiedAndExited, session.OnPrimaryClick(hasValidTarget: true, () =>
        {
            copied = true;
            return true;
        }));
        Assert.True(copied);
        Assert.False(session.IsActive);
    }

    [Fact]
    public void Escape_cancels_active_session_and_is_noop_when_inactive()
    {
        var session = new ElementMarkerSessionState();
        Assert.False(session.OnEscape());

        session.OnLaunchShortcut(isEnabled: true);
        Assert.True(session.OnEscape());
        Assert.False(session.IsActive);
        Assert.False(session.OnEscape());
    }

    [Fact]
    public void Element_marker_sources_and_readme_use_ctrl_shift_z_without_legacy_ctrl_shift_m()
    {
        var repoRoot = FindRepositoryRoot();
        var markerSource = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "ElementMarker.cs"));
        var settingsControlSource = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "Controls", "ElementMarkerSettingsControl.cs"));
        var interactionSource = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "ElementMarkerInteraction.cs"));
        var readme = File.ReadAllText(Path.Combine(repoRoot, "README.md"));

        Assert.Contains("VirtualKey.Z", markerSource, StringComparison.Ordinal);
        Assert.Contains("scope.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;", markerSource, StringComparison.Ordinal);
        Assert.Contains("scope.KeyboardAccelerators.Add(mark);", markerSource, StringComparison.Ordinal);
        Assert.DoesNotContain("VirtualKey.M", markerSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Ctrl+Shift+M", markerSource, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("ElementMarkerInteraction.SettingsDescription", settingsControlSource, StringComparison.Ordinal);
        Assert.Contains("ElementMarkerInteraction.SettingsToolTip", settingsControlSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Ctrl+Shift+M", settingsControlSource, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("Ctrl+Shift+Z", interactionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Ctrl+Shift+M", interactionSource, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("Ctrl+Shift+Z", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("Ctrl+Shift+M", readme, StringComparison.OrdinalIgnoreCase);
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
