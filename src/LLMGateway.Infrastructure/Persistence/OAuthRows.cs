namespace LLMGateway.Infrastructure.Persistence;

public sealed class OAuthAccountRow
{
    public string Id { get; set; } = string.Empty;
    public string ProviderId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? SubjectId { get; set; }
    public bool Enabled { get; set; } = true;
    public string State { get; set; } = string.Empty;
    public DateTime? ExpiresAtUtc { get; set; }
    public DateTime? LastRefreshAtUtc { get; set; }
    public DateTime? LastSuccessAtUtc { get; set; }
    public DateTime? LastFailureAtUtc { get; set; }
    public string? LastErrorCode { get; set; }
    public DateTime? CooldownUntilUtc { get; set; }
    public string MetadataJson { get; set; } = "{}";
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class OAuthCredentialRow
{
    public string AccountId { get; set; } = string.Empty;
    public string ProtectedAccessToken { get; set; } = string.Empty;
    public string? ProtectedRefreshToken { get; set; }
    public string? ProtectedIdToken { get; set; }
    public string TokenType { get; set; } = "Bearer";
    public DateTime ExpiresAtUtc { get; set; }
    public string? Scope { get; set; }
    public long Revision { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
