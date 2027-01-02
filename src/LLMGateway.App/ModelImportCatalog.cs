using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;

namespace LLMGateway.App;

internal sealed record OAuthModelOption(
    string Id,
    string DisplayName,
    IReadOnlyList<ReasoningEffort>? ReasoningEfforts = null,
    CommandCodeModelCatalogEntry? CommandCodeEntry = null)
{
    // Import metadata follows the exact row, including while a new discovery is in flight.
    internal static OAuthModelOption FromCommandCode(CommandCodeModelCatalogEntry entry)
        => new(entry.Id, string.IsNullOrWhiteSpace(entry.Name) ? entry.Id : $"{entry.Name} ({entry.Id})", CommandCodeEntry: entry);
}

/// <summary>Helpers for pre-seeding provider model import selections.</summary>
internal static class ModelImportCatalog
{
    internal static IReadOnlyCollection<string> CollectExistingUpstreamIds(
        IEnumerable<StoredProviderModel> providerModels,
        string providerId)
        => providerModels
            .Where(model => string.Equals(model.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(model.UpstreamModelId))
            .Select(static model => model.UpstreamModelId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}

/// <summary>Tracks picked IDs separately from the visible, filtered catalog.</summary>
internal sealed class ModelImportCatalog<T> where T : class
{
    private readonly Func<T, string> _modelId;
    private readonly Func<T, string> _displayName;
    private readonly HashSet<string> _selected;
    private readonly Dictionary<string, T> _enteredById;
    private T[] _snapshot = [];
    private T[] _models = [];

    internal ModelImportCatalog(
        Func<T, string> modelId,
        Func<T, string> displayName,
        IEnumerable<string> previouslySelected,
        IEnumerable<T>? previouslyEntered = null)
    {
        _modelId = modelId;
        _displayName = displayName;
        _selected = new(previouslySelected, StringComparer.OrdinalIgnoreCase);
        _enteredById = (previouslyEntered ?? []).DistinctBy(modelId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(modelId, StringComparer.OrdinalIgnoreCase);
        RefreshModels();
    }

    internal int Count => _models.Length;
    internal int AvailableSelectionCount => _models.Count(item => IsSelected(_modelId(item)));

    internal void ReplaceSnapshot(IEnumerable<T> models)
    {
        _snapshot = models.DistinctBy(_modelId, StringComparer.OrdinalIgnoreCase).ToArray();
        // Explicitly entered IDs remain usable if a later fetch temporarily omits them.
        // When discovered again, prefer the current upstream spelling and metadata.
        foreach (var item in _snapshot)
        {
            var id = _modelId(item);
            if (_enteredById.ContainsKey(id))
                _enteredById[id] = item;
        }
        RefreshModels();
    }

    internal IReadOnlyList<T> Filter(string query)
    {
        var term = query.Trim();
        return term.Length == 0 ? _models : _models.Where(model =>
            _modelId(model).Contains(term, StringComparison.OrdinalIgnoreCase) ||
            _displayName(model).Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    internal (int Added, int AlreadySelected, int Invalid) StageIds(string input, Func<string, T> createManual)
    {
        var ids = input.Split([',', '，', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var known = _models.ToDictionary(_modelId, StringComparer.OrdinalIgnoreCase);
        var result = (Added: 0, AlreadySelected: 0, Invalid: 0);
        foreach (var id in ids)
        {
            if (!known.TryGetValue(id, out var model))
            {
                if (id.Any(static character => char.IsWhiteSpace(character) || char.IsControl(character)))
                {
                    result.Invalid++;
                    continue;
                }
                model = createManual(id);
            }

            var canonicalId = _modelId(model);
            _enteredById[canonicalId] = model;
            if (_selected.Add(canonicalId)) result.Added++;
            else result.AlreadySelected++;
        }
        RefreshModels();
        return result;
    }

    private void RefreshModels()
        => _models = _snapshot.Concat(_enteredById.Values)
            .DistinctBy(_modelId, StringComparer.OrdinalIgnoreCase).ToArray();

    internal bool IsSelected(string id) => _selected.Contains(id);

    internal void SetSelected(string id, bool selected)
    {
        if (selected) _selected.Add(id);
        else _selected.Remove(id);
    }

    internal IReadOnlyCollection<string> CaptureSelection() => _selected.ToArray();
    internal IReadOnlyCollection<T> CaptureEntered() => _enteredById.Values.ToArray();
    internal IEnumerable<T> SelectedModels() => _models.Where(item => IsSelected(_modelId(item)));
}

/// <summary>Disambiguates the add gesture from the Enter press that commits an IME composition.</summary>
internal sealed class ModelImportEnterGesture
{
    private const long CompositionCommitGuardMilliseconds = 100;
    private bool _composing;
    private bool _pending;
    private long? _compositionEndedAt;

    internal void CompositionStarted()
    {
        _composing = true;
        _pending = false;
    }

    internal void CompositionEnded(long now)
    {
        _composing = false;
        _pending = false;
        _compositionEndedAt = now;
    }

    internal bool Begin(bool physicalEnter, bool repeated, long now)
    {
        if (!physicalEnter || repeated)
            return false;

        // Some IMEs end composition before forwarding the associated Enter key.
        _pending = !_composing && !(_compositionEndedAt is long ended && now - ended < CompositionCommitGuardMilliseconds);
        return _pending;
    }

    internal bool Release(bool physicalEnter)
    {
        if (!physicalEnter)
            return false;

        var submit = _pending;
        _pending = false;
        return submit;
    }

    internal void Cancel() => _pending = false;
}
