using System.Text;
using LLMGateway.Core.Integrations;

namespace LLMGateway.Tests;

public sealed class DshProfileConfigurationFileTests
{
    [Fact]
    public void Read_and_write_preserve_utf8_bom_and_keep_one_backup()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "cordis.patch.yml");
            var original = "配置：中文\nvalue: old\n";
            File.WriteAllText(path, original, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var snapshot = DshProfileConfigurationFile.Read(path);
            var result = DshProfileConfigurationFile.Write(snapshot, original.Replace("old", "new", StringComparison.Ordinal));

            Assert.Equal(original.Replace("old", "new", StringComparison.Ordinal), File.ReadAllText(path, Encoding.UTF8));
            Assert.True(File.ReadAllBytes(path).AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
            Assert.Equal(path + DshProfileConfigurationFile.BackupSuffix, result.BackupPath);
            Assert.Equal(original, File.ReadAllText(result.BackupPath, Encoding.UTF8));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Write_stops_when_profile_changed_after_read()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "cordis.patch.yml");
            File.WriteAllText(path, "value: original\n", new UTF8Encoding(false));
            var snapshot = DshProfileConfigurationFile.Read(path);
            File.WriteAllText(path, "value: manual\n", new UTF8Encoding(false));

            var exception = Assert.Throws<InvalidOperationException>(() =>
                DshProfileConfigurationFile.Write(snapshot, "value: synchronized\n"));

            Assert.Contains("changed", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("value: manual\n", File.ReadAllText(path, Encoding.UTF8));
            Assert.False(File.Exists(path + DshProfileConfigurationFile.BackupSuffix));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Read_rejects_utf16_configuration()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "cordis.patch.yml");
            File.WriteAllText(path, "value: text\n", Encoding.Unicode);

            Assert.Throws<InvalidOperationException>(() => DshProfileConfigurationFile.Read(path));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "llm-gateway-dsh-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
