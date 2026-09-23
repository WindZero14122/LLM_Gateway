namespace LLMGateway.Infrastructure.ToDo;

/// <summary>
/// Short-lived Microsoft identity tokens returned to the caller. This type has
/// no persistence behavior; callers must protect any refresh token they retain.
/// </summary>
public sealed record MicrosoftToDoOAuthTokens(
    string AccessToken,
    string RefreshToken,
    DateTimeOffset ExpiresAt,
    string? Scope);
