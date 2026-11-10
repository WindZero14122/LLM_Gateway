using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Infrastructure.Sync;

internal static class SyncAttachmentPathPolicy
{
    public static string Resolve(IDataDirectoryProvider directories, string relativePath)
    {
        ArgumentNullException.ThrowIfNull(directories);
        var fullPath = Path.GetFullPath(directories.GetFilePath(relativePath));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directories.DirectoryPath));
        var relative = Path.GetRelativePath(root, fullPath);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("Sync attachment path is outside the data directory.");
        }

        var current = root;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if (!File.Exists(current) && !Directory.Exists(current)) continue;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException("Sync attachment paths cannot traverse reparse points.");
            }
        }

        return fullPath;
    }
}
