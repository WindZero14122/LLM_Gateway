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
/// Uses the current user's LocalApplicationData directory. The directory is
/// created on construction and is never placed below the process working tree
/// by default.
/// </summary>
public class LocalAppDataDirectoryProvider : IDataDirectoryProvider
{
    public const string DefaultApplicationName = "LLMGateway";

    private readonly string _directoryPath;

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

        var root = string.IsNullOrWhiteSpace(dataDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : dataDirectory;

        if (string.IsNullOrWhiteSpace(root))
        {
            throw new InvalidOperationException("The user's local application data directory is unavailable.");
        }

        root = Path.GetFullPath(root);
        _directoryPath = Path.GetFullPath(Path.Combine(root, applicationName));
        Directory.CreateDirectory(_directoryPath);
    }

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
