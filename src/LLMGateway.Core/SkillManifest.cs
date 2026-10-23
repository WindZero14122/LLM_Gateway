using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace LLMGateway.Core;

public sealed record SkillManifest(
    string DirectoryName,
    string Name,
    string Description,
    string Markdown,
    string DirectoryPath,
    string ManifestPath,
    string ContentHash,
    bool DirectoryNameMatches,
    string? UiDisplayName = null,
    string? UiShortDescription = null);

public sealed record SkillManifestParseResult(
    bool IsValid,
    string? Name,
    string? Description,
    string? Error,
    bool DirectoryNameMatches);

/// <summary>Reads the Agent Skills YAML front matter without rewriting its source text.</summary>
public static partial class SkillManifestParser
{
    public const int MaximumManifestBytes = 256 * 1024;

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex SkillNamePattern();

    public static SkillManifestParseResult Parse(string directoryName, string markdown)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryName);
        ArgumentNullException.ThrowIfNull(markdown);
        if (Encoding.UTF8.GetByteCount(markdown) > MaximumManifestBytes)
            return Invalid("SKILL.md 超过 256 KiB，拒绝读取。");

        var normalized = markdown.Length > 0 && markdown[0] == '\uFEFF' ? markdown[1..] : markdown;
        using var reader = new StringReader(normalized);
        if (!string.Equals(reader.ReadLine()?.TrimEnd('\r'), "---", StringComparison.Ordinal))
            return Invalid("文件开头缺少 YAML front matter 分隔符 ---。");

        var frontMatter = new StringBuilder();
        string? line;
        var closed = false;
        while ((line = reader.ReadLine()) is not null)
        {
            line = line.TrimEnd('\r');
            if (string.Equals(line, "---", StringComparison.Ordinal))
            {
                closed = true;
                break;
            }
            frontMatter.AppendLine(line);
            if (frontMatter.Length > 64 * 1024)
                return Invalid("YAML front matter 超过 64 KiB。");
        }
        if (!closed) return Invalid("YAML front matter 缺少结束分隔符 ---。");

        try
        {
            var yaml = new YamlStream();
            yaml.Load(new StringReader(frontMatter.ToString()));
            if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode mapping)
                return Invalid("YAML front matter 必须是一个对象。");

            var name = ReadScalar(mapping, "name");
            var description = ReadScalar(mapping, "description");
            if (string.IsNullOrWhiteSpace(name)) return Invalid("缺少必填字段 name。");
            if (name.Length > 64 || !SkillNamePattern().IsMatch(name))
                return Invalid("name 必须是最多 64 个字符的小写字母、数字和连字符。");
            if (string.IsNullOrWhiteSpace(description)) return Invalid("缺少必填字段 description。");

            return new SkillManifestParseResult(true, name, description.Trim(), null,
                string.Equals(directoryName, name, StringComparison.Ordinal));
        }
        catch (Exception exception) when (exception is YamlDotNet.Core.YamlException or InvalidOperationException)
        {
            return Invalid("YAML front matter 无效：" + exception.Message);
        }
    }

    public static string? ReadOptionalDisplayValue(string yamlText, string key)
    {
        try
        {
            var yaml = new YamlStream();
            yaml.Load(new StringReader(yamlText));
            if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode mapping)
                return null;
            return ReadScalar(mapping, key);
        }
        catch (Exception exception) when (exception is YamlDotNet.Core.YamlException or InvalidOperationException)
        {
            return null;
        }
    }

    public static (string? DisplayName, string? ShortDescription) ReadUiMetadata(string yamlText)
    {
        try
        {
            var yaml = new YamlStream();
            yaml.Load(new StringReader(yamlText));
            if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode root)
                return (null, null);
            foreach (var item in root.Children)
            {
                if (item.Key is YamlScalarNode key && string.Equals(key.Value, "interface", StringComparison.Ordinal) &&
                    item.Value is YamlMappingNode metadata)
                    return (ReadScalar(metadata, "display_name"), ReadScalar(metadata, "short_description"));
            }
            return (null, null);
        }
        catch (Exception exception) when (exception is YamlDotNet.Core.YamlException or InvalidOperationException)
        {
            return (null, null);
        }
    }

    private static string? ReadScalar(YamlMappingNode mapping, string key)
    {
        foreach (var pair in mapping.Children)
        {
            if (pair.Key is YamlScalarNode keyNode && string.Equals(keyNode.Value, key, StringComparison.Ordinal) &&
                pair.Value is YamlScalarNode valueNode)
                return valueNode.Value;
        }
        return null;
    }

    private static SkillManifestParseResult Invalid(string message) =>
        new(false, null, null, message, false);
}
