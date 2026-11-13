using System.Text;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class CodexConfigRollbackTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("model = 'original'")]
    public void Rollback_restores_previous_config_or_removes_its_new_file(string? previous)
    {
        var path = Path.Combine(Path.GetTempPath(), "gateway-config-rollback-" + Guid.NewGuid().ToString("N") + ".toml");
        try
        {
            File.WriteAllText(path, "model = 'managed'", new UTF8Encoding(false));
            CodexIntegrationManager.RollbackWrittenConfig(path, previous, new UTF8Encoding(false), "model = 'managed'");
            if (previous is null) Assert.False(File.Exists(path));
            else Assert.Equal(previous, File.ReadAllText(path));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("model = 'original'")]
    public void Rollback_preserves_concurrent_manual_changes(string? previous)
    {
        var path = Path.Combine(Path.GetTempPath(), "gateway-config-rollback-" + Guid.NewGuid().ToString("N") + ".toml");
        try
        {
            File.WriteAllText(path, "model = 'manual'", new UTF8Encoding(false));
            Assert.Throws<InvalidOperationException>(() => CodexIntegrationManager.RollbackWrittenConfig(
                path, previous, new UTF8Encoding(false), "model = 'managed'"));
            Assert.Equal("model = 'manual'", File.ReadAllText(path));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
}
