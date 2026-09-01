namespace LLMGateway.Core;

/// <summary>Short-lived in-memory OAuth transaction; never persisted to SQLite.</summary>
public sealed record OAuthLoginTransaction(
    string TransactionId,
    OAuthProviderKind Kind,
    string StateHash,
    string CodeVerifier,
    Uri RedirectUri,
    DateTimeOffset ExpiresAtUtc)
{
    public bool IsExpired(DateTimeOffset nowUtc)
        => ExpiresAtUtc <= nowUtc;
}

public interface IOAuthLoginTransactionStore
{
    bool TryAdd(OAuthLoginTransaction transaction);

    bool TryTake(string transactionId, out OAuthLoginTransaction? transaction);

    bool TryRemove(string transactionId);

    int RemoveExpired(DateTimeOffset nowUtc);
}
