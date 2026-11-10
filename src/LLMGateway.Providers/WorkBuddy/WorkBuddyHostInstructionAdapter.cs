namespace LLMGateway.Providers.WorkBuddy;

/// <summary>Equivalent wording for a known DSH-generated system instruction.</summary>
public static class WorkBuddyHostInstructionAdapter
{
    private const string DshIdentity = "You are an AI agent powered by DeepSeek Harness.";
    private const string DshPathReference = "Tokens prefixed with @ are paths the user explicitly referenced. Relative paths resolve from the workspace root; absolute paths identify files or directories on the host. A trailing slash marks a directory: list it when its contents matter. Anything else is a file: use the read tool when its contents are needed, and do not claim to have inspected it before reading. @\"...\" quotes a path containing spaces.";
    private const string PortablePathReference = "A user can explicitly reference a file or directory by putting @ before its path. Resolve relative references against the workspace root and use absolute references as host paths. A final slash denotes a directory; list its entries when they are relevant. Otherwise treat the reference as a file and read it when its contents are needed. Only claim to have inspected a file after reading it. For a path with spaces, the reference syntax is @\"...\".";

    public static string AdaptDshSystem(string text, IDictionary<string, int> hits)
    {
        var lines = text.Split('\n');
        if (!string.Equals(lines[0].TrimEnd('\r'), DshIdentity, StringComparison.Ordinal)) return text;
        string? fence = null;
        for (var i = 1; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("```") || trimmed.StartsWith("~~~"))
            {
                var marker = trimmed[..3];
                if (fence is null) fence = marker;
                else if (fence == marker) fence = null;
                continue;
            }
            if (fence is not null || !string.Equals(lines[i].TrimEnd('\r'), DshPathReference, StringComparison.Ordinal)) continue;
            lines[i] = PortablePathReference + (lines[i].EndsWith('\r') ? "\r" : "");
            hits["dsh_path_reference"] = (hits.TryGetValue("dsh_path_reference", out var count) ? count : 0) + 1;
        }
        return string.Join('\n', lines);
    }
}
