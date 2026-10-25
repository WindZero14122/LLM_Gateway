using System.Text.RegularExpressions;

namespace LLMGateway.Core;

/// <summary>Local configuration evidence only; account rollout and managed/runtime requirements remain unknown.</summary>
public sealed record CodexApprovalConfigurationDiagnostic(
    string? ApprovalPolicy,
    string? Reviewer,
    string? SandboxMode,
    bool GuardianExplicitlyDisabled,
    bool HasProfileOverrides,
    bool InspectionSucceeded)
{
    public bool AutomaticReviewSelected => Reviewer is "auto_review" or "guardian_subagent";
}

public static class CodexApprovalConfigurationInspector
{
    private static readonly Regex Setting = new(
        "^\\s*(?<key>[A-Za-z_][A-Za-z0-9_.]*|\"[^\"]+\"|'[^']+')\\s*=",
        RegexOptions.CultureInvariant);

    public static CodexApprovalConfigurationDiagnostic Inspect(string? configText)
    {
        try
        {
            var lines = CodexTomlUtility.Split(configText ?? string.Empty, out _, out _);
            string? policy = null, reviewer = null, sandbox = null;
            var guardianDisabled = false;
            var profiles = false;
            var table = string.Empty;
            var multiline = MultilineString.None;
            var depth = 0;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in lines)
            {
                if (multiline == MultilineString.None && depth == 0)
                {
                    var trimmed = line.Trim();
                    if (trimmed.StartsWith('['))
                    {
                        var close = trimmed.IndexOf(']');
                        if (close < 0) throw new InvalidOperationException("Invalid TOML table.");
                        table = trimmed[1..close].Trim();
                    }
                    else if (Setting.Match(line) is { Success: true } match)
                    {
                        var key = CodexTomlUtility.NormalizeKey(match.Groups["key"].Value);
                        var root = table.Length == 0;
                        var guardian = root && key == "features.guardian_approval" ||
                            table is "features" or "\"features\"" or "'features'" && key == "guardian_approval";
                        var relevant = root && key is "approval_policy" or "approvals_reviewer" or "sandbox_mode" || guardian;
                        if (relevant && !seen.Add(guardian ? "guardian_approval" : key))
                            throw new InvalidOperationException("Ambiguous approval settings.");
                        if (root)
                        {
                            var value = CodexTomlUtility.ReadTomlStringValue(line, Setting, key);
                            if (key == "approval_policy") policy = value ?? "granular-or-custom";
                            else if (key == "approvals_reviewer") reviewer = value;
                            else if (key == "sandbox_mode") sandbox = value;
                        }
                        if (guardian)
                        {
                            var value = line[match.Length..].Split('#', 2)[0].Trim();
                            if (value is not ("true" or "false")) throw new InvalidOperationException("Invalid guardian flag.");
                            guardianDisabled = value == "false";
                        }
                        if (table.StartsWith("profiles.", StringComparison.Ordinal) &&
                            key is "approval_policy" or "approvals_reviewer" or "sandbox_mode" or "features.guardian_approval" or "guardian_approval")
                            profiles = true;
                    }
                }
                CodexTomlUtility.ScanTomlLine(line, ref multiline, ref depth);
            }
            CodexTomlUtility.EnsureClosedTomlDocument(multiline, depth);
            return new(policy, reviewer, sandbox, guardianDisabled, profiles, true);
        }
        catch (InvalidOperationException)
        {
            return new(null, null, null, false, false, false);
        }
    }
}
