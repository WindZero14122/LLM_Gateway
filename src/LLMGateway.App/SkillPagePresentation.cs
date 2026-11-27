using System.Text.RegularExpressions;
using LLMGateway.Core;

namespace LLMGateway.App;

public enum SkillFilterKind
{
    All = 0,
    Enabled = 1,
    Disabled = 2,
    Attention = 3
}

public enum SkillStatusKind
{
    Enabled = 0,
    Disabled = 1,
    Unconfigured = 2,
    Warning = 3,
    Error = 4
}

public sealed record SkillFilterCounts(int All, int Enabled, int Disabled, int Attention);

public sealed record SkillResourceRow(
    string RelativePath,
    string DisplayName,
    bool IsDirectory,
    bool IsSelectable,
    bool IsManifest,
    int Depth,
    string Glyph,
    string SizeText,
    SkillFileEntry Entry);

/// <summary>
/// Platform-neutral presentation rules for the redesigned two-level SkillsPage.
/// </summary>
public static partial class SkillPagePresentation
{
    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidSlugPattern();

    public static bool IsValidSkillSlug(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var trimmed = name.Trim();
        return trimmed.Length <= 64 && ValidSlugPattern().IsMatch(trimmed);
    }

    public static string? FormatVersionBadge(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        var trimmed = version.Trim();
        return trimmed.StartsWith('v') || trimmed.StartsWith('V') ? trimmed : "v" + trimmed;
    }

