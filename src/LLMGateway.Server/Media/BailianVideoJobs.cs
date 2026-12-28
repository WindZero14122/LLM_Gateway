namespace LLMGateway.Server.Media;

/// <summary>Bounded, process-local job ownership; contains no prompts, key material or result URLs.</summary>
internal sealed class BailianVideoJobs
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    private const int Capacity = 256;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _jobs = new(StringComparer.Ordinal);

    internal sealed record Binding(string ProviderId, string? CredentialId, long Revision, string CredentialFingerprint,
        string? ProviderModelId = null, string? PublicModelId = null);
    internal sealed record Lookup(string UpstreamTaskId, Binding Binding);
    private sealed record Entry(string Owner, DateTimeOffset ExpiresAt, Binding Binding)
    {
        internal string? UpstreamTaskId { get; set; }
        internal DateTimeOffset NextPollAt { get; set; }
        internal DateTimeOffset NextContentAt { get; set; }
        internal bool Polling { get; set; }
    }

    internal string? Reserve(string owner, Binding binding, DateTimeOffset now)
    {
        lock (_gate)
        {
            foreach (var expired in _jobs.Where(pair => pair.Value.ExpiresAt <= now).Select(static pair => pair.Key).ToArray())
                _jobs.Remove(expired);
            if (_jobs.Count >= Capacity) return null;
            var id = Guid.NewGuid().ToString("N");
            _jobs.Add(id, new Entry(owner, now + Lifetime, binding));
            return id;
        }
    }

    internal void Publish(string id, string upstreamTaskId, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(id, out var entry)) return;
            entry.UpstreamTaskId = upstreamTaskId;
            entry.NextPollAt = now;
        }
    }

    internal void Abandon(string id)
    {
        lock (_gate) _jobs.Remove(id);
    }

    internal (int Status, Lookup? Job) BeginPoll(string id, string owner, DateTimeOffset now, bool content = false)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(id, out var entry) || entry.ExpiresAt <= now ||
                !string.Equals(owner, entry.Owner, StringComparison.Ordinal) || entry.UpstreamTaskId is null)
                return (404, null);
            if (entry.Polling || now < (content ? entry.NextContentAt : entry.NextPollAt)) return (429, null);
            entry.Polling = true;
            return (200, new Lookup(entry.UpstreamTaskId, entry.Binding));
        }
    }

    internal void EndPoll(string id, DateTimeOffset now, bool content = false)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(id, out var entry)) return;
            entry.Polling = false;
            if (content) entry.NextContentAt = now + PollInterval;
            else entry.NextPollAt = now + PollInterval;
        }
    }
}
