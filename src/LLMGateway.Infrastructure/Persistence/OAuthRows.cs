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

/// <summary>Non-secret historical Codex quota observation used for display-only inference.</summary>
public sealed class CodexOAuthQuotaSnapshotRow
{
    public string Id { get; set; } = string.Empty;
    public string ProviderId { get; set; } = string.Empty;
    public string AccountId { get; set; } = string.Empty;
    public string? AccountScopeKey { get; set; }
    public DateTime FetchedAtUtc { get; set; }
    public string? LimitId { get; set; }
    public string? PlanType { get; set; }
    public decimal? PrimaryUsedPercent { get; set; }
    public int? PrimaryWindowMinutes { get; set; }
    public DateTime? PrimaryResetsAtUtc { get; set; }
    public decimal? SecondaryUsedPercent { get; set; }
    public int? SecondaryWindowMinutes { get; set; }
    public DateTime? SecondaryResetsAtUtc { get; set; }
    public bool? CreditsHasCredits { get; set; }
    public bool? CreditsUnlimited { get; set; }
    public string? CreditsBalance { get; set; }
}
