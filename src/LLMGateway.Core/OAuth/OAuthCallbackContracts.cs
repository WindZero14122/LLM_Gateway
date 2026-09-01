namespace LLMGateway.Core;

public interface IOAuthCallbackListener : IAsyncDisposable
{
    Uri RedirectUri { get; }

    Task<OAuthCallback> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
}
