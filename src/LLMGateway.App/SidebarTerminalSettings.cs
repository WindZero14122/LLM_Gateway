using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLMGateway.App;

internal enum SidebarTerminalProfileKind
{
    Auto,
    PowerShell7,
    WindowsPowerShell,
    CommandPrompt,
    GitBash,
    Wsl,
    Custom
}

internal enum SidebarTerminalShellFamily
{
    PowerShell,
    Cmd,
    PosixShell,
    Wsl,
    Custom
}

internal sealed class SidebarTerminalSettings
{
    public const string SettingKey = "Sidebar.TerminalProfile";

    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public SidebarTerminalProfileKind ProfileKind { get; set; } = SidebarTerminalProfileKind.Auto;

    public string CustomExecutablePath { get; set; } = string.Empty;

    public string CustomArguments { get; set; } = string.Empty;

    public SidebarTerminalSettings Clone() => new()
    {
        ProfileKind = ProfileKind,
        CustomExecutablePath = CustomExecutablePath,
        CustomArguments = CustomArguments
    };

    public string ToJson() => JsonSerializer.Serialize(Normalize(this), JsonOptions);

    public static SidebarTerminalSettings FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new SidebarTerminalSettings();

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return new SidebarTerminalSettings();

            var settings = new SidebarTerminalSettings();
            if (TryGetProperty(document.RootElement, nameof(ProfileKind), out var profileKind))
                settings.ProfileKind = ReadEnum(profileKind, SidebarTerminalProfileKind.Auto);
            if (TryGetProperty(document.RootElement, nameof(CustomExecutablePath), out var customPath))
                settings.CustomExecutablePath = ReadString(customPath);
            if (TryGetProperty(document.RootElement, nameof(CustomArguments), out var customArgs))
                settings.CustomArguments = ReadString(customArgs);

            return Normalize(settings);
        }
        catch (JsonException)
        {
            return new SidebarTerminalSettings();
        }
    }

    public static SidebarTerminalSettings Normalize(SidebarTerminalSettings? source)
    {
        source ??= new SidebarTerminalSettings();
        return new SidebarTerminalSettings
        {
            ProfileKind = Enum.IsDefined(source.ProfileKind) ? source.ProfileKind : SidebarTerminalProfileKind.Auto,
            CustomExecutablePath = CleanSingleLine(source.CustomExecutablePath),
            CustomArguments = CleanSingleLine(source.CustomArguments)
        };
    }

    private static string CleanSingleLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        var trimmed = value.Trim();
        return trimmed.Any(char.IsControl) ? string.Empty : trimmed;
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    private static bool TryGetProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string ReadString(JsonElement element)
        => element.ValueKind == JsonValueKind.String ? element.GetString() ?? string.Empty : string.Empty;

    private static T ReadEnum<T>(JsonElement element, T fallback) where T : struct, Enum
    {
        if (element.ValueKind == JsonValueKind.String &&
            Enum.TryParse<T>(element.GetString(), ignoreCase: true, out var stringValue) &&
            Enum.IsDefined(stringValue))
            return stringValue;
        if (element.ValueKind == JsonValueKind.Number &&
            element.TryGetInt32(out var integerValue) &&
            Enum.IsDefined(typeof(T), integerValue))
            return (T)Enum.ToObject(typeof(T), integerValue);
        return fallback;
    }
}

internal sealed record SidebarTerminalShellOption(
    SidebarTerminalProfileKind Kind,
    string Label,
    string ShortLabel,
    string? DetectedPath,
    bool IsAvailable);

internal sealed record SidebarTerminalLaunchSpec(
    SidebarTerminalProfileKind EffectiveKind,
    SidebarTerminalShellFamily Family,
    string DisplayName,
    string ExecutablePath,
    string Arguments,
    IReadOnlyDictionary<string, string>? ExtraEnvironment,
    bool SupportsPowerShellIntegration);

internal readonly record struct SidebarTerminalResolveResult(
    bool Succeeded,
    SidebarTerminalLaunchSpec? Spec,
    string? ErrorMessage);

