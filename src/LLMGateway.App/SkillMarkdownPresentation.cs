using System.Text;
using LLMGateway.Core;

namespace LLMGateway.App;

public sealed record SkillMarkdownPresentation(
    string? Name,
    string? Description,
    string? Version,
    string Body)
{
    public static SkillMarkdownPresentation Parse(string directoryName, string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var source = markdown.Length > 0 && markdown[0] == '\uFEFF' ? markdown[1..] : markdown;
        var parsed = SkillManifestParser.Parse(directoryName, source);
        if (!parsed.IsValid)
            return new SkillMarkdownPresentation(null, null, null, source);

        var firstLineEnd = source.IndexOf('\n');
        if (firstLineEnd < 0 || !string.Equals(source[..firstLineEnd].TrimEnd('\r'), "---", StringComparison.Ordinal))
            return new SkillMarkdownPresentation(parsed.Name, parsed.Description, null, source);

        var frontMatter = new StringBuilder();
        var lineStart = firstLineEnd + 1;
        var bodyStart = -1;
        while (lineStart <= source.Length)
        {
            var lineEnd = source.IndexOf('\n', lineStart);
            var contentEnd = lineEnd < 0 ? source.Length : lineEnd;
            var line = source[lineStart..contentEnd].TrimEnd('\r');
            if (string.Equals(line, "---", StringComparison.Ordinal))
            {
                bodyStart = lineEnd < 0 ? source.Length : lineEnd + 1;
                break;
            }

            frontMatter.AppendLine(line);
            if (lineEnd < 0) break;
            lineStart = lineEnd + 1;
        }

        if (bodyStart < 0)
            return new SkillMarkdownPresentation(parsed.Name, parsed.Description, null, source);

        var version = SkillManifestParser.ReadOptionalDisplayValue(frontMatter.ToString(), "version");
        return new SkillMarkdownPresentation(parsed.Name, parsed.Description, version, source[bodyStart..]);
    }
}
