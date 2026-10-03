using System.Security.Cryptography;
using System.Text;

namespace LLMGateway.Core.Integrations;

/// <summary>A byte-stable snapshot of one DSH profile patch file.</summary>
public sealed record DshProfileConfigurationSnapshot(
    string Path,
    string Text,
    Encoding Encoding,
    byte[] ContentHash);

/// <summary>Result of writing an edited DSH profile patch file.</summary>
public sealed record DshProfileConfigurationWriteResult(string BackupPath);

/// <summary>
/// Reads and writes a DSH profile patch without normalizing unrelated content.
/// The fixed backup path keeps one immediately recoverable pre-sync version.
/// </summary>
public static class DshProfileConfigurationFile
{
    public const string BackupSuffix = ".bak-llm-gateway";

    public static DshProfileConfigurationSnapshot Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = System.IO.Path.GetFullPath(path);
        var bytes = File.ReadAllBytes(fullPath);
        var (text, encoding) = DecodeUtf8(bytes, fullPath);
        return new DshProfileConfigurationSnapshot(fullPath, text, encoding, SHA256.HashData(bytes));
    }

    public static DshProfileConfigurationWriteResult Write(
        DshProfileConfigurationSnapshot expected,
        string updatedText)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(updatedText);
        if (expected.ContentHash.Length != SHA256.HashSizeInBytes)
            throw new ArgumentException("The expected DSH profile hash is invalid.", nameof(expected));

        var fullPath = System.IO.Path.GetFullPath(expected.Path);
        var directory = System.IO.Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException("A DSH profile directory is required.");
        Directory.CreateDirectory(directory);

        var currentBytes = File.ReadAllBytes(fullPath);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(currentBytes), expected.ContentHash))
            throw new InvalidOperationException("The DSH profile changed after it was read; no configuration was replaced.");

        var backupPath = fullPath + BackupSuffix;
        var temporaryPath = System.IO.Path.Combine(
            directory,
            "." + System.IO.Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporaryPath, updatedText, expected.Encoding);

            // Re-read immediately before replacement so a concurrent manual
            // edit made while the candidate was being prepared is preserved.
            currentBytes = File.ReadAllBytes(fullPath);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(currentBytes), expected.ContentHash))
                throw new InvalidOperationException("The DSH profile changed while synchronization was being prepared; no configuration was replaced.");

            AtomicReplace(backupPath, currentBytes);
            AtomicMove(temporaryPath, fullPath);
            return new DshProfileConfigurationWriteResult(backupPath);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private static (string Text, Encoding Encoding) DecodeUtf8(byte[] bytes, string path)
    {
        if (bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE }) ||
            bytes.AsSpan().StartsWith(new byte[] { 0xFE, 0xFF }) ||
            bytes.AsSpan().StartsWith(new byte[] { 0x00, 0x00, 0xFE, 0xFF }) ||
            bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE, 0x00, 0x00 }))
        {
            throw new InvalidOperationException($"{path} is not a UTF-8 DSH profile patch.");
        }

        var hasBom = bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF });
        var content = hasBom ? bytes.AsSpan(3) : bytes.AsSpan();
        try
        {
            return (new UTF8Encoding(false, true).GetString(content), new UTF8Encoding(hasBom));
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidOperationException($"{path} is not valid UTF-8.", exception);
        }
    }

    private static void AtomicReplace(string path, byte[] content)
    {
        var directory = System.IO.Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("A DSH backup directory is required.");
        var temporaryPath = System.IO.Path.Combine(
            directory,
            "." + System.IO.Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            AtomicMove(temporaryPath, path);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private static void AtomicMove(string temporaryPath, string destinationPath)
    {
        IOException? lastError = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (File.Exists(destinationPath))
                {
                    File.Replace(temporaryPath, destinationPath, null, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(temporaryPath, destinationPath);
                }

                return;
            }
            catch (IOException exception)
            {
                lastError = exception;
                if (attempt < 4) Thread.Sleep(50 * (attempt + 1));
            }
        }

        throw new IOException(
            $"The DSH profile could not be replaced after 5 attempts. No content outside the selected profile was changed.",
            lastError);
    }
}
