using System.Collections.Frozen;
using System.Text.Json;
using System.Text.RegularExpressions;
using LLMGateway.Core.AgentProgress;

namespace LLMGateway.App;

// Metadata only; neither projection nor reporting owns an HTTP client.
internal sealed class AgentProgressOAuthCatalog
{
    private const int MaxProviders = 32;
    private const int MaxModels = 512;
    private readonly object _gate = new();
    private readonly Dictionary<string, ProviderSlot> _providers = new(StringComparer.OrdinalIgnoreCase);
    private AgentProgressOAuthCatalogSnapshot _snapshot = AgentProgressOAuthCatalogSnapshot.Empty;

    internal AgentProgressOAuthCatalogSnapshot Snapshot()
    {
        lock (_gate) return _snapshot;
    }

    internal Fetch? BeginFetch(string providerId)
    {
        lock (_gate)
        {
            if (!_providers.TryGetValue(providerId, out var slot))
            {
                if (_providers.Count >= MaxProviders || providerId.Length is 0 or > 128) return null;
                _providers.Add(providerId, slot = new());
            }

            slot.Pending++;
            var sequence = ++slot.NextSequence;
            return new(models => Publish(providerId, slot, sequence, models), () => Release(providerId, slot));
        }
    }

    internal void Forget(string providerId)
    {
        lock (_gate)
        {
            if (_providers.Remove(providerId)) Rebuild();
        }
    }

    internal void RetainOnly(IEnumerable<string> enabledCodexProviders)
    {
        var enabled = enabledCodexProviders.ToHashSet(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            var removed = false;
            foreach (var id in _providers.Keys.Where(id => !enabled.Contains(id)).ToArray())
                removed |= _providers.Remove(id);
            if (removed) Rebuild();
        }
    }

    private void Publish(string providerId, ProviderSlot slot, long sequence, JsonElement models)
    {
        // Never let a non-array, partial/invalid response or excessive payload replace the last full result.
        if (models.ValueKind != JsonValueKind.Array || models.GetArrayLength() > MaxModels) return;
        var names = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var model in models.EnumerateArray())
        {
            if (model.ValueKind != JsonValueKind.Object ||
                !model.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(idElement.GetString()) ||
                !model.TryGetProperty("displayName", out var name) || name.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                return;
            if (AgentProgressModelId.Normalize(idElement.GetString()) is { } id)
                AddName(names, id, SafeName(name.GetString()));
        }

        lock (_gate)
        {
            if (!_providers.TryGetValue(providerId, out var current) || current != slot || sequence <= slot.SuccessfulSequence)
                return; // Removed provider, or a newer successful fetch already replaced it.
            slot.Names = names.ToFrozenDictionary(StringComparer.Ordinal);
            slot.SuccessfulSequence = sequence;
            Rebuild();
        }
    }

    private void Release(string providerId, ProviderSlot slot)
    {
        lock (_gate)
        {
            if (--slot.Pending == 0 && slot.Names is null &&
                _providers.TryGetValue(providerId, out var current) && current == slot)
                _providers.Remove(providerId);
        }
    }

    private void Rebuild()
    {
        var names = new Dictionary<string, string?>(StringComparer.Ordinal);
        var hasCatalog = false;
        foreach (var provider in _providers.Values)
        {
            if (provider.Names is not { } discovered) continue;
            hasCatalog = true; // A valid empty result is still a catalog.
            foreach (var (id, name) in discovered) AddName(names, id, name);
        }
        _snapshot = new(hasCatalog, names.ToFrozenDictionary(StringComparer.Ordinal));
    }

    private static void AddName(IDictionary<string, string?> names, string id, string? name)
    {
        if (!names.TryAdd(id, name) && !string.Equals(names[id], name, StringComparison.Ordinal))
            names[id] = null; // Conflicting sources: render the matching canonical ID, not either name.
    }

    private static string? SafeName(string? name) => name is { Length: > 0 and <= 80 } && name == name.Trim() &&
        Regex.IsMatch(name, @"\A[\p{L}\p{Nd}][\p{L}\p{M}\p{Nd} ._+()\-\u00b7\u2010\u2011\u2013]*\z",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking) ? name : null;

    private sealed class ProviderSlot
    {
        internal long NextSequence;
        internal long SuccessfulSequence;
        internal int Pending;
        internal FrozenDictionary<string, string?>? Names;
    }

    internal sealed class Fetch(Action<JsonElement> publish, Action release) : IDisposable
    {
        private Action? _release = release;

        internal void PublishFullResponse(JsonElement models)
        {
            if (_release is not null) publish(models);
        }

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}

internal sealed record AgentProgressOAuthCatalogSnapshot(bool HasCatalog, FrozenDictionary<string, string?> Names)
{
    internal static AgentProgressOAuthCatalogSnapshot Empty { get; } =
        new(false, FrozenDictionary<string, string?>.Empty);
}
