namespace LLMGateway.Core;

public enum CodexConnectionMode
{
    Statistics,
    External
}

/// <summary>Old installs used the full gateway catalog. An explicitly corrupt mode must not expose it.</summary>
public static class CodexConnectionModeSettings
{
    public const string SettingKey = "Codex.ConnectionMode";

    public static CodexConnectionMode Parse(string? value) =>
        value is null || string.Equals(value.Trim(), "external", StringComparison.OrdinalIgnoreCase)
            ? CodexConnectionMode.External
            : CodexConnectionMode.Statistics;

    public static string Serialize(CodexConnectionMode mode) => mode switch
    {
        CodexConnectionMode.Statistics => "statistics",
        CodexConnectionMode.External => "external",
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
}
