using System.Text;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Server;

/// <summary>Converts a downstream Chat Completions request to a non-OAuth Responses upstream.</summary>
public sealed class ChatCompletionsResponsesAdapter(IUpstreamClient upstreamClient)
{
    private readonly IUpstreamClient _upstreamClient = upstreamClient ?? throw new ArgumentNullException(nameof(upstreamClient));

    public async Task<CodexChatCompletionResult> ExecuteAsync(
        HttpContext context,
        Provider provider,
        string rawChatJson,
        string downstreamModelId,
        string upstreamModelId,
        string apiKey,
        bool streaming,
        CancellationToken cancellationToken,
        string? providerCredentialId = null,
        Func<IReadOnlySet<string>, UpstreamCredential?>? authenticationFailoverResolver = null,
        UpstreamAttemptCollector? attemptCollector = null,
        int? providerCredentialRevision = null)
    {
        var responsesJson = OpenAiProtocolAdapter.ChatCompletionsToResponses(
            rawChatJson, upstreamModelId, out _, out var includeUsage);
        var headers = ProviderUpstreamRequestFactory.UpstreamHeaders(
            provider, context.Request.Headers, context.TraceIdentifier, responsesJson);
        await using var response = await UpstreamResponsesTransport.SendWithEndpointFallbackAsync(
            _upstreamClient,
            provider,
            apiKey,
            responsesJson,
            streaming,
            headers,
            new UpstreamExecutionContext(
                provider.Kind,
                provider.BaseUrl,
                upstreamModelId,
                UpstreamProtocol.Responses,
                AllowRetry: true,
                NetworkOptions: provider.NetworkOptions,
                ProviderCredentialId: providerCredentialId,
                AuthenticationFailoverResolver: authenticationFailoverResolver,
                AttemptCollector: attemptCollector,
                ProviderId: provider.Id,
                ProviderCredentialRevision: providerCredentialRevision,
                ProviderProtocol: provider.Protocol),
            cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            context.Response.StatusCode = response.StatusCode;
            context.Response.ContentType = response.Message.Content.Headers.ContentType?.ToString() ?? "application/json";
            var errorBody = await UpstreamResponseReader.ReadUtf8StringAsync(response.Content, cancellationToken).ConfigureAwait(false);
            await context.Response.WriteAsync(errorBody, cancellationToken).ConfigureAwait(false);
            return new CodexChatCompletionResult(response.StatusCode, false, UsageTokens.Unknown, null, errorBody);
        }

        return streaming
            ? await CodexChatCompletionsAdapter.ForwardStreamingAsync(
                context,
                response,
                downstreamModelId,
                includeUsage,
                oauthAccountScopeKey: null,
                transportAttempts: null,
                failureReason: null,
                cancellationToken).ConfigureAwait(false)
            : await CodexChatCompletionsAdapter.ForwardJsonAsync(
                context,
                response,
                rawChatJson,
                oauthAccountScopeKey: null,
                transportAttempts: null,
                failureReason: null,
                cancellationToken).ConfigureAwait(false);
    }
}
