using System.Runtime.InteropServices;
using Windows.Management.Deployment;

namespace LLMGateway.App;

internal static class CodexDesktopPackageLocator
{
    public static string? FindCliPath()
    {
        try
        {
            // Empty SID selects the current Windows user, not staged packages
            // or installations owned by other users under WindowsApps.
            var packages = new PackageManager().FindPackagesForUser(string.Empty, "OpenAI.Codex_2p2nqsd0c76g0")
                .Where(package => !package.IsFramework && !package.IsResourcePackage)
                .ToArray();
            return packages.Length == 1
                ? Path.Combine(packages[0].InstalledLocation.Path, "app", "resources", "codex.exe")
                : null;
        }
        catch (Exception exception) when (exception is COMException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
