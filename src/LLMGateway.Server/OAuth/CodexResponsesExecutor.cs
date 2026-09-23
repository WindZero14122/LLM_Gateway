using System.Net;
using LLMGateway.Core;
using LLMGateway.Providers;
using LLMGateway.Providers.Codex;

namespace LLMGateway.Server.OAuth;

/// <summary>Explicit Codex Responses execution path. It is never selected for API-key providers.</summary>
public interface ICodexResponsesExecutor
{
    Task<UpstreamResponse> ExecuteAsync(
        Provider provider,
        string accountId,
        string rawJson,
        bool streaming,
        CancellationToken cancellationToken = default);

    Task<UpstreamResponse> ExecuteAsync(
        Provider provider,
        string accountId,
        string rawJson,
        bool streaming,
        bool useFastMode,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(
            provider,
            accountId,
            CodexFastModeRequest.Apply(rawJson, useFastMode),
            streaming,
            cancellationToken);
}

public sealed class CodexResponsesExecutor : ICodexResponsesExecutor
{
    private readonly IOAuthTokenCoordinator _tokens;
    private readonly CodexResponsesClient _client;

    public CodexResponsesExecutor(IOAuthTokenCoordinator tokens, CodexResponsesClient client)
    {
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public async Task<UpstreamResponse> ExecuteAsync(
        Provider provider,
        string accountId,
        string rawJson,
        bool streaming,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);
        if (provider.Kind != ProviderKind.CodexOAuth)
        {
            throw new InvalidOperationException("The Codex Responses executor requires a CodexOAuth provider.");
        }

        var normalizedJson = CodexResponsesRequestNormalizer.Normalize(rawJson);
        var lease = await _tokens.AcquireAsync(accountId, cancellationToken).ConfigureAwait(false);
        var response = await _client.SendAsync(
            lease.AccessToken,
            normalizedJson,
            streaming,
            cancellationToken,
            lease.ChatGptAccountId).ConfigureAwait(false);
        if (response.StatusCode != (int)HttpStatusCode.Unauthorized)
        {
            return response;
        }

        response.Dispose();
        await _tokens.InvalidateAsync(accountId, OAuthInvalidationReason.AccessTokenRejected, cancellationToken).ConfigureAwait(false);
        var retryLease = await _tokens.AcquireAsync(accountId, cancellationToken).ConfigureAwait(false);
        return await _client.SendAsync(
            retryLease.AccessToken,
            normalizedJson,
            streaming,
            cancellationToken,
            retryLease.ChatGptAccountId).ConfigureAwait(false);
    }
}
