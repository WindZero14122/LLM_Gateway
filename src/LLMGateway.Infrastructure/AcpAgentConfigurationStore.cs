using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Infrastructure;

/// <summary>Separate local files: executable paths and CLI state never enter WebDAV snapshots.</summary>
public sealed class AcpAgentConfigurationStore(IDataDirectoryProvider directories)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public string GetDirectory(string providerId) => directories.GetFilePath(Path.Combine("acp", Key(providerId)));
    public AcpAgentOptions Load(string providerId)
    {
        var path = Path.Combine(GetDirectory(providerId), "launch.json");
        if (!File.Exists(path)) throw new InvalidOperationException("Configure this ACP provider on this computer first.");
        var options = JsonSerializer.Deserialize<AcpAgentOptions>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException("Invalid ACP launch configuration.");
        options.Validate();
        return options;
    }
    public void Save(string providerId, AcpAgentOptions options)
    {
        options.Validate();
        var directory = GetDirectory(providerId);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "launch.json");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temporary, JsonSerializer.Serialize(options, Json)); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public static string Key(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
}
