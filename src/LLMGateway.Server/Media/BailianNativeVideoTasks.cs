namespace LLMGateway.Server.Media;

/// <summary>Bounded membership of untouched upstream task IDs; scoped to key, provider, model and credential.</summary>
internal sealed class BailianNativeVideoTasks(TimeProvider? clock = null)
{
    private const int Capacity = 256;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _tasks = new(StringComparer.Ordinal);
    private int _pending;

    internal sealed record Binding(string Provider, string Model, string? Credential, long Revision, string Fingerprint);
    private sealed record Entry(string Owner, Binding Binding, DateTimeOffset Expires)
    {
        internal bool Polling { get; set; }
        internal DateTimeOffset NextPollAt { get; set; }
    }

    internal Reservation? TryReserve()
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            foreach (var expired in _tasks.Where(pair => pair.Value.Expires <= now).Select(static pair => pair.Key).ToArray())
                _tasks.Remove(expired);
            if (_tasks.Count + _pending >= Capacity) return null;
            _pending++;
            return new(this);
        }
    }

    private bool Publish(string id, string owner, Binding binding)
    {
        lock (_gate)
        {
            _pending--;
            if (!BailianNativeMediaProtocol.IsTaskId(id) || _tasks.ContainsKey(id)) return false;
            var now = _clock.GetUtcNow();
            _tasks.Add(id, new(owner, binding, now + BailianVideoJobs.Lifetime));
            return true;
        }
    }

    internal (int Status, Binding? Binding) BeginPoll(string id, string owner)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            if (!_tasks.TryGetValue(id, out var entry) || entry.Expires <= now ||
                !string.Equals(owner, entry.Owner, StringComparison.Ordinal)) return (404, null);
            if (entry.Polling || now < entry.NextPollAt) return (429, null);
            entry.Polling = true;
            return (200, entry.Binding);
        }
    }

    internal void EndPoll(string id, bool delayNextPoll)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var entry)) return;
            entry.Polling = false;
            if (delayNextPoll) entry.NextPollAt = _clock.GetUtcNow() + BailianVideoJobs.PollInterval;
        }
    }

    internal sealed class Reservation(BailianNativeVideoTasks table) : IDisposable
    {
        private BailianNativeVideoTasks? _table = table;

        internal bool Publish(string id, string owner, Binding binding)
            => Interlocked.Exchange(ref _table, null)?.Publish(id, owner, binding) == true;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _table, null) is not { } store) return;
            lock (store._gate) store._pending--;
        }
    }
}
