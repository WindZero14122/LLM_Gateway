namespace LLMGateway.App;

/// <summary>
/// 管理 Windows 开机自启动注册表项及启动模式判断。
/// </summary>
public static class AutoStartManager
{
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RunValueName = "LLMGateway";
    public const string SilentArgument = "--silent";

    /// <summary>
    /// 判断给定的命令行参数列表中是否包含静默启动参数。
    /// </summary>
    public static bool IsSilentLaunch(string[]? args)
    {
        if (args is null || args.Length == 0)
        {
            return false;
        }

        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, SilentArgument, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "-silent", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "/silent", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 格式化写入注册表 Run 键的值。
    /// </summary>
    public static string FormatRunKeyValue(string exePath, bool silent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exePath);
        var trimmed = exePath.Trim('\"');
        return silent ? $"\"{trimmed}\" {SilentArgument}" : $"\"{trimmed}\"";
    }

    /// <summary>
    /// 设置或清除开机自启动（HKCU Run 键）。
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static bool SetAutoStart(bool enabled, bool silent = false, Action<string>? log = null)
    {
        try
        {
            using var key = enabled
                ? Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
                : Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                return !enabled;
            }

            var exePath = Environment.ProcessPath ?? string.Empty;
            if (enabled)
            {
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    return false;
                }

                key.SetValue(RunValueName, FormatRunKeyValue(exePath, silent));
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }

            return true;
        }
        catch (Exception exception)
        {
            log?.Invoke("Auto-start registry update failed: " + exception);
            return false;
        }
    }
}
