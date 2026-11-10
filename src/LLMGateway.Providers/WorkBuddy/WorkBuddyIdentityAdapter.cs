using System.Text.RegularExpressions;

namespace LLMGateway.Providers.WorkBuddy;

public static class WorkBuddyIdentityAdapter
{
    private static Regex Rule(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly (string Id, Regex Pattern, string Replacement)[] Rules =
    [
        ("codex_cli_identity", Rule(@"^You are a coding agent running in the Codex CLI, a terminal-based coding assistant\. Codex CLI is an open source project led by OpenAI\."), "You are a coding assistant running in a terminal."),
        ("codex_identity", Rule(@"^You are Codex, an agent based on [^\r\n]+?\.(?=\s|$)"), "You are an AI assistant."),
        ("claude_code_identity", Rule(@"^You are Claude Code, Anthropic's official CLI for Claude\."), "You are an AI assistant."),
        ("dsh_identity", Rule(@"^You are an AI agent powered by DeepSeek Harness\."), "You are an AI assistant."),
        ("dsh_model_identity", Rule(@"^You are a coding agent powered by the ([^\r\n]*?) model\."), "You are an AI assistant powered by the $1 model."),
        ("dsh_gui_identity", Rule(@"^You are interacting with the user through the DeepSeek Harness Web GUI"), "You are interacting with the user through the host application's Web GUI")
    ];

    public static string Adapt(string text, IDictionary<string, int> hits)
    {
        var lines = text.Split('\n');
        string? fence = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("```") || trimmed.StartsWith("~~~"))
            {
                var marker = trimmed[..3];
                if (fence is null) fence = marker;
                else if (fence == marker) fence = null;
                continue;
            }
            if (fence is not null || trimmed.StartsWith('>')) continue;
            foreach (var rule in Rules)
            {
                try
                {
                    var match = rule.Pattern.Match(trimmed);
                    // Inline code later in a prose paragraph must not hide its identity prefix.
                    // Preserve declarations whose matched identity itself contains inline code.
                    if (!match.Success || match.Value.Contains('`')) continue;
                    lines[i] = line[..(line.Length - trimmed.Length)] + rule.Pattern.Replace(trimmed, rule.Replacement, 1);
                    hits[rule.Id] = (hits.TryGetValue(rule.Id, out var count) ? count : 0) + 1;
                    break;
                }
                catch (RegexMatchTimeoutException) { break; }
            }
        }
        return string.Join('\n', lines);
    }
}
