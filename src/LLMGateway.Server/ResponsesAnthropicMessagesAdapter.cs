using System.Diagnostics;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Server;

public sealed class ResponsesAnthropicMessagesAdapter(IUpstreamClient upstreamClient)
{
    private readonly IUpstreamClient _upstreamClient = upstreamClient ?? throw new ArgumentNullException(nameof(upstreamClient));

    public async Task<ResponsesChatCompletionsResult> ExecuteAsync(
        HttpContext context, Provider provider, string rawJson, string downstreamModelId, string upstreamModelId,
        string apiKey, bool streaming, CancellationToken cancellationToken = default,
        string? providerCredentialId = null,
        Func<IReadOnlySet<string>, UpstreamCredential?>? authenticationFailoverResolver = null,
        UpstreamAttemptCollector? attemptCollector = null,
        int? providerCredentialRevision = null)
    {
        var chatJson = OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(rawJson, upstreamModelId, out var toolNames);
        var anthropicJson = AnthropicMessagesProtocolAdapter.ChatCompletionsToAnthropicMessages(chatJson, upstreamModelId,
            enablePromptCaching: true);
        var headers = ProviderUpstreamRequestFactory.AnthropicHeaders(
            provider, context.Request.Headers, context.TraceIdentifier, preserveDownstreamVersion: true, streaming: streaming)!;
        await using var response = await _upstreamClient.SendAsync(new UpstreamRequest(
            ProviderUpstreamRequestFactory.AnthropicMessagesEndpoint(provider),
            apiKey,
            anthropicJson,
            streaming,
            headers,
            UpstreamAuthentication.ApiKeyHeader,
            new UpstreamExecutionContext(provider.Kind, provider.BaseUrl, upstreamModelId, UpstreamProtocol.AnthropicMessages,
                AllowRetry: true, ProviderCredentialId: providerCredentialId,
                AuthenticationFailoverResolver: authenticationFailoverResolver,
                AttemptCollector: attemptCollector,
                ProviderId: provider.Id,
                ProviderCredentialRevision: providerCredentialRevision,
                ProviderProtocol: provider.Protocol)), cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var error = await UpstreamResponseReader.ReadUtf8StringAsync(response.Content, cancellationToken).ConfigureAwait(false);
            var converted = ToResponsesError(AnthropicMessagesProtocolAdapter.AnthropicErrorToOpenAiError(error));
            context.Response.StatusCode = response.StatusCode;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(converted, cancellationToken).ConfigureAwait(false);
            return new(response.StatusCode, false, UsageTokens.Unknown, null, converted);
        }

        if (streaming)
            return await ForwardStreamingAsync(context, response, provider, downstreamModelId, toolNames, cancellationToken).ConfigureAwait(false);

        var anthropicBody = await UpstreamResponseReader.ReadUtf8StringAsync(response.Content, cancellationToken).ConfigureAwait(false);
        if (AnthropicMessagesProxy.ContainsNonPortableThinkingSignature(anthropicBody))
            throw new ProtocolAdapterException("non_portable_thinking_signature", "The Anthropic response contains a thinking signature that Responses cannot preserve.", "content");
        var chatBody = AnthropicMessagesProtocolAdapter.AnthropicMessagesToChatCompletions(anthropicBody, downstreamModelId);
        var adaptedChat = ProviderUpstreamRequestFactory.AdaptChatResponse(provider, chatBody);
        var responseJson = OpenAiProtocolAdapter.ChatCompletionsResponseToResponses(adaptedChat, downstreamModelId, toolNames);
        context.Response.StatusCode = response.StatusCode;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(responseJson, cancellationToken).ConfigureAwait(false);
        return new(response.StatusCode, true, ParseUsage(anthropicBody), null, responseJson);
    }

