using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Infrastructure;

/// <summary>Separate local files: executable paths and CLI state never enter WebDAV snapshots.</summary>
public sealed class AcpAgentConfigurationStore(IDataDirectoryProvider directories)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private const int OwnershipSchemaVersion = 1;

    public string GetDirectory(string providerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        return directories.GetFilePath(Path.Combine("acp", Key(providerId)));
    }

    public AcpAgentOptions Load(string providerId)
    {
        var directory = GetDirectory(providerId);
        EnsureDirectoryIsNotReparsePoint(directory);
        var path = Path.Combine(directory, "launch.json");
        if (!File.Exists(path)) throw new InvalidOperationException("Configure this ACP provider on this computer first.");
        var options = JsonSerializer.Deserialize<AcpAgentOptions>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException("Invalid ACP launch configuration.");
        options.Validate();
        EnsureOwnership(providerId, directory);
        return options;
    }

    public bool Exists(string providerId) => File.Exists(Path.Combine(GetDirectory(providerId), "launch.json"));

    public StagedAcpAgentConfiguration Stage(string providerId, AcpAgentOptions options)
    {
        options.Validate();
        var directory = GetDirectory(providerId);
        Directory.CreateDirectory(directory);
        EnsureDirectoryIsNotReparsePoint(directory);
        EnsureOwnership(providerId, directory, allowNewDirectory: true);
        var path = Path.Combine(directory, "launch.json");
        string? backup = null;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (File.Exists(path))
            {
                backup = path + ".backup." + Guid.NewGuid().ToString("N") + ".tmp";
                File.Copy(path, backup, overwrite: false);
            }

            File.WriteAllText(temporary, JsonSerializer.Serialize(options, Json));
            return new StagedAcpAgentConfiguration(path, temporary, backup);
        }
        catch
        {
            if (File.Exists(temporary)) File.Delete(temporary);
            if (backup is not null && File.Exists(backup)) File.Delete(backup);
            throw;
        }
    }

    public void Save(string providerId, AcpAgentOptions options)
    {
        var staged = Stage(providerId, options);
        staged.Commit();
        staged.Accept();
    }

    public PreparedAcpAgentConfigurationDeletion PrepareDelete(string providerId)
    {
        var directory = GetDirectory(providerId);
        if (!Directory.Exists(directory)) return new(null, null);
        EnsureDirectoryIsNotReparsePoint(directory);
        EnsureOwnership(providerId, directory);
        var stagedDirectory = directory + ".delete." + Guid.NewGuid().ToString("N");
        Directory.Move(directory, stagedDirectory);
        return new(directory, stagedDirectory);
    }

    public static string Key(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    private static void EnsureOwnership(string providerId, string directory, bool allowNewDirectory = false)
    {
        var ownershipPath = Path.Combine(directory, "owner.json");
        if (File.Exists(ownershipPath))
        {
            var ownership = JsonSerializer.Deserialize<AcpAgentConfigurationOwnership>(File.ReadAllText(ownershipPath), Json)
                ?? throw new AcpConfigurationStorageException("ACP 配置目录的所有权标记无效，已拒绝修改。");
            if (ownership.SchemaVersion != OwnershipSchemaVersion ||
                !string.Equals(ownership.ProviderId, providerId, StringComparison.Ordinal))
            {
                throw new AcpConfigurationStorageException("ACP 配置目录不属于当前供应商，已拒绝修改。");
            }
        }

        var configurationPath = Path.Combine(directory, "launch.json");
        if (File.Exists(configurationPath))
        {
            var options = JsonSerializer.Deserialize<AcpAgentOptions>(File.ReadAllText(configurationPath), Json)
                ?? throw new AcpConfigurationStorageException("ACP 本机配置无效，已拒绝修改。");
            options.Validate();
        }
        else if (!allowNewDirectory || Directory.EnumerateFileSystemEntries(directory).Any())
        {
            throw new AcpConfigurationStorageException("无法验证 ACP 配置目录的所有权，已拒绝修改。");
        }

        if (!File.Exists(ownershipPath))
        {
            WriteOwnershipMarker(ownershipPath, providerId);
        }
    }

    private static void WriteOwnershipMarker(string path, string providerId)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(
                new AcpAgentConfigurationOwnership(OwnershipSchemaVersion, providerId),
                Json));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static void EnsureDirectoryIsNotReparsePoint(string directory)
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
        {
            throw new AcpConfigurationStorageException("ACP 配置目录不能是符号链接或目录联接，已拒绝访问。");
        }
    }
}

public sealed class PreparedAcpAgentConfigurationDeletion(string? originalPath, string? stagedPath)
{
    public bool IsNoOp => stagedPath is null;

    public void Restore()
    {
        if (originalPath is not null && stagedPath is not null && Directory.Exists(stagedPath) && !Directory.Exists(originalPath))
        {
            Directory.Move(stagedPath, originalPath);
        }
    }

    public void DiscardQuarantine()
    {
        if (stagedPath is null || !Directory.Exists(stagedPath)) return;
        try
        {
            Directory.Delete(stagedPath, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The provider is already deleted. Keep the quarantined directory hidden
            // rather than reporting a delete that cannot be rolled back safely.
        }
    }
}

public sealed class StagedAcpAgentConfiguration(string destinationPath, string temporaryPath, string? backupPath)
{
    public void Discard()
    {
        if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        if (backupPath is not null && File.Exists(backupPath)) File.Delete(backupPath);
    }

    public void Commit()
    {
        try { File.Move(temporaryPath, destinationPath, true); }
        finally { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
    }

    public void Rollback()
    {
        if (backupPath is null)
        {
            if (File.Exists(destinationPath)) File.Delete(destinationPath);
            return;
        }

        if (!File.Exists(backupPath))
        {
            throw new InvalidOperationException("ACP configuration rollback snapshot is missing.");
        }

        File.Move(backupPath, destinationPath, true);
    }

    public void Accept()
    {
        if (backupPath is null || !File.Exists(backupPath)) return;
        try { File.Delete(backupPath); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A stale backup is inert and can be retained for diagnostics.
        }
    }
}

public sealed record AcpAgentConfigurationOwnership(int SchemaVersion, string ProviderId);

public sealed class AcpConfigurationStorageException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);

public sealed class AcpConfigurationTransactionException(string message, Exception innerException)
    : InvalidOperationException(message, innerException);
