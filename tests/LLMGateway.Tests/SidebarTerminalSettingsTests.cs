using System.Text;
using LLMGateway.App;
using LLMGateway.Core.Sync;

namespace LLMGateway.Tests;

public sealed class SidebarTerminalSettingsTests
{
    [Fact]
    public void Terminal_profile_setting_round_trips_and_stays_local_only()
    {
        Assert.False(SyncScopePolicy.IsAllowedSetting(SidebarTerminalSettings.SettingKey));

        var settings = new SidebarTerminalSettings
        {
            ProfileKind = SidebarTerminalProfileKind.Custom,
            CustomExecutablePath = @"D:\Tools\pwsh.exe",
            CustomArguments = "-NoProfile"
        };

        var parsed = SidebarTerminalSettings.FromJson(settings.ToJson());
        Assert.Equal(SidebarTerminalProfileKind.Custom, parsed.ProfileKind);
        Assert.Equal(@"D:\Tools\pwsh.exe", parsed.CustomExecutablePath);
        Assert.Equal("-NoProfile", parsed.CustomArguments);

        var broken = SidebarTerminalSettings.FromJson("{invalid");
        Assert.Equal(SidebarTerminalProfileKind.Auto, broken.ProfileKind);
        Assert.Equal(string.Empty, broken.CustomExecutablePath);

        var controlChars = SidebarTerminalSettings.FromJson(
            """{"profileKind":"custom","customExecutablePath":"C:\\bad\npath.exe","customArguments":"ok\u0000bad"}""");
        Assert.Equal(string.Empty, controlChars.CustomExecutablePath);
        Assert.Equal(string.Empty, controlChars.CustomArguments);
    }

    [Fact]
    public void Auto_profile_prefers_pwsh_then_windows_powershell_then_cmd()
    {
        const string sysDir = @"C:\Windows\System32";
        var pwsh = @"C:\Program Files\PowerShell\7\pwsh.exe";
        var winPs = Path.Combine(sysDir, "WindowsPowerShell", "v1.0", "powershell.exe");
        var cmd = Path.Combine(sysDir, "cmd.exe");

        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["ProgramFiles"] = @"C:\Program Files",
            ["PATH"] = string.Empty
        };

        var withPwsh = SidebarTerminalShellCatalog.ResolveLaunchSpec(
            new SidebarTerminalSettings { ProfileKind = SidebarTerminalProfileKind.Auto },
            path => path.Equals(pwsh, StringComparison.OrdinalIgnoreCase) ||
                    path.Equals(winPs, StringComparison.OrdinalIgnoreCase) ||
                    path.Equals(cmd, StringComparison.OrdinalIgnoreCase),
            key => env.GetValueOrDefault(key),
            sysDir);
        Assert.True(withPwsh.Succeeded);
        Assert.Equal(SidebarTerminalProfileKind.PowerShell7, withPwsh.Spec!.EffectiveKind);
        Assert.Equal(SidebarTerminalShellFamily.PowerShell, withPwsh.Spec.Family);
        Assert.True(withPwsh.Spec.SupportsPowerShellIntegration);
        Assert.Contains("-EncodedCommand", withPwsh.Spec.Arguments, StringComparison.Ordinal);

        var withoutPwsh = SidebarTerminalShellCatalog.ResolveLaunchSpec(
            new SidebarTerminalSettings { ProfileKind = SidebarTerminalProfileKind.Auto },
            path => path.Equals(winPs, StringComparison.OrdinalIgnoreCase) ||
                    path.Equals(cmd, StringComparison.OrdinalIgnoreCase),
            key => env.GetValueOrDefault(key),
            sysDir);
        Assert.True(withoutPwsh.Succeeded);
        Assert.Equal(SidebarTerminalProfileKind.WindowsPowerShell, withoutPwsh.Spec!.EffectiveKind);