    public static SkillStatusKind ClassifyStatus(SkillListItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!item.IsValid) return SkillStatusKind.Error;
        if (!item.DirectoryNameMatches ||
            item.CodexStatus is CodexSkillEnablementStatus.Conflict or CodexSkillEnablementStatus.InvalidConfiguration)
            return SkillStatusKind.Warning;
        return item.CodexStatus switch
        {
            CodexSkillEnablementStatus.Enabled => SkillStatusKind.Enabled,
            CodexSkillEnablementStatus.Disabled => SkillStatusKind.Disabled,
            _ => SkillStatusKind.Unconfigured
        };
    }

    public static string ResolveStatusGlyph(SkillStatusKind kind) => kind switch
    {
        SkillStatusKind.Enabled => "\uE73E",
        SkillStatusKind.Disabled => "\uE711",
        SkillStatusKind.Warning => "\uE7BA",
        SkillStatusKind.Error => "\uEA39",
        _ => "\uE946"
    };

    public static SkillFilterCounts CountFilters(IEnumerable<SkillListItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var all = 0;
        var enabled = 0;
        var disabled = 0;
        var attention = 0;
        foreach (var item in items)
        {
            all++;
            if (MatchesFilter(item, SkillFilterKind.Enabled)) enabled++;
            if (MatchesFilter(item, SkillFilterKind.Disabled)) disabled++;
            if (MatchesFilter(item, SkillFilterKind.Attention)) attention++;
        }
        return new SkillFilterCounts(all, enabled, disabled, attention);
    }

    public static bool MatchesFilter(SkillListItem item, SkillFilterKind filter) => filter switch
    {
        SkillFilterKind.Enabled => item.CodexEnabled == true &&
            item.CodexStatus is CodexSkillEnablementStatus.Enabled or CodexSkillEnablementStatus.Unconfigured,
        SkillFilterKind.Disabled => item.CodexStatus == CodexSkillEnablementStatus.Disabled,
        SkillFilterKind.Attention => !item.IsValid ||
            item.CodexStatus is CodexSkillEnablementStatus.Conflict or CodexSkillEnablementStatus.InvalidConfiguration ||
            !item.DirectoryNameMatches,
        _ => true
    };

    public static IReadOnlyList<SkillListItem> FilterSkills(
        IEnumerable<SkillListItem> items,
        SkillFilterKind filter,
        string? query)
    {
        ArgumentNullException.ThrowIfNull(items);
        var trimmed = query?.Trim();
        var hasQuery = !string.IsNullOrEmpty(trimmed);
        return items.Where(item =>
        {
            if (!MatchesFilter(item, filter)) return false;
            if (!hasQuery) return true;
            return item.Title.Contains(trimmed!, StringComparison.CurrentCultureIgnoreCase) ||
                   (item.Name?.Contains(trimmed!, StringComparison.CurrentCultureIgnoreCase) ?? false) ||
                   item.DirectoryName.Contains(trimmed!, StringComparison.CurrentCultureIgnoreCase) ||
                   (item.Description?.Contains(trimmed!, StringComparison.CurrentCultureIgnoreCase) ?? false) ||
                   (item.Error?.Contains(trimmed!, StringComparison.CurrentCultureIgnoreCase) ?? false);
        }).ToArray();
    }

    public static int CalculateGridColumns(double availableWidth)
    {
        if (availableWidth < 580) return 1;
        if (availableWidth < 920) return 2;
        if (availableWidth < 1360) return 3;
        return 4;
    }

    public static double CalculateGridSlotWidth(double availableWidth, double scrollbarAllowance = 18)
    {
        if (availableWidth <= 0) return 320;
        var columns = CalculateGridColumns(availableWidth);
        var usable = Math.Max(220, availableWidth - scrollbarAllowance);
        return Math.Max(220, Math.Floor(usable / columns));
    }

    public static double CalculateGridCardWidth(double availableWidth, double spacing = 12) =>
        Math.Max(200, CalculateGridSlotWidth(availableWidth) - spacing);

    public static IReadOnlyList<SkillResourceRow> BuildResourceRows(IReadOnlyList<SkillFileEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0) return Array.Empty<SkillResourceRow>();

        var rootNode = new ResourceFolderNode(string.Empty, string.Empty);
        foreach (var entry in entries)
        {
            var normalized = entry.RelativePath.Replace('/', '\\').Trim('\\');
            if (string.IsNullOrEmpty(normalized)) continue;
            var segments = normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) continue;

            var cursor = rootNode;
            var limit = entry.IsDirectory ? segments.Length : segments.Length - 1;
            for (var index = 0; index < limit; index++)
            {
                var segment = segments[index];
                if (!cursor.Subfolders.TryGetValue(segment, out var child))
                {
                    var folderPath = string.IsNullOrEmpty(cursor.RelativePath)
                        ? segment
                        : cursor.RelativePath + "\\" + segment;
                    child = new ResourceFolderNode(folderPath, segment);
                    cursor.Subfolders[segment] = child;
                }
                cursor = child;
            }

            if (entry.IsDirectory)
            {
                cursor.ExplicitEntry ??= entry;
            }
            else
            {
                cursor.Files.Add(entry);
            }
        }

        var rows = new List<SkillResourceRow>(entries.Count);
        AppendFolderContents(rootNode, depth: 0, rows);
        return rows;
    }

    private static void AppendFolderContents(ResourceFolderNode folder, int depth, List<SkillResourceRow> rows)
    {
        var sortedFiles = folder.Files
            .OrderByDescending(entry => depth == 0 && string.Equals(entry.RelativePath, "SKILL.md", StringComparison.OrdinalIgnoreCase))
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var file in sortedFiles)
        {
            var isManifest = depth == 0 && string.Equals(file.RelativePath, "SKILL.md", StringComparison.OrdinalIgnoreCase);
            var category = ProjectFileVisuals.ClassifyByName(file.Name);
            var glyph = ProjectFileVisuals.ResolveGlyph(category);
            var sizeText = file.Length is long len ? ProjectFileVisuals.FormatFileSize(len) : string.Empty;
            rows.Add(new SkillResourceRow(
                file.RelativePath,
                file.Name,
                IsDirectory: false,
                IsSelectable: true,
                IsManifest: isManifest,
                Depth: depth,
                Glyph: glyph,
                SizeText: sizeText,
                Entry: file));
        }

        foreach (var subfolder in folder.Subfolders.Values.OrderBy(node => node.Name, StringComparer.OrdinalIgnoreCase))
        {
            var entry = subfolder.ExplicitEntry ?? new SkillFileEntry(subfolder.RelativePath, subfolder.Name, true, null);
            rows.Add(new SkillResourceRow(
                subfolder.RelativePath,
                subfolder.Name,
                IsDirectory: true,
                IsSelectable: false,
                IsManifest: false,
                Depth: depth,
                Glyph: ProjectFileVisuals.DirectoryGlyph,
                SizeText: string.Empty,
                Entry: entry));
            AppendFolderContents(subfolder, depth + 1, rows);
        }
    }

    private sealed class ResourceFolderNode(string relativePath, string name)
    {
        public string RelativePath { get; } = relativePath;
        public string Name { get; } = name;
        public SkillFileEntry? ExplicitEntry { get; set; }
        public Dictionary<string, ResourceFolderNode> Subfolders { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<SkillFileEntry> Files { get; } = new();
    }
}
