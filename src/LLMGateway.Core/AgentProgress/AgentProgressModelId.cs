using System.Text.RegularExpressions;

namespace LLMGateway.Core.AgentProgress;

public static partial class AgentProgressModelId
{
    public static string? Normalize(string? value) =>
        value is { Length: > 0 and <= 64 } && Syntax().IsMatch(value) &&
        !value.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) ? value.ToLowerInvariant() : null;

    public static bool CanShowUnverified(string canonicalId) => GptVersionSyntax().IsMatch(canonicalId);

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9]*(?:[._-][A-Za-z0-9]+)*\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Syntax();

    // A narrow versioned GPT dispatch ID is useful offline. No other unverified caller text is shown.
    [GeneratedRegex(@"\Agpt-[0-9]{1,2}(?:\.[0-9]{1,2}){1,2}(?:-[a-z][a-z0-9]{1,11})?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex GptVersionSyntax();
}
