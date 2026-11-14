namespace LLMGateway.Core;

/// <summary>Machine-local ACP launch configuration. Never part of portable provider data.</summary>
public sealed record AcpAgentOptions
{
    public const string OfficialGeminiProfileDirectoryName = ".gemini";
    public string ExecutablePath { get; init; } = string.Empty;
    public string[] Arguments { get; init; } = ["acp"];
    public int MaxConcurrency { get; init; } = 2;
    public int StartupTimeoutSeconds { get; init; } = 30;
    public int RequestTimeoutSeconds { get; init; } = 180;
    public string AuthenticationMethod { get; init; } = "gemini-api-key";
    public bool UseIsolatedProfile { get; init; } = true;
    public static CapabilityProfile ConstrainCapabilities(CapabilityProfile configured)
        => new(Enum.GetValues<Capability>().Distinct().ToDictionary(c => c,
            c => c is Capability.TextGeneration or Capability.Streaming ? configured.GetState(c) : CapabilityState.Unsupported));
    public void Validate()
    {
        if (!Path.IsPathFullyQualified(ExecutablePath) || !File.Exists(ExecutablePath))
            throw new ArgumentException("未找到 ACP CLI，请安装官方 CLI，或在高级设置中浏览选择可执行文件。");
        if (Arguments is null || Arguments.Length > 32 || Arguments.Any(a => a is null || a.Length > 4096))
            throw new ArgumentException("Invalid ACP argument array.");
        // The runtime owns profile, working directory and permission flags.
        if (Arguments.Any(a => a.StartsWith("--", StringComparison.Ordinal)))
            throw new ArgumentException("ACP launch flags are managed by the gateway.");
        if (MaxConcurrency is < 1 or > 8 || StartupTimeoutSeconds is < 1 or > 120 || RequestTimeoutSeconds is < 1 or > 1800)
            throw new ArgumentException("Invalid ACP concurrency or timeout.");
        if (AuthenticationMethod is not ("cached" or "gemini-api-key" or "agent-platform"))
            throw new ArgumentException("Use cached CLI authentication, a Gemini API key, or agent-platform authentication.");
    }

    public static string ResolveProfileDirectory(string configurationDirectory, AcpAgentOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configurationDirectory);
        ArgumentNullException.ThrowIfNull(options);
        if (options.UseIsolatedProfile)
        {
            return Path.Combine(configurationDirectory, "profile");
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            throw new InvalidOperationException("The user profile directory is unavailable.");
        }

        return Path.Combine(home, OfficialGeminiProfileDirectoryName);
    }
}