internal static class SidebarTerminalShellCatalog
{
    private const string PowerShellBootstrapScript = """
        [Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
        [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
        $OutputEncoding = [Console]::OutputEncoding
        $PSDefaultParameterValues['Get-Content:Encoding'] = 'UTF8'
        $script:__gwOriginalPrompt = if (Test-Path Function:\prompt) { (Get-Item Function:\prompt).ScriptBlock } else { $null }
        $script:__gwPrompted = $false
        function global:prompt {
            $__gwOk = $?
            $__gwCode = $LASTEXITCODE
            $__gwEsc = [char]27
            $__gwBel = [char]7
            if ($script:__gwPrompted) {
                $__gwExit = if ($__gwOk) { 0 } elseif ($null -ne $__gwCode -and $__gwCode -ne 0) { $__gwCode } else { 1 }
                [Console]::Write("$__gwEsc]133;D;$__gwExit$__gwBel")
            }
            $script:__gwPrompted = $true
            [Console]::Write("$__gwEsc]9;9;$($PWD.ProviderPath)$__gwBel")
            [Console]::Write("$__gwEsc]133;A$__gwBel")
            $__gwText = if ($null -ne $script:__gwOriginalPrompt) { & $script:__gwOriginalPrompt } else { "PS $($executionContext.SessionState.Path.CurrentLocation)> " }
            if ([string]::IsNullOrEmpty($__gwText)) { $__gwText = "PS $($executionContext.SessionState.Path.CurrentLocation)> " }
            return "$__gwText$__gwEsc]133;B$__gwBel"
        }
        """;

    private static readonly string EncodedPowerShellBootstrap =
        Convert.ToBase64String(Encoding.Unicode.GetBytes(PowerShellBootstrapScript));

    internal const string CommandPromptArguments = "/K \"chcp 65001 >nul & prompt $E]9;9;$P$E\\$P$G\"";

    internal static IReadOnlyList<SidebarTerminalShellOption> DetectOptions(
        Func<string, bool>? fileExists = null,
        Func<string, string?>? getEnv = null,
        string? systemDirectory = null)
    {
        var exists = fileExists ?? File.Exists;
        var env = getEnv ?? Environment.GetEnvironmentVariable;
        var sysDir = systemDirectory ?? Environment.SystemDirectory;

        var pwshPath = FindPowerShell7(exists, env);
        var winPsPath = FindSystemExecutable(sysDir, Path.Combine("WindowsPowerShell", "v1.0", "powershell.exe"), exists);
        var cmdPath = FindSystemExecutable(sysDir, "cmd.exe", exists);
        var gitBashPath = FindGitBash(exists, env);
        var wslPath = FindSystemExecutable(sysDir, "wsl.exe", exists);

        var autoTarget = pwshPath is not null ? "PowerShell 7"
            : winPsPath is not null ? "Windows PowerShell"
            : cmdPath is not null ? "CMD"
            : "\u672a\u68c0\u6d4b\u5230";

        return
        [
            new(
                SidebarTerminalProfileKind.Auto,
                "\u81ea\u52a8\u9009\u62e9\uff08\u4f18\u5148 PowerShell 7\uff09",
                autoTarget,
                pwshPath ?? winPsPath ?? cmdPath,
                pwshPath is not null || winPsPath is not null || cmdPath is not null),
            new(
                SidebarTerminalProfileKind.PowerShell7,
                "PowerShell 7",
                "PowerShell 7",
                pwshPath,
                pwshPath is not null),
            new(
                SidebarTerminalProfileKind.WindowsPowerShell,
                "Windows PowerShell",
                "PowerShell",
                winPsPath,
                winPsPath is not null),
            new(
                SidebarTerminalProfileKind.CommandPrompt,
                "\u547d\u4ee4\u63d0\u793a\u7b26 (CMD)",
                "CMD",
                cmdPath,
                cmdPath is not null),
            new(
                SidebarTerminalProfileKind.GitBash,
                "Git Bash",
                "Git Bash",
                gitBashPath,
                gitBashPath is not null),
            new(
                SidebarTerminalProfileKind.Wsl,
                "WSL",
                "WSL",
                wslPath,
                wslPath is not null),
            new(
                SidebarTerminalProfileKind.Custom,
                "\u81ea\u5b9a\u4e49\u7ec8\u7aef\u7a0b\u5e8f",
                "\u81ea\u5b9a\u4e49",
                null,
                true)
        ];
    }

