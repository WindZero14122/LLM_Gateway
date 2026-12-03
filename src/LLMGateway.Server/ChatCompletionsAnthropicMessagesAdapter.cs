using System.Diagnostics;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Server;

public sealed record ChatCompletionsAnthropicMessagesResult(
    int StatusCode,
    bool IsSuccessStatusCode,
    UsageTokens Tokens,
    long? TimeToFirstMeaningfulOutputMilliseconds,
    string? Body);

public sealed class ChatCompletionsAnthropicMessagesAdapter(IUpstreamClient upstreamClient)
{
    private readonly IUpstreamClient _upstreamClient = upstreamClient ?? throw new ArgumentNullException(nameof(upstreamClient));

    public async Task<ChatCompletionsAnthropicMessagesResult> ExecuteAsync(
        HttpContext context,
        Provider provider,
        string rawChatJson,
        string downstreamModelId,
        string upstreamModelId,
        string apiKey,
        bool streaming,
        CancellationToken cancellationToken = default,
        string? providerCredentialId = null,
        Func<IReadOnlySet<string>, UpstreamCredential?>? authenticationFailoverResolver = null,
        UpstreamAttemptCollector? attemptCollector = null,
        int? providerCredentialRevision = null)
    {
        var anthropicJson = AnthropicMessagesProtocolAdapter.ChatCompletionsToAnthropicMessages(rawChatJson, upstreamModelId,
            enablePromptCaching: CodexSessionAffinity.Resolve(rawChatJson, name => context.Request.Headers[name].FirstOrDefault()) is not null);
        var endpoint = ProviderUpstreamRequestFactory.AnthropicMessagesEndpoint(provider);
        var headers = ProviderUpstreamRequestFactory.AnthropicHeaders(
            provider, context.Request.Headers, context.TraceIdentifier, preserveDownstreamVersion: true, streaming: streaming)!;
        await using var response = await _upstreamClient.SendAsync(
            new UpstreamRequest(
                endpoint,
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
                    ProviderProtocol: provider.Protocol)),
            cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var upstreamError = await UpstreamResponseReader.ReadUtf8StringAsync(response.Content, cancellationToken).ConfigureAwait(false);
            var convertedError = AnthropicMessagesProtocolAdapter.AnthropicErrorToOpenAiError(upstreamError);
            context.Response.StatusCode = response.StatusCode;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(convertedError, cancellationToken).ConfigureAwait(false);
            return new(response.StatusCode, false, UsageTokens.Unknown, null, convertedError);
        }

        return streaming
            ? await ForwardStreamingAsync(context, response, downstreamModelId, cancellationToken).ConfigureAwait(false)
            : await ForwardJsonAsync(context, response, downstreamModelId, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ChatCompletionsAnthropicMessagesResult> ForwardJsonAsync(HttpContext context, UpstreamResponse response, string model, CancellationToken cancellationToken)
    {
        var body = await UpstreamResponseReader.ReadUtf8StringAsync(response.Content, cancellationToken).ConfigureAwait(false);
        if (AnthropicMessagesProxy.ContainsNonPortableThinkingSignature(body))
            throw new ProtocolAdapterException("non_portable_thinking_signature", "The Anthropic response contains a thinking signature that Chat Completions cannot preserve.", "content");
        var converted = AnthropicMessagesProtocolAdapter.AnthropicMessagesToChatCompletions(body, model);
        context.Response.StatusCode = response.StatusCode;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(converted, cancellationToken).ConfigureAwait(false);
        return new(response.StatusCode, true, ParseUsage(body), null, converted);
    }

    private static async Task<ChatCompletionsAnthropicMessagesResult> ForwardStreamingAsync(HttpContext context, UpstreamResponse response, string model, CancellationToken cancellationToken)
    {
        context.Response.StatusCode = response.StatusCode;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        var converter = new AnthropicMessagesChatCompletionsStreamAdapter(model);
        var stopwatch = Stopwatch.StartNew();
        long? ttft = null;
        var output = new StringBuilder(16 * 1024);
        var tokens = UsageTokens.Unknown;
        await using var upstream = await response.OpenStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var limited = UpstreamResponseReader.Limit(upstream);
        await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false), leaveOpen: true);
        await foreach (var item in ServerSentEvents.ReadAsync(limited, cancellationToken).ConfigureAwait(false))
        {
            tokens = AnthropicMessagesProtocolAdapter.MergeAnthropicUsage(tokens, ReadUsage(item.Data));
            if (AnthropicMessagesProxy.ContainsNonPortableThinkingSignature(item.Data))
            {
                var error = AnthropicMessagesProtocolAdapter.OpenAiErrorToAnthropicError("", "The Anthropic stream contains a thinking signature that Chat Completions cannot preserve.");
                foreach (var converted in converter.Convert(new ServerSentEvent(error, "error")))
                    await AnthropicMessagesProxy.WriteSseAsync(writer, converted, output, cancellationToken).ConfigureAwait(false);
                break;
            }
            foreach (var converted in converter.Convert(item))
            {
                if (ttft is null && AnthropicMessagesProxy.IsMeaningfulChatEvent(converted.Data)) ttft = stopwatch.ElapsedMilliseconds;
                await AnthropicMessagesProxy.WriteSseAsync(writer, converted, output, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var item in converter.Complete())
            await AnthropicMessagesProxy.WriteSseAsync(writer, item, output, cancellationToken).ConfigureAwait(false);
        return new(converter.HasError ? StatusCodes.Status502BadGateway : response.StatusCode, !converter.HasError,
            AnthropicMessagesProtocolAdapter.MergeAnthropicUsage(tokens, converter.Tokens), ttft, output.ToString());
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

}
