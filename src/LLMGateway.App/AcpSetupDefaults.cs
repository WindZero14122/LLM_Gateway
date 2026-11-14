using System.Diagnostics;
using LLMGateway.Core;

namespace LLMGateway.App;

public static class AcpSetupDefaults
{
    public const string CachedAuthenticationMethod = "cached";
    public const string GeminiApiKeyAuthenticationMethod = "gemini-api-key";
    public const string AgentPlatformAuthenticationMethod = "agent-platform";

    public static IReadOnlyList<string> CandidateExecutableNames { get; } = OperatingSystem.IsWindows()
        ? ["agy.exe"]
        : ["agy"];

    public static IReadOnlyList<AcpAuthenticationChoice> AuthenticationChoices { get; } =
    [
        new(CachedAuthenticationMethod, "使用已登录的 CLI 账号（推荐）"),
        new(GeminiApiKeyAuthenticationMethod, "Gemini API Key"),
        new(AgentPlatformAuthenticationMethod, "Google Agent Platform")
    ];

    public static int IndexOf(AcpAuthenticationChoice choice)
        => IndexOf(choice, AuthenticationChoices);

    public static int IndexOf(AcpAuthenticationChoice choice, IReadOnlyList<AcpAuthenticationChoice> choices)
    {
        ArgumentNullException.ThrowIfNull(choice);
        ArgumentNullException.ThrowIfNull(choices);
        for (var index = 0; index < choices.Count; index++)
        {
            if (choices[index] == choice)
            {
                return index;
            }
        }

        return 0;
    }

    public static AcpAuthenticationChoice ResolveAuthenticationChoice(string? authenticationMethod)
    {
        if (string.IsNullOrWhiteSpace(authenticationMethod))
        {
            return AuthenticationChoices[0];
        }

        var normalized = authenticationMethod.Trim();
        return AuthenticationChoices.FirstOrDefault(choice => string.Equals(choice.Value, normalized, StringComparison.Ordinal))
            ?? new AcpAuthenticationChoice(normalized, normalized);
    }

    public static string? FindPreferredExecutable(string? savedPath = null, IEnumerable<string>? searchDirectories = null)
        => FindPreferredExecutable(savedPath, searchDirectories, includeMachineSearchLocations: true);

    internal static string? FindPreferredExecutable(
        string? savedPath,
        IEnumerable<string>? searchDirectories,
        bool includeMachineSearchLocations)
    {
        if (IsExistingFile(savedPath))
        {
            return Path.GetFullPath(savedPath!);
        }

        foreach (var directory in BuildSearchDirectories(searchDirectories, includeMachineSearchLocations))
        {
            foreach (var executableName in CandidateExecutableNames)
            {
                var candidate = Path.Combine(directory, executableName);
                if (IsExistingFile(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        return null;
    }

    public static AcpAgentOptions CreateDefaultOptions(string? savedPath = null, AcpAgentOptions? template = null)
    {
        var options = template ?? new AcpAgentOptions
        {
            ExecutablePath = savedPath ?? string.Empty
        };
        return options with
        {
            ExecutablePath = FindPreferredExecutable(savedPath ?? options.ExecutablePath) ?? string.Empty
        };
    }

    public static AcpAgentOptions CreateOptionsForProvider(string? providerId, AcpAgentOptions? saved = null)
    {
        var isAntigravity = string.Equals(providerId, BuiltInProviderCatalog.AntigravityAcpProviderId, StringComparison.OrdinalIgnoreCase);
        return isAntigravity
            ? (saved is null ? CreateDefaultAntigravityOptions() : CreateExistingAntigravityOptions(saved))
            : CreateDefaultOptions(saved?.ExecutablePath, saved);
    }

    public static string DefaultAuthenticationMethod => CachedAuthenticationMethod;

    public static AcpAgentOptions CreateDefaultAntigravityOptions(AcpAgentOptions? template = null)
        => CreateDefaultOptions(template: template ?? new AcpAgentOptions()) with
        {
            AuthenticationMethod = CachedAuthenticationMethod,
            UseIsolatedProfile = false
        };

    public static AcpAgentOptions CreateExistingAntigravityOptions(AcpAgentOptions saved) =>
        saved with
        {
            ExecutablePath = FindPreferredExecutable(saved.ExecutablePath) ?? saved.ExecutablePath,
            UseIsolatedProfile = false
        };

    private static IEnumerable<string> BuildSearchDirectories(IEnumerable<string>? searchDirectories, bool includeMachineSearchLocations)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (searchDirectories is not null)
        {
            foreach (var directory in searchDirectories)
            {
                AddIfValid(directory, seen);
            }
        }

        if (includeMachineSearchLocations)
        {
            var path = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(path))
            {
                foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    AddIfValid(directory, seen);
                }
            }

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                AddIfValid(Path.Combine(localAppData, "agy", "bin"), seen);
                AddIfValid(Path.Combine(localAppData, "Programs", "agy", "bin"), seen);
                AddIfValid(Path.Combine(localAppData, "Google", "antigravity", "bin"), seen);
            }

            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(programFiles))
            {
                AddIfValid(Path.Combine(programFiles, "Antigravity"), seen);
            }
        }

        return seen;
    }

    private static void AddIfValid(string? directory, ISet<string> seen)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        try
        {
            var fullPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(directory.Trim().Trim('"')));
            if (Directory.Exists(fullPath))
            {
                seen.Add(fullPath);
            }
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            Debug.WriteLine(exception.Message);
        }
    }

    private static bool IsExistingFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            return Path.IsPathFullyQualified(path) && File.Exists(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}

public sealed record AcpAuthenticationChoice(string Value, string DisplayName)
{
    public override string ToString() => DisplayName;
}
