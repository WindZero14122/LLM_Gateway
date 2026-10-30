using System.Text.Json;

namespace LLMGateway.Infrastructure;

/// <summary>
/// Resolves the directory used for local application data.
/// </summary>
public interface IDataDirectoryProvider
{
    /// <summary>The absolute directory in which gateway data is kept.</summary>
    string DirectoryPath { get; }

    /// <summary>
    /// Resolves a file below <see cref="DirectoryPath"/>. Traversal outside the
    /// application directory is rejected.
    /// </summary>
    string GetFilePath(string relativePath);
}

/// <summary>
/// Uses the installation's data directory for new installations. Existing
/// LocalApplicationData data stays active until an explicit offline migration
/// records a valid location marker.
/// </summary>
public class LocalAppDataDirectoryProvider : IDataDirectoryProvider
{
    public const string DefaultApplicationName = "LLMGateway";
    public const string DataDirectoryEnvironmentVariable = "LLMGATEWAY_DATA_DIRECTORY";
    internal const string MigrationMarkerFileName = "data-directory-migration.json";
    private const int MigrationMarkerSchemaVersion = 1;

    private string _directoryPath;

    /// <param name="applicationName">
    /// A single directory name. Path separators and rooted names are rejected.
    /// </param>
    /// <param name="dataDirectory">
    /// Optional explicit directory, primarily useful for tests or an
    /// administrator-managed data root. The path is normalized and created.
    /// </param>
    public LocalAppDataDirectoryProvider(
        string applicationName = DefaultApplicationName,
        string? dataDirectory = null)
        : this(
            applicationName,
            dataDirectory,
            AppContext.BaseDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetEnvironmentVariable)
    {
    }

    internal LocalAppDataDirectoryProvider(
        string applicationName,
        string? dataDirectory,
        string applicationBaseDirectory,
        string localApplicationDataDirectory,
        Func<string, string?>? environmentVariableGetter = null)
    {
        if (string.IsNullOrWhiteSpace(applicationName))
        {
            throw new ArgumentException("An application name is required.", nameof(applicationName));
        }

        if (applicationName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            applicationName.IndexOf(Path.DirectorySeparatorChar) >= 0 ||
            applicationName.IndexOf(Path.AltDirectorySeparatorChar) >= 0 ||
            Path.IsPathRooted(applicationName) ||
            applicationName is "." or "..")
        {
            throw new ArgumentException("Application name must be a single directory name.", nameof(applicationName));
        }

        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            var configuredDirectory = environmentVariableGetter?.Invoke(DataDirectoryEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(configuredDirectory))
            {
                if (!Path.IsPathFullyQualified(configuredDirectory))
                {
                    throw new ArgumentException(
                        $"The {DataDirectoryEnvironmentVariable} environment variable must contain an absolute path.",
                        DataDirectoryEnvironmentVariable);
                }

                _directoryPath = Path.GetFullPath(configuredDirectory);
                Directory.CreateDirectory(_directoryPath);
                return;
            }

            if (string.IsNullOrWhiteSpace(applicationBaseDirectory))
            {
                throw new ArgumentException("An application base directory is required.", nameof(applicationBaseDirectory));
            }

            _directoryPath = ResolveDefaultDirectory(
                applicationName,
                applicationBaseDirectory,
                localApplicationDataDirectory);
            // Do not fall back to a different (possibly empty) root when the
            // install-local location is not writable. Report the real error.
            Directory.CreateDirectory(_directoryPath);

            return;
        }