    private static async Task<ResponsesChatCompletionsResult> ForwardStreamingAsync(
        HttpContext context, UpstreamResponse response, Provider provider, string model, ResponsesToolNameMap toolNames, CancellationToken cancellationToken)
    {
        context.Response.StatusCode = response.StatusCode;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        var anthropicToChat = new AnthropicMessagesChatCompletionsStreamAdapter(model);
        var chatToResponses = new ChatCompletionsResponsesStreamAdapter(model, toolNames, collectTrailingUsage: true);
        var stopwatch = Stopwatch.StartNew();
        long? ttft = null;
        var output = new StringBuilder(16 * 1024);
        var tokens = UsageTokens.Unknown;
        await using var upstream = await response.OpenStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var limited = UpstreamResponseReader.Limit(upstream);
        await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false), leaveOpen: true);
        foreach (var item in chatToResponses.Start())
            await AnthropicMessagesProxy.WriteSseAsync(writer, item, output, cancellationToken).ConfigureAwait(false);

        await foreach (var item in ServerSentEvents.ReadAsync(limited, cancellationToken).ConfigureAwait(false))
        {
            tokens = AnthropicMessagesProtocolAdapter.MergeAnthropicUsage(tokens, ReadUsage(item.Data));
            if (AnthropicMessagesProxy.ContainsNonPortableThinkingSignature(item.Data))
            {
                var error = AnthropicMessagesProtocolAdapter.OpenAiErrorToAnthropicError("", "The Anthropic stream contains a thinking signature that Responses cannot preserve.");
                foreach (var chatEvent in anthropicToChat.Convert(new ServerSentEvent(error, "error")))
                    foreach (var responseEvent in chatToResponses.Convert(chatEvent))
                        await AnthropicMessagesProxy.WriteSseAsync(writer, responseEvent, output, cancellationToken).ConfigureAwait(false);
                break;
            }
            foreach (var chatEvent in anthropicToChat.Convert(item))
            {
                var normalized = chatEvent with { Data = ProviderUpstreamRequestFactory.AdaptChatStreamingData(provider, chatEvent.Data) };
                foreach (var responseEvent in chatToResponses.Convert(normalized))
                {
                    if (ttft is null && AnthropicMessagesProxy.IsMeaningfulResponseEvent(responseEvent.Data)) ttft = stopwatch.ElapsedMilliseconds;
                    await AnthropicMessagesProxy.WriteSseAsync(writer, responseEvent, output, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        foreach (var chatEvent in anthropicToChat.Complete())
            foreach (var responseEvent in chatToResponses.Convert(chatEvent))
                await AnthropicMessagesProxy.WriteSseAsync(writer, responseEvent, output, cancellationToken).ConfigureAwait(false);
        foreach (var responseEvent in chatToResponses.Complete())
            await AnthropicMessagesProxy.WriteSseAsync(writer, responseEvent, output, cancellationToken).ConfigureAwait(false);

        return new(chatToResponses.HasError || anthropicToChat.HasError ? StatusCodes.Status502BadGateway : response.StatusCode,
            !chatToResponses.HasError && !anthropicToChat.HasError,
            AnthropicMessagesProtocolAdapter.MergeAnthropicUsage(tokens, anthropicToChat.Tokens), ttft, output.ToString());
    }

    private static UsageTokens ParseUsage(string body)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("usage", out var usage)
                ? AnthropicMessagesProtocolAdapter.ParseAnthropicUsage(usage)
                : UsageTokens.Unknown;
        }
        catch (System.Text.Json.JsonException) { return UsageTokens.Unknown; }
    }

    private static UsageTokens ReadUsage(string json)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.TryGetProperty("usage", out var usage)) return AnthropicMessagesProtocolAdapter.ParseAnthropicUsage(usage);
            if (root.TryGetProperty("message", out var message) && message.TryGetProperty("usage", out usage)) return AnthropicMessagesProtocolAdapter.ParseAnthropicUsage(usage);
        }
        catch (System.Text.Json.JsonException) { }
        return UsageTokens.Unknown;
    }

    private static string ToResponsesError(string openAiError)
    {
        using var document = System.Text.Json.JsonDocument.Parse(openAiError);
        return System.Text.Json.JsonSerializer.Serialize(new { error = document.RootElement.GetProperty("error") });
    }
}
