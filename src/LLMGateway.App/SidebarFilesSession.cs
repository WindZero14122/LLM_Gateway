namespace LLMGateway.App;

/// <summary>
/// Holds the file browser state for exactly one project at a time. Request
/// generations are tracked per directory and per preview so cancelling one
/// load never invalidates an unrelated one.
/// </summary>
public sealed class SidebarFilesSession
{
    public const int MaxCachedDirectories = 8;
    private const int MaxCachedEntriesPerDirectory = 2_000;
    private readonly Dictionary<string, DirectoryState> _directories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _displayedCounts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedDirectories = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _cacheOrder = new();
    private int _totalNodes;

    public string? RootPath { get; private set; }

    public string? SelectedRelativePath { get; private set; }

    public int ProjectGeneration { get; private set; }

    public int TotalNodes => _totalNodes;

    public void BeginProject(string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        RootPath = Path.GetFullPath(rootPath);
        ProjectGeneration++;
        _directories.Clear();
        _displayedCounts.Clear();
        _expandedDirectories.Clear();
        _cacheOrder.Clear();
        _totalNodes = 0;
        SelectedRelativePath = null;
    }

    public void Clear()
    {
        RootPath = null;
        ProjectGeneration++;
        _directories.Clear();
        _displayedCounts.Clear();
        _expandedDirectories.Clear();
        _cacheOrder.Clear();
        _totalNodes = 0;
        SelectedRelativePath = null;
    }

    public ProjectDirectorySnapshot? TryGetSnapshot(string relativeDirectory) =>
        _directories.TryGetValue(ProjectFileAccessPolicy.NormalizeRelativePath(relativeDirectory), out var state)
            ? state.Snapshot
            : null;

    public void StoreSnapshot(string relativeDirectory, ProjectDirectorySnapshot snapshot)
    {
        var key = ProjectFileAccessPolicy.NormalizeRelativePath(relativeDirectory);
        if (snapshot.Entries.Count > MaxCachedEntriesPerDirectory || snapshot.Warning is not null)
        {
            _directories.Remove(key);
            _cacheOrder.Remove(key);
            return;
        }
        if (!_directories.ContainsKey(key))
        {
            if (_directories.Count >= MaxCachedDirectories)
            {
                var oldest = _cacheOrder.Last;
                if (oldest is not null)
                {
                    _cacheOrder.RemoveLast();
                    _directories.Remove(oldest.Value);
                }
            }
            _directories[key] = new DirectoryState();
            _cacheOrder.AddFirst(key);
        }
        else
        {
            _cacheOrder.Remove(key);
            _cacheOrder.AddFirst(key);
        }

        _directories[key].Snapshot = snapshot;
    }

    public void RememberSelection(string? relativePath) =>
        SelectedRelativePath = string.IsNullOrWhiteSpace(relativePath)
            ? null
            : ProjectFileAccessPolicy.NormalizeRelativePath(relativePath);

    public void UpdateNodeCount(int delta)
    {
        _totalNodes = Math.Max(0, _totalNodes + delta);
    }

    public int GetDisplayedCount(string relativeDirectory) =>
        _displayedCounts.TryGetValue(ProjectFileAccessPolicy.NormalizeRelativePath(relativeDirectory), out var count)
            ? count
            : 0;

    public void SetDisplayedCount(string relativeDirectory, int count) =>
        _displayedCounts[ProjectFileAccessPolicy.NormalizeRelativePath(relativeDirectory)] = count;

    public IReadOnlyCollection<string> ExpandedDirectories => _expandedDirectories.ToArray();

    public void MarkExpanded(string relativeDirectory) =>
        _expandedDirectories.Add(ProjectFileAccessPolicy.NormalizeRelativePath(relativeDirectory));

    public void MarkCollapsed(string relativeDirectory) =>
        _expandedDirectories.Remove(ProjectFileAccessPolicy.NormalizeRelativePath(relativeDirectory));

    public void InvalidateDirectory(string relativeDirectory)
    {
        var key = ProjectFileAccessPolicy.NormalizeRelativePath(relativeDirectory);
        _directories.Remove(key);
        _cacheOrder.Remove(key);
    }

    public void InvalidateSubtree(string relativeDirectory)
    {
        var key = ProjectFileAccessPolicy.NormalizeRelativePath(relativeDirectory);
        var prefix = key.Length == 0 ? string.Empty : key + "/";
        foreach (var candidate in _directories.Keys.ToArray())
        {
            if (string.Equals(candidate, key, StringComparison.Ordinal) ||
                candidate.StartsWith(prefix, StringComparison.Ordinal))
            {
                _directories.Remove(candidate);
                _cacheOrder.Remove(candidate);
            }
        }
    }

    /// <summary>
    /// Clears displayed counts for a directory and every cached descendant and
    /// returns how many created nodes the caller should release.
    /// </summary>
    public int ReleaseSubtree(string relativeDirectory)
    {
        var key = ProjectFileAccessPolicy.NormalizeRelativePath(relativeDirectory);
        var prefix = key.Length == 0 ? string.Empty : key + "/";
        var released = 0;
        foreach (var candidate in _displayedCounts.Keys.ToArray())
        {
            if (!string.Equals(candidate, key, StringComparison.Ordinal) &&
                !candidate.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            released += _displayedCounts[candidate];
            _displayedCounts[candidate] = 0;
            _expandedDirectories.Remove(candidate);
        }
        return released;
    }

    /// <summary>Clears all displayed-node accounting before the tree is rebuilt.</summary>
    public void ResetDisplayState()
    {
        _displayedCounts.Clear();
        _totalNodes = 0;
    }

    private sealed class DirectoryState
    {
        public ProjectDirectorySnapshot? Snapshot { get; set; }
    }
}