    internal static SidebarTerminalResolveResult ResolveLaunchSpec(
        SidebarTerminalSettings? settings,
        Func<string, bool>? fileExists = null,
        Func<string, string?>? getEnv = null,
        string? systemDirectory = null)
    {
        var normalized = SidebarTerminalSettings.Normalize(settings);
        var exists = fileExists ?? File.Exists;
        var env = getEnv ?? Environment.GetEnvironmentVariable;
        var sysDir = systemDirectory ?? Environment.SystemDirectory;

        var pwshPath = FindPowerShell7(exists, env);
        var winPsPath = FindSystemExecutable(sysDir, Path.Combine("WindowsPowerShell", "v1.0", "powershell.exe"), exists);
        var cmdPath = FindSystemExecutable(sysDir, "cmd.exe", exists);
        var gitBashPath = FindGitBash(exists, env);
        var wslPath = FindSystemExecutable(sysDir, "wsl.exe", exists);

        return normalized.ProfileKind switch
        {
            SidebarTerminalProfileKind.Auto => ResolveAuto(pwshPath, winPsPath, cmdPath),
            SidebarTerminalProfileKind.PowerShell7 => pwshPath is not null
                ? SuccessPowerShell(SidebarTerminalProfileKind.PowerShell7, "PowerShell 7", pwshPath)
                : Failure("\u672a\u68c0\u6d4b\u5230 PowerShell 7\uff08pwsh.exe\uff09\uff0c\u8bf7\u5b89\u88c5\u6216\u5207\u6362\u5176\u4ed6\u7ec8\u7aef\u7a0b\u5e8f\u3002"),
            SidebarTerminalProfileKind.WindowsPowerShell => winPsPath is not null
                ? SuccessPowerShell(SidebarTerminalProfileKind.WindowsPowerShell, "Windows PowerShell", winPsPath)
                : Failure("\u672a\u68c0\u6d4b\u5230 Windows PowerShell\uff08powershell.exe\uff09\u3002"),
            SidebarTerminalProfileKind.CommandPrompt => cmdPath is not null
                ? new SidebarTerminalResolveResult(
                    true,
                    new SidebarTerminalLaunchSpec(
                        SidebarTerminalProfileKind.CommandPrompt,
                        SidebarTerminalShellFamily.Cmd,
                        "CMD",
                        cmdPath,
                        CommandPromptArguments,
                        null,
                        false),
                    null)
                : Failure("\u672a\u68c0\u6d4b\u5230\u547d\u4ee4\u63d0\u793a\u7b26\uff08cmd.exe\uff09\u3002"),
            SidebarTerminalProfileKind.GitBash => gitBashPath is not null
                ? new SidebarTerminalResolveResult(
                    true,
                    new SidebarTerminalLaunchSpec(
                        SidebarTerminalProfileKind.GitBash,
                        SidebarTerminalShellFamily.PosixShell,
                        "Git Bash",
                        gitBashPath,
                        "--login -i",
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["CHERE_INVOKING"] = "1" },
                        false),
                    null)
                : Failure("\u672a\u68c0\u6d4b\u5230 Git Bash\uff08bash.exe\uff09\uff0c\u8bf7\u5b89\u88c5 Git for Windows \u6216\u4f7f\u7528\u81ea\u5b9a\u4e49\u8def\u5f84\u3002"),
            SidebarTerminalProfileKind.Wsl => wslPath is not null
                ? new SidebarTerminalResolveResult(
                    true,
                    new SidebarTerminalLaunchSpec(
                        SidebarTerminalProfileKind.Wsl,
                        SidebarTerminalShellFamily.Wsl,
                        "WSL",
                        wslPath,
                        string.Empty,
                        null,
                        false),
                    null)
                : Failure("\u672a\u68c0\u6d4b\u5230 WSL\uff08wsl.exe\uff09\u3002"),
            SidebarTerminalProfileKind.Custom => ResolveCustom(normalized, exists),
            _ => ResolveAuto(pwshPath, winPsPath, cmdPath)
        };
    }

    internal static string GetShortLabel(
        SidebarTerminalSettings? settings,
        Func<string, bool>? fileExists = null,
        Func<string, string?>? getEnv = null,
        string? systemDirectory = null)
    {
        var normalized = SidebarTerminalSettings.Normalize(settings);
        if (normalized.ProfileKind == SidebarTerminalProfileKind.Custom)
        {
            var fileName = Path.GetFileNameWithoutExtension(normalized.CustomExecutablePath);
            return string.IsNullOrWhiteSpace(fileName) ? "\u81ea\u5b9a\u4e49" : fileName;
        }

        var resolved = ResolveLaunchSpec(normalized, fileExists, getEnv, systemDirectory);
        if (resolved.Succeeded && resolved.Spec is { } spec)
            return spec.EffectiveKind == SidebarTerminalProfileKind.WindowsPowerShell ? "PowerShell" : spec.DisplayName;

        return normalized.ProfileKind switch
        {
            SidebarTerminalProfileKind.PowerShell7 => "PowerShell 7",
            SidebarTerminalProfileKind.WindowsPowerShell => "PowerShell",
            SidebarTerminalProfileKind.CommandPrompt => "CMD",
            SidebarTerminalProfileKind.GitBash => "Git Bash",
            SidebarTerminalProfileKind.Wsl => "WSL",
            _ => "\u7ec8\u7aef"
        };
    }

    internal static string? FormatChangeDirectoryCommand(SidebarTerminalShellFamily family, string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return null;

        return family switch
        {
            SidebarTerminalShellFamily.PowerShell =>
                $"Set-Location -LiteralPath '{directoryPath.Replace("'", "''", StringComparison.Ordinal)}'",
            SidebarTerminalShellFamily.Cmd =>
                $"cd /d \"{directoryPath}\"",
            SidebarTerminalShellFamily.PosixShell =>
                $"cd '{EscapePosixSingleQuoted(directoryPath.Replace('\\', '/'))}'",
            SidebarTerminalShellFamily.Wsl =>
                $"cd '{EscapePosixSingleQuoted(ConvertToWslPath(directoryPath))}'",
            _ => null
        };
    }

    internal static string BuildPowerShellArguments()
        => $"-NoLogo -NoExit -EncodedCommand {EncodedPowerShellBootstrap}";

    private static SidebarTerminalResolveResult ResolveAuto(string? pwshPath, string? winPsPath, string? cmdPath)
    {
        if (pwshPath is not null)
            return SuccessPowerShell(SidebarTerminalProfileKind.PowerShell7, "PowerShell 7", pwshPath);
        if (winPsPath is not null)
            return SuccessPowerShell(SidebarTerminalProfileKind.WindowsPowerShell, "Windows PowerShell", winPsPath);
        if (cmdPath is not null)
            return new SidebarTerminalResolveResult(
                true,
                new SidebarTerminalLaunchSpec(
                    SidebarTerminalProfileKind.CommandPrompt,
                    SidebarTerminalShellFamily.Cmd,
                    "CMD",
                    cmdPath,
                    CommandPromptArguments,
                    null,
                    false),
                null);
        return Failure("\u672a\u68c0\u6d4b\u5230\u53ef\u7528\u7684\u7ec8\u7aef\u7a0b\u5e8f\uff08pwsh.exe / powershell.exe / cmd.exe\uff09\u3002");
    }

    private static SidebarTerminalResolveResult ResolveCustom(SidebarTerminalSettings settings, Func<string, bool> exists)
    {
        var path = settings.CustomExecutablePath;
        if (string.IsNullOrWhiteSpace(path))
            return Failure("\u8bf7\u5148\u9009\u62e9\u6216\u586b\u5199\u81ea\u5b9a\u4e49\u7ec8\u7aef\u7a0b\u5e8f\u7684\u5b8c\u6574\u8def\u5f84\u3002");
        if (path.Contains('"') || path.Contains('\0') || path.Any(char.IsControl))
            return Failure("\u81ea\u5b9a\u4e49\u7ec8\u7aef\u8def\u5f84\u5305\u542b\u65e0\u6548\u5b57\u7b26\u3002");
        if (!Path.IsPathFullyQualified(path))
            return Failure("\u81ea\u5b9a\u4e49\u7ec8\u7aef\u8def\u5f84\u5fc5\u987b\u662f\u7edd\u5bf9\u8def\u5f84\u3002");
        if (!exists(path))
            return Failure($"\u627e\u4e0d\u5230\u81ea\u5b9a\u4e49\u7ec8\u7aef\u7a0b\u5e8f\uff1a{path}");

        var args = settings.CustomArguments;
        if (args.Contains('\0') || args.Any(char.IsControl))
            return Failure("\u81ea\u5b9a\u4e49\u542f\u52a8\u53c2\u6570\u5305\u542b\u65e0\u6548\u5b57\u7b26\u3002");

        var fileName = Path.GetFileName(path);
        var displayName = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(displayName))
            displayName = "\u81ea\u5b9a\u4e49";

        if (string.IsNullOrWhiteSpace(args) &&
            (fileName.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase) ||
             fileName.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase)))
        {
            return SuccessPowerShell(SidebarTerminalProfileKind.Custom, displayName, path);
        }

        return new SidebarTerminalResolveResult(
            true,
            new SidebarTerminalLaunchSpec(
                SidebarTerminalProfileKind.Custom,
                SidebarTerminalShellFamily.Custom,
                displayName,
                path,
                args.Trim(),
                null,
                false),
            null);
    }

    private static SidebarTerminalResolveResult SuccessPowerShell(
        SidebarTerminalProfileKind effectiveKind,
        string displayName,
        string executablePath)
        => new(
            true,
            new SidebarTerminalLaunchSpec(
                effectiveKind,
                SidebarTerminalShellFamily.PowerShell,
                displayName,
                executablePath,
                BuildPowerShellArguments(),
                null,
                true),
            null);

    private static SidebarTerminalResolveResult Failure(string message) => new(false, null, message);

    private static string? FindSystemExecutable(string systemDirectory, string relativePath, Func<string, bool> exists)
    {
        if (string.IsNullOrWhiteSpace(systemDirectory))
            return null;
        var candidate = Path.Combine(systemDirectory, relativePath);
        return exists(candidate) ? candidate : null;
    }

    private static string? FindPowerShell7(Func<string, bool> exists, Func<string, string?> getEnv)
    {
        var fromPath = FindOnPath("pwsh.exe", exists, getEnv);
        if (fromPath is not null)
            return fromPath;

        var programFiles = getEnv("ProgramFiles");
        var localAppData = getEnv("LOCALAPPDATA");
        var userProfile = getEnv("USERPROFILE");

        foreach (var candidate in new[]
        {
            CombineIfSet(programFiles, @"PowerShell\7\pwsh.exe"),
            CombineIfSet(programFiles, @"PowerShell\7-preview\pwsh.exe"),
            CombineIfSet(localAppData, @"Microsoft\powershell\pwsh.exe"),
            CombineIfSet(userProfile, @".dotnet\tools\pwsh.exe")
        })
        {
            if (candidate is not null && exists(candidate))
                return candidate;
        }

        return null;
    }

    private static string? FindGitBash(Func<string, bool> exists, Func<string, string?> getEnv)
    {
        var programFiles = getEnv("ProgramFiles");
        var programFilesX86 = getEnv("ProgramFiles(x86)");
        var localAppData = getEnv("LOCALAPPDATA");

        foreach (var candidate in new[]
        {
            CombineIfSet(programFiles, @"Git\bin\bash.exe"),
            CombineIfSet(programFiles, @"Git\usr\bin\bash.exe"),
            CombineIfSet(programFilesX86, @"Git\bin\bash.exe"),
            CombineIfSet(localAppData, @"Programs\Git\bin\bash.exe")
        })
        {
            if (candidate is not null && exists(candidate))
                return candidate;
        }

        var gitExe = FindOnPath("git.exe", exists, getEnv);
        if (gitExe is not null)
        {
            var gitDir = Path.GetDirectoryName(gitExe);
            if (!string.IsNullOrEmpty(gitDir))
            {
                foreach (var relative in new[] { @"..\bin\bash.exe", @"..\..\bin\bash.exe" })
                {
                    var candidate = Path.GetFullPath(Path.Combine(gitDir, relative));
                    if (exists(candidate))
                        return candidate;
                }
            }
        }

        return null;
    }

    private static string? FindOnPath(string fileName, Func<string, bool> exists, Func<string, string?> getEnv)
    {
        var pathEnv = getEnv("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            return null;

        foreach (var rawEntry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = rawEntry.Trim().Trim('"');
            if (entry.Length == 0 || !Path.IsPathFullyQualified(entry))
                continue;
            var candidate = Path.Combine(entry, fileName);
            if (exists(candidate))
                return candidate;
        }

        return null;
    }

    private static string? CombineIfSet(string? root, string relative)
        => string.IsNullOrWhiteSpace(root) ? null : Path.Combine(root, relative);

    private static string EscapePosixSingleQuoted(string value)
        => value.Replace("'", "'\"'\"'", StringComparison.Ordinal);

    private static string ConvertToWslPath(string directoryPath)
    {
        var normalized = directoryPath.Replace('\\', '/');
        if (normalized.Length >= 2 &&
            char.IsAsciiLetter(normalized[0]) &&
            normalized[1] == ':' &&
            (normalized.Length == 2 || normalized[2] == '/'))
        {
            var drive = char.ToLowerInvariant(normalized[0]);
            var rest = normalized.Length > 2 ? normalized[2..] : "/";
            return $"/mnt/{drive}{rest}";
        }

        return normalized;
    }
}
