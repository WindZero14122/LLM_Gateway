using LLMGateway.Core.Inspirations;

namespace LLMGateway.App;

public sealed record SidebarFileRootOption(string Id, string FolderPath, string DisplayName, bool IsPrimary)
{
    public override string ToString() => DisplayName;
}

public readonly record struct SidebarFilesRootChange(
    bool RootChanged,
    bool ShouldResetNavigation,
    SidebarFileRootOption? ActiveRoot);

public sealed class SidebarFilesRootState
{
    public string? ProjectId { get; private set; }
    public IReadOnlyList<SidebarFileRootOption> Roots { get; private set; } = [];
    public SidebarFileRootOption? SelectedRoot { get; private set; }

    public SidebarFilesRootChange ApplyProject(InspirationProject? project)
    {
        var previousProjectId = ProjectId;
        var previousSelected = SelectedRoot;

        if (project is null)
        {
            ProjectId = null;
            Roots = [];
            SelectedRoot = null;
            var hadPrevious = previousProjectId is not null || previousSelected is not null;
            return new SidebarFilesRootChange(hadPrevious, ShouldResetNavigation: true, ActiveRoot: null);
        }

        ProjectId = project.Id;
        var bound = ProjectCatalogEditorState.GetBoundFolders(project);
        Roots = BuildOptions(bound);

        if (Roots.Count == 0)
        {
            SelectedRoot = null;
            return new SidebarFilesRootChange(
                RootChanged: previousSelected is not null || !string.Equals(previousProjectId, project.Id, StringComparison.Ordinal),
                ShouldResetNavigation: true,
                ActiveRoot: null);
        }

        if (!string.Equals(previousProjectId, project.Id, StringComparison.Ordinal))
        {
            SelectedRoot = Roots[0];
            return new SidebarFilesRootChange(RootChanged: true, ShouldResetNavigation: true, ActiveRoot: SelectedRoot);
        }

        if (previousSelected is not null)
        {
            var previousKey = ProjectCatalogEditorState.NormalizeFolderKey(previousSelected.FolderPath);
            var samePathMatch = Roots.FirstOrDefault(option =>
                string.Equals(ProjectCatalogEditorState.NormalizeFolderKey(option.FolderPath), previousKey, StringComparison.Ordinal));
            if (samePathMatch is not null)
            {
                SelectedRoot = samePathMatch;
                return new SidebarFilesRootChange(RootChanged: false, ShouldResetNavigation: false, ActiveRoot: SelectedRoot);
            }

            if (!string.IsNullOrWhiteSpace(previousSelected.Id))
            {
                var sameIdReplaced = Roots.FirstOrDefault(option =>
                    string.Equals(option.Id, previousSelected.Id, StringComparison.Ordinal));
                if (sameIdReplaced is not null)
                {
                    SelectedRoot = sameIdReplaced;
                    return new SidebarFilesRootChange(RootChanged: true, ShouldResetNavigation: true, ActiveRoot: SelectedRoot);
                }
            }
        }

        SelectedRoot = Roots[0];
        var changed = previousSelected is null ||
            !string.Equals(
                ProjectCatalogEditorState.NormalizeFolderKey(previousSelected.FolderPath),
                ProjectCatalogEditorState.NormalizeFolderKey(SelectedRoot.FolderPath),
                StringComparison.Ordinal);
        return new SidebarFilesRootChange(RootChanged: changed, ShouldResetNavigation: changed, ActiveRoot: SelectedRoot);
    }

    public SidebarFilesRootChange SelectRoot(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || Roots.Count == 0)
            return new SidebarFilesRootChange(RootChanged: false, ShouldResetNavigation: false, ActiveRoot: SelectedRoot);

        var targetKey = ProjectCatalogEditorState.NormalizeFolderKey(folderPath);
        var match = Roots.FirstOrDefault(option =>
            string.Equals(ProjectCatalogEditorState.NormalizeFolderKey(option.FolderPath), targetKey, StringComparison.Ordinal));
        if (match is null)
            return new SidebarFilesRootChange(RootChanged: false, ShouldResetNavigation: false, ActiveRoot: SelectedRoot);

        var currentKey = SelectedRoot is null
            ? null
            : ProjectCatalogEditorState.NormalizeFolderKey(SelectedRoot.FolderPath);
        var changed = !string.Equals(currentKey, targetKey, StringComparison.Ordinal);
        SelectedRoot = match;
        return new SidebarFilesRootChange(RootChanged: changed, ShouldResetNavigation: changed, ActiveRoot: SelectedRoot);
    }

    private static IReadOnlyList<SidebarFileRootOption> BuildOptions(IReadOnlyList<InspirationProjectFolder> bound)
    {
        if (bound.Count == 0)
            return [];

        var leafNames = bound.Select(folder => GetLeafName(folder.FolderPath)).ToArray();
        var duplicateLeaves = leafNames
            .GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var options = new List<SidebarFileRootOption>(bound.Count);
        for (var i = 0; i < bound.Count; i++)
        {
            var folder = bound[i];
            var isPrimary = i == 0;
            var leaf = leafNames[i];
            var displayBase = duplicateLeaves.Contains(leaf)
                ? DisambiguateName(folder.FolderPath, leaf)
                : leaf;
            var displayName = isPrimary && bound.Count > 1
                ? displayBase + "\uFF08\u4E3B\uFF09"
                : displayBase;
            options.Add(new SidebarFileRootOption(folder.Id, folder.FolderPath, displayName, isPrimary));
        }

        return options;
    }

    private static string GetLeafName(string path)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path.Trim());
        var leaf = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(leaf) ? path : leaf;
    }

    private static string DisambiguateName(string path, string leaf)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path.Trim());
        var parent = Path.GetDirectoryName(trimmed);
        var parentName = string.IsNullOrWhiteSpace(parent) ? null : Path.GetFileName(Path.TrimEndingDirectorySeparator(parent));
        return string.IsNullOrWhiteSpace(parentName) ? path : $"{leaf} ({parentName})";
    }
}
