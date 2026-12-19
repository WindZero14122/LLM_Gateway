namespace LLMGateway.App;

/// <summary>Tracks picked IDs separately from the visible, filtered catalog.</summary>
internal sealed class ModelImportCatalog<T>(
    Func<T, string> modelId,
    Func<T, string> displayName,
    IEnumerable<string> previouslySelected)
{
    private readonly HashSet<string> _selected = new(previouslySelected, StringComparer.OrdinalIgnoreCase);
    private T[] _snapshot = [];

    internal int Count => _snapshot.Length;
    internal int AvailableSelectionCount => _snapshot.Count(item => IsSelected(modelId(item)));

    internal void ReplaceSnapshot(IEnumerable<T> models)
        => _snapshot = models.DistinctBy(modelId, StringComparer.OrdinalIgnoreCase).ToArray();

    internal IReadOnlyList<T> Filter(string query)
    {
        var term = query.Trim();
        return term.Length == 0 ? _snapshot : _snapshot.Where(model =>
            modelId(model).Contains(term, StringComparison.OrdinalIgnoreCase) ||
            displayName(model).Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    internal bool IsSelected(string id) => _selected.Contains(id);

    internal void SetSelected(string id, bool selected)
    {
        if (selected) _selected.Add(id);
        else _selected.Remove(id);
    }

    internal IReadOnlyCollection<string> CaptureSelection() => _selected.ToArray();

    internal IEnumerable<T> SelectedFromSnapshot() => _snapshot.Where(item => IsSelected(modelId(item)));
}
