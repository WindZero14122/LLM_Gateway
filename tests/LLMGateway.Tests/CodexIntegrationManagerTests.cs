using LLMGateway.Core;

namespace LLMGateway.Tests;

/// <summary>
/// Covers the config transformation used by CodexIntegrationManager.Refresh.
/// The WinUI App project is not referenced by the cross-platform test project.
/// </summary>
public sealed class CodexIntegrationManagerTests
{
    [Fact]
    public void Refresh_migrates_legacy_selection_and_keeps_configured_gateway_port()
    {
        const string original = "model = \"小米MiMo/MiMo-v2.6-Flash\"\n[features]\nx = true\n";
        var modelSlug = CodexModelIdAlias.ToSlug("小米MiMo/MiMo-v2.6-Flash");
        var catalog = $$"""{"models":[{"slug":"{{modelSlug}}","display_name":"小米MiMo/MiMo-v2.6-Flash"}]}""";
        var managed = CodexUserConfigEditor.Apply(original, "catalog.json", 8321, "auth.ps1");

        var refreshed = CodexUserConfigEditor.Apply(
            managed,
            "catalog.json",
            CodexUserConfigEditor.ReadManagedGatewayPort(managed),
            "auth.ps1",
            catalog);

        Assert.Equal(8321, CodexUserConfigEditor.ReadManagedGatewayPort(refreshed));
        Assert.Contains($"model = \"{modelSlug}\"", refreshed);
        Assert.Equal(original, CodexUserConfigEditor.Restore(refreshed));
    }
}