        var cmdOnly = SidebarTerminalShellCatalog.ResolveLaunchSpec(
            new SidebarTerminalSettings { ProfileKind = SidebarTerminalProfileKind.Auto },
            path => path.Equals(cmd, StringComparison.OrdinalIgnoreCase),
            key => env.GetValueOrDefault(key),
            sysDir);
        Assert.True(cmdOnly.Succeeded);
        Assert.Equal(SidebarTerminalProfileKind.CommandPrompt, cmdOnly.Spec!.EffectiveKind);
        Assert.Equal(SidebarTerminalShellFamily.Cmd, cmdOnly.Spec.Family);
    }

    [Fact]
    public void PowerShell_bootstrap_configures_utf8_and_osc_shell_integration()
    {
        var args = SidebarTerminalShellCatalog.BuildPowerShellArguments();
        const string marker = "-EncodedCommand ";
        var encoded = args[(args.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..];
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(encoded));

        Assert.Contains("[Console]::OutputEncoding", script, StringComparison.Ordinal);
        Assert.Contains("Get-Content:Encoding", script, StringComparison.Ordinal);
        Assert.Contains("133;D;", script, StringComparison.Ordinal);
        Assert.Contains("9;9;", script, StringComparison.Ordinal);
        Assert.Contains("133;A", script, StringComparison.Ordinal);
        Assert.Contains("133;B", script, StringComparison.Ordinal);
        Assert.Contains("$__gwOk = $?", script, StringComparison.Ordinal);
        Assert.Contains("$__gwCode = $LASTEXITCODE", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Git_bash_is_derived_from_git_on_path_and_sets_chere_invoking()
    {
        var gitExe = @"D:\PortableGit\cmd\git.exe";
        var bashExe = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(gitExe)!, @"..\bin\bash.exe"));
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = @"D:\PortableGit\cmd"
        };

        var result = SidebarTerminalShellCatalog.ResolveLaunchSpec(
            new SidebarTerminalSettings { ProfileKind = SidebarTerminalProfileKind.GitBash },
            path => path.Equals(gitExe, StringComparison.OrdinalIgnoreCase) ||
                    path.Equals(bashExe, StringComparison.OrdinalIgnoreCase),
            key => env.GetValueOrDefault(key),
            @"C:\Windows\System32");

        Assert.True(result.Succeeded);
        Assert.Equal(bashExe, result.Spec!.ExecutablePath);
        Assert.Equal("--login -i", result.Spec.Arguments);
        Assert.Equal("1", result.Spec.ExtraEnvironment!["CHERE_INVOKING"]);
    }

    [Fact]
    public void Custom_profile_validates_path_and_enables_powershell_integration_for_pwsh_without_custom_args()
    {
        var missing = SidebarTerminalShellCatalog.ResolveLaunchSpec(
            new SidebarTerminalSettings
            {
                ProfileKind = SidebarTerminalProfileKind.Custom,
                CustomExecutablePath = @"D:\Missing\shell.exe"
            },
            _ => false,
            _ => null,
            @"C:\Windows\System32");
        Assert.False(missing.Succeeded);
        Assert.NotNull(missing.ErrorMessage);

        var relative = SidebarTerminalShellCatalog.ResolveLaunchSpec(
            new SidebarTerminalSettings
            {
                ProfileKind = SidebarTerminalProfileKind.Custom,
                CustomExecutablePath = @"tools\shell.exe"
            },
            _ => true,
            _ => null,
            @"C:\Windows\System32");
        Assert.False(relative.Succeeded);

        var customPwsh = SidebarTerminalShellCatalog.ResolveLaunchSpec(
            new SidebarTerminalSettings
            {
                ProfileKind = SidebarTerminalProfileKind.Custom,
                CustomExecutablePath = @"D:\Custom\pwsh.exe"
            },
            path => path.Equals(@"D:\Custom\pwsh.exe", StringComparison.OrdinalIgnoreCase),
            _ => null,
            @"C:\Windows\System32");
        Assert.True(customPwsh.Succeeded);
        Assert.Equal(SidebarTerminalShellFamily.PowerShell, customPwsh.Spec!.Family);
        Assert.True(customPwsh.Spec.SupportsPowerShellIntegration);

        var customArgs = SidebarTerminalShellCatalog.ResolveLaunchSpec(
            new SidebarTerminalSettings
            {
                ProfileKind = SidebarTerminalProfileKind.Custom,
                CustomExecutablePath = @"D:\Custom\pwsh.exe",
                CustomArguments = "-NoProfile"
            },
            path => path.Equals(@"D:\Custom\pwsh.exe", StringComparison.OrdinalIgnoreCase),
            _ => null,
            @"C:\Windows\System32");
        Assert.True(customArgs.Succeeded);
        Assert.Equal(SidebarTerminalShellFamily.Custom, customArgs.Spec!.Family);
        Assert.False(customArgs.Spec.SupportsPowerShellIntegration);
        Assert.Equal("-NoProfile", customArgs.Spec.Arguments);
    }

    [Fact]
    public void Format_change_directory_command_matches_each_shell_family()
    {
        Assert.Equal(
            "Set-Location -LiteralPath 'E:\\Proj''s\\App'",
            SidebarTerminalShellCatalog.FormatChangeDirectoryCommand(SidebarTerminalShellFamily.PowerShell, @"E:\Proj's\App"));
        Assert.Equal(
            "cd /d \"E:\\Project\\App\"",
            SidebarTerminalShellCatalog.FormatChangeDirectoryCommand(SidebarTerminalShellFamily.Cmd, @"E:\Project\App"));
        Assert.Equal(
            "cd 'E:/Proj'\"'\"'s/App'",
            SidebarTerminalShellCatalog.FormatChangeDirectoryCommand(SidebarTerminalShellFamily.PosixShell, @"E:\Proj's\App"));
        Assert.Equal(
            "cd '/mnt/e/Proj'\"'\"'s/App'",
            SidebarTerminalShellCatalog.FormatChangeDirectoryCommand(SidebarTerminalShellFamily.Wsl, @"E:\Proj's\App"));
        Assert.Null(
            SidebarTerminalShellCatalog.FormatChangeDirectoryCommand(SidebarTerminalShellFamily.Custom, @"E:\Project\App"));
    }
}
