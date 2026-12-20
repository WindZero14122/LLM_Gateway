using System.Collections.Frozen;
using System.Text.Json;
using System.Text.RegularExpressions;
using LLMGateway.Core.AgentProgress;
using LLMGateway.Core;
using LLMGateway.Core.OAuth;
using LLMGateway.Server.OAuth;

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

    internal bool IsCurrent(AgentProgressOAuthCatalogSnapshot snapshot)
    {
        lock (_gate) return snapshot.Revision == _snapshot.Revision;
    }

    internal Fetch? BeginFetch(string providerId, AgentProgressOAuthGeneration generation)
    {
        lock (_gate)
        {
            if (!_providers.TryGetValue(providerId, out var slot))
            {
                if (_providers.Count >= MaxProviders || providerId.Length is 0 or > 128) return null;
                _providers.Add(providerId, slot = new(generation));
            }
            else if (slot.Generation != generation)
            {
                if (slot.Generation.LoginAtUtc > generation.LoginAtUtc) return null;
                _providers[providerId] = slot = new(generation);
                Rebuild();
            }

            slot.Pending++;
            var sequence = ++slot.NextSequence;
            return new(generation, models => Publish(providerId, slot, sequence, models),
                () => Invalidate(providerId, slot, sequence), () => Release(providerId, slot));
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

    // Capture the exact in-memory generations before any asynchronous repository reads.
    // A late observation cannot remove a new slot or render an unobserved catalog.
    internal async Task<AgentProgressOAuthCatalogSnapshot> VerifyAsync(
        Func<string, Task<AgentProgressOAuthGeneration?>> lookup)
    {
        KeyValuePair<string, ProviderSlot>[] candidates;
        lock (_gate) candidates = _providers.ToArray();
        if (candidates.Length == 0) return AgentProgressOAuthCatalogSnapshot.Empty;
        var observed = await Task.WhenAll(candidates.Select(async item =>
            (Id: item.Key, Slot: item.Value, Generation: await lookup(item.Key).ConfigureAwait(false)))).ConfigureAwait(false);
        lock (_gate)
        {
            var verified = new List<ProviderSlot>();
            var removed = false;
            foreach (var (id, slot, generation) in observed)
            {
                if (!_providers.TryGetValue(id, out var current) || current != slot) continue;
                if (slot.Generation == generation) verified.Add(slot);
                else removed |= _providers.Remove(id);
            }
            if (removed) Rebuild();
            return CreateSnapshot(verified, _snapshot.Revision);
        }
    }

    private void Invalidate(string providerId, ProviderSlot slot, long sequence)
    {
        lock (_gate)
        {
            if (!_providers.TryGetValue(providerId, out var current) || current != slot ||
                sequence < slot.SuccessfulSequence) return;
            if (_providers.Remove(providerId)) Rebuild();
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

    private void Rebuild() => _snapshot = CreateSnapshot(_providers.Values, _snapshot.Revision + 1);

    private static AgentProgressOAuthCatalogSnapshot CreateSnapshot(IEnumerable<ProviderSlot> providers, long revision)
    {
        var names = new Dictionary<string, string?>(StringComparer.Ordinal);
        var hasCatalog = false;
        foreach (var provider in providers)
        {
            if (provider.Names is not { } discovered) continue;
            hasCatalog = true; // A valid empty result is still a catalog.
            foreach (var (id, name) in discovered) AddName(names, id, name);
        }
        return new(hasCatalog, names.ToFrozenDictionary(StringComparer.Ordinal), revision);
    }

    private static void AddName(IDictionary<string, string?> names, string id, string? name)
    {
        if (!names.TryAdd(id, name) && !string.Equals(names[id], name, StringComparison.Ordinal))
            names[id] = null; // Conflicting sources: render the matching canonical ID, not either name.
    }

    private static string? SafeName(string? name) => name is { Length: > 0 and <= 80 } && name == name.Trim() &&
        Regex.IsMatch(name, @"\A[\p{L}\p{Nd}][\p{L}\p{M}\p{Nd} ._+()\-\u00b7\u2010\u2011\u2013]*\z",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking) ? name : null;

    private sealed class ProviderSlot(AgentProgressOAuthGeneration generation)
    {
        internal AgentProgressOAuthGeneration Generation { get; } = generation;
        internal long NextSequence;
        internal long SuccessfulSequence;
        internal int Pending;
        internal FrozenDictionary<string, string?>? Names;
    }

    internal sealed class Fetch(AgentProgressOAuthGeneration started, Action<JsonElement> publish,
        Action invalidate, Action release) : IDisposable
    {
        private Action? _release = release;

        internal void PublishFullResponse(JsonElement models)
        {
            if (_release is not null) publish(models);
        }

        internal void RejectAccount()
        {
            if (_release is not null) invalidate();
        }

        internal void ObserveFailure(CodexCatalogScopeWitness.Observation? witness)
        {
            if (witness?.AccountRejected == true) RejectAccount();
        }

        internal void CompleteSuccessfulResponse(JsonElement models, CodexCatalogScopeWitness.Observation? witness,
            AgentProgressOAuthGeneration? current)
        {
            if (witness?.Confirmed == true && started == current) PublishFullResponse(models);
            else RejectAccount();
        }

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}

// Stable across an ordinary token refresh; explicit browser/device login records a new LastSuccessAtUtc.
internal sealed record AgentProgressOAuthGeneration(string Scope, DateTimeOffset LoginAtUtc)
{
    internal static AgentProgressOAuthGeneration? FromAccount(OAuthAccount? account, string providerId) =>
        account is { Enabled: true, Kind: OAuthProviderKind.Codex,
            State: OAuthAccountState.Ready or OAuthAccountState.Expiring or OAuthAccountState.TemporarilyUnavailable,
            LastSuccessAtUtc: { } login } &&
        string.Equals(account.ProviderId, providerId, StringComparison.OrdinalIgnoreCase) &&
        OAuthAccountScopeKey.FromCodexAccount(account) is { } scope
            ? new(scope, login)
            : null;

    public override string ToString() => "[REDACTED CATALOG ACCOUNT GENERATION]";
}

internal sealed record AgentProgressOAuthCatalogSnapshot(bool HasCatalog, FrozenDictionary<string, string?> Names, long Revision = 0)
{
    internal static AgentProgressOAuthCatalogSnapshot Empty { get; } =
        new(false, FrozenDictionary<string, string?>.Empty);
}
