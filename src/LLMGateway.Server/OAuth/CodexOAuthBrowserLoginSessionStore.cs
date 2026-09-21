using System.Collections.Concurrent;

namespace LLMGateway.Server.OAuth;

/// <summary>Holds short-lived browser PKCE sessions for the local management API.</summary>
public sealed class CodexOAuthBrowserLoginSessionStore
{
    private readonly ConcurrentDictionary<string, Entry> _sessions = new(StringComparer.Ordinal);

    public bool TryAdd(CodexOAuthBrowserLoginSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        RemoveExpired(DateTimeOffset.UtcNow);
        return _sessions.TryAdd(session.Instructions.TransactionId, new Entry(session));
    }

    public bool TryGet(string transactionId, out CodexOAuthBrowserLoginSession? session)
    {
        session = null;
        RemoveExpired(DateTimeOffset.UtcNow);
        if (string.IsNullOrWhiteSpace(transactionId) || !_sessions.TryGetValue(transactionId, out var entry))
        {
            return false;
        }

        session = entry.Session;
        return true;
    }

    public bool TryRemove(string transactionId, out CodexOAuthBrowserLoginSession? session)
    {
        session = null;
        if (string.IsNullOrWhiteSpace(transactionId) || !_sessions.TryRemove(transactionId, out var entry))
        {
            return false;
        }

        session = entry.Session;
        return true;
    }

    private void RemoveExpired(DateTimeOffset nowUtc)
    {
        foreach (var pair in _sessions)
        {
            if (!pair.Value.Session.Completion.IsCompleted ||
                pair.Value.Session.Instructions.ExpiresAtUtc.AddMinutes(10) > nowUtc ||
                !_sessions.TryRemove(pair.Key, out var removed))
            {
                continue;
            }

            _ = removed.Session.DisposeAsync().AsTask();
        }
    }

    private sealed record Entry(CodexOAuthBrowserLoginSession Session);
}
