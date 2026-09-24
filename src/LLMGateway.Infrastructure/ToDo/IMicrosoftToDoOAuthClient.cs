namespace LLMGateway.Infrastructure.ToDo;

/// <summary>Interactive and refresh-token operations used by the To Do account service.</summary>
public interface IMicrosoftToDoOAuthClient : IDisposable
{
    Task<MicrosoftToDoOAuthTokens> AuthorizeAsync(
        string clientId,
        CancellationToken cancellationToken = default);

    Task<MicrosoftToDoOAuthTokens> RefreshAsync(
        string clientId,
        string refreshToken,
        CancellationToken cancellationToken = default);
}
