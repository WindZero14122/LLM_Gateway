using System.Collections.Concurrent;
using LLMGateway.Core;

namespace LLMGateway.Server.OAuth;

/// <summary>Single-process, one-shot store for OAuth login transactions.</summary>
public sealed class InMemoryOAuthLoginTransactionStore : IOAuthLoginTransactionStore
{
    private readonly ConcurrentDictionary<string, OAuthLoginTransaction> _transactions = new(StringComparer.Ordinal);

    public bool TryAdd(OAuthLoginTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (string.IsNullOrWhiteSpace(transaction.TransactionId) || transaction.ExpiresAtUtc <= DateTimeOffset.UtcNow)
        {
            return false;
        }

        return _transactions.TryAdd(transaction.TransactionId, transaction);
    }

    public bool TryTake(string transactionId, out OAuthLoginTransaction? transaction)
    {
        transaction = null;
        if (string.IsNullOrWhiteSpace(transactionId) || !_transactions.TryRemove(transactionId, out var removed))
        {
            return false;
        }

        if (removed.IsExpired(DateTimeOffset.UtcNow))
        {
            return false;
        }

        transaction = removed;
        return true;
    }

    public bool TryRemove(string transactionId)
        => !string.IsNullOrWhiteSpace(transactionId) && _transactions.TryRemove(transactionId, out _);

    public int RemoveExpired(DateTimeOffset nowUtc)
    {
        var removed = 0;
        foreach (var pair in _transactions)
        {
            if (pair.Value.IsExpired(nowUtc) && _transactions.TryRemove(pair.Key, out _))
            {
                removed++;
            }
        }

        return removed;
    }
}
