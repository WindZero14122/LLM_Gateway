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

        var (frontMatter, body, _) = SkillManifestParser.ExtractFrontMatterAndBody(source);
        if (frontMatter is null)
            return new SkillMarkdownPresentation(parsed.Name, parsed.Description, null, source);

        var version = SkillManifestParser.ReadOptionalDisplayValue(frontMatter, "version");
        return new SkillMarkdownPresentation(parsed.Name, parsed.Description, version, body);
    }
}
