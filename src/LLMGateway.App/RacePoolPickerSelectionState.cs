using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

/// <summary>
/// Per-operation selection state for the race-pool model picker. Survices dialog
/// rebuilds (for example, after a provider model import) so previously checked
/// models are not silently dropped.
/// </summary>
public sealed class RacePoolPickerSelectionState
{
    private readonly HashSet<string> _selectedIds;

    public RacePoolPickerSelectionState()
    {
        _selectedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyCollection<string> SelectedIds => _selectedIds;

    public bool IsSelected(string modelId) => _selectedIds.Contains(modelId);

    public void SetSelected(string modelId, bool selected)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        if (selected)
            _selectedIds.Add(modelId);
        else
            _selectedIds.Remove(modelId);
    }

    /// <summary>
    /// Drops selections that no longer exist or are no longer selectable and returns them
    /// so the caller can surface why they were removed.
    /// </summary>
    public IReadOnlyList<string> Reconcile(IEnumerable<RacePoolPickerCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var valid = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            if (candidate.CanSelect)
                valid.Add(candidate.Model.Id);
        }

        List<string>? removed = null;
        foreach (var id in _selectedIds.ToArray())
        {
            if (valid.Contains(id))
                continue;
            (removed ??= []).Add(id);
            _selectedIds.Remove(id);
        }

        return removed is null ? Array.Empty<string>() : removed;
    }

    public IReadOnlyList<StoredProviderModel> ResolveSelectedModels(IEnumerable<RacePoolPickerCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var selectedSnapshot = _selectedIds.ToArray();
        var lookup = candidates
            .Where(candidate => candidate.CanSelect && selectedSnapshot.Contains(candidate.Model.Id))
            .ToDictionary(static candidate => candidate.Model.Id, static candidate => candidate.Model, StringComparer.OrdinalIgnoreCase);
        return selectedSnapshot
            .Where(lookup.ContainsKey)
            .Select(id => lookup[id])
            .ToArray();
    }
}