        // Keep the explicit override's established meaning: it is the parent
        // directory, with applicationName appended below it.
        var root = Path.GetFullPath(dataDirectory);
        _directoryPath = Path.GetFullPath(Path.Combine(root, applicationName));
        Directory.CreateDirectory(_directoryPath);
    }

    /// <summary>
    /// Resolves the normal install-local location, preserving populated legacy
    /// data unless a migration marker points to this exact install directory.
    /// This overload is internal so path selection can be tested without touching
    /// the current user's LocalApplicationData or the real installation folder.
    /// </summary>
    internal static string ResolveDefaultDirectory(
        string applicationName,
        string applicationBaseDirectory,
        string localApplicationDataDirectory)
    {
        var installDataDirectory = Path.Combine(Path.GetFullPath(applicationBaseDirectory), "data");
        var targetDirectory = string.Equals(applicationName, DefaultApplicationName, StringComparison.OrdinalIgnoreCase)
            ? installDataDirectory
            : Path.Combine(installDataDirectory, applicationName);
        targetDirectory = Path.GetFullPath(targetDirectory);

        var legacyDirectory = GetLegacyDirectory(applicationName, localApplicationDataDirectory);
        if (legacyDirectory is null || !Directory.Exists(legacyDirectory))
        {
            return targetDirectory;
        }

        var markerPath = Path.Combine(legacyDirectory, MigrationMarkerFileName);
        if (File.Exists(markerPath))
        {
            if (IsValidMigrationMarker(markerPath, targetDirectory))
            {
                return targetDirectory;
            }

            // The marker indicates a migration was attempted. Refuse to select
            // either location silently if it is damaged or its destination is
            // missing; the preserved source can be restored after repair.
            throw new InvalidOperationException(
                $"The data-directory migration marker at '{markerPath}' is invalid or its target is incomplete. Restore the migration target or remove the marker after verifying the legacy data before starting the Gateway.");
        }

        var legacyHasData = HasAnyFiles(legacyDirectory);
        var targetHasData = HasAnyFiles(targetDirectory);
        if (legacyHasData && targetHasData)
        {
            throw new InvalidOperationException(
                $"Both legacy and install-local data directories contain files but no valid migration marker exists. Set {DataDirectoryEnvironmentVariable} to the verified authoritative absolute path before starting the Gateway.");
        }

        return legacyHasData ? legacyDirectory : targetDirectory;
    }

    private static string? GetLegacyDirectory(string applicationName, string localApplicationDataDirectory)
        => string.IsNullOrWhiteSpace(localApplicationDataDirectory)
            ? null
            : Path.GetFullPath(Path.Combine(localApplicationDataDirectory, applicationName));

    private static bool IsValidMigrationMarker(string markerPath, string expectedTargetDirectory)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(markerPath));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("schemaVersion", out var version) ||
                version.ValueKind != JsonValueKind.Number ||
                version.GetInt32() != MigrationMarkerSchemaVersion ||
                !root.TryGetProperty("targetDirectory", out var target) ||
                target.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(target.GetString()))
            {
                return false;
            }

            var markerTarget = Path.GetFullPath(target.GetString()!);
            var expected = Path.GetFullPath(expectedTargetDirectory);
            return string.Equals(markerTarget, expected, GetPathComparison()) &&
                Directory.Exists(expected) &&
                File.Exists(Path.Combine(expected, "gateway.db"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool HasAnyFiles(string directory)
    {
        try
        {
            var pending = new Stack<string>();
            pending.Push(directory);
            while (pending.Count > 0)
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(pending.Pop()))
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        // Treat links conservatively as data, without following them.
                        return true;
                    }

                    if ((attributes & FileAttributes.Directory) == 0)
                    {
                        return true;
                    }

                    pending.Push(entry);
                }
            }

            return false;
        }
        catch (DirectoryNotFoundException)
        {
            // The install-local target is intentionally absent for a first-run
            // install. Other inspection failures remain conservative below.
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Inability to inspect legacy data must not select a new empty root.
            return true;
        }
    }

    private static StringComparison GetPathComparison()
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public string DirectoryPath => _directoryPath;

    // Alias used by callers that prefer the more descriptive property name.
    public string DataDirectory => _directoryPath;

    public string GetFilePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ArgumentException("A relative file path is required.", nameof(relativePath));
        }

        var candidate = Path.GetFullPath(Path.Combine(_directoryPath, relativePath));
        var relative = Path.GetRelativePath(_directoryPath, candidate);
        if (Path.IsPathRooted(relative) ||
            relative.Equals("..", StringComparison.Ordinal) ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ArgumentException("The file path must remain inside the application data directory.", nameof(relativePath));
        }

        var parent = Path.GetDirectoryName(candidate);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        return candidate;
    }
}

/// <summary>Short alias for <see cref="LocalAppDataDirectoryProvider"/>.</summary>
public sealed class LocalDataDirectoryProvider : LocalAppDataDirectoryProvider
{
    public LocalDataDirectoryProvider(
        string applicationName = DefaultApplicationName,
        string? dataDirectory = null)
        : base(applicationName, dataDirectory)
    {
    }
}

/// <summary>
/// A locator-shaped alias kept for composition roots that use that terminology.
/// </summary>
public sealed class DataDirectoryLocator : IDataDirectoryProvider
{
    private readonly LocalAppDataDirectoryProvider _provider;

    public DataDirectoryLocator(
        string applicationName = LocalAppDataDirectoryProvider.DefaultApplicationName,
        string? dataDirectory = null)
    {
        _provider = new LocalAppDataDirectoryProvider(applicationName, dataDirectory);
    }

    public string DirectoryPath => _provider.DirectoryPath;

    public string GetFilePath(string relativePath) => _provider.GetFilePath(relativePath);
}

/// <summary>Shared default provider used by the desktop app and its embedded server.</summary>
public static class GatewayDataDirectories
{
    private static readonly Lazy<IDataDirectoryProvider> DefaultProvider =
        new(static () => new LocalAppDataDirectoryProvider());

    public static IDataDirectoryProvider Default => DefaultProvider.Value;
}
