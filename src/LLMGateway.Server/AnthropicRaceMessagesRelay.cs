using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Server;

public sealed class AnthropicRaceMessagesRelay(RaceExecutionService raceService)
{
    private readonly RaceExecutionService _raceService = raceService ?? throw new ArgumentNullException(nameof(raceService));

    public async Task ForwardAsync(HttpContext context, ExposedModel pool, string rawMessagesJson)
    {
        if (!pool.IsRace || pool.RaceConfig is null) throw new ArgumentException("Messages race relay requires a race model.", nameof(pool));
        if (Encoding.UTF8.GetByteCount(rawMessagesJson) > 20 * 1024 * 1024)
        {
            await AnthropicMessagesProxy.WriteErrorAsync(context, StatusCodes.Status413PayloadTooLarge,
                "Request body exceeds the 20 MiB gateway limit.", "request_too_large").ConfigureAwait(false);
            return;
        }

        try
        {
            if (AnthropicMessagesProxy.ContainsNonPortableThinkingSignature(rawMessagesJson))
                throw new ProtocolAdapterException("non_portable_thinking_signature", "A thinking signature cannot be preserved by the race Chat Completions path.", "messages");
            var chatJson = AnthropicMessagesProtocolAdapter.AnthropicMessagesToChatCompletions(rawMessagesJson, pool.PublicModelId);
            var requirements = OpenAiCapabilityDetector.DetectFromChatRequest(chatJson);
            var synthetic = NewChatContext(context, chatJson, pool.PublicModelId);
            if (AnthropicMessagesProxy.IsStreaming(rawMessagesJson))
            {
                await using var bridge = new ChatToAnthropicMessagesStream(context, pool.PublicModelId);
                synthetic.Response.Body = bridge;
                await _raceService.ForwardAsync(synthetic, pool, chatJson, requirements).ConfigureAwait(false);
                await bridge.CompleteAsync(context.RequestAborted).ConfigureAwait(false);
                if (!bridge.HasOutput)
                {
                    context.Response.StatusCode = synthetic.Response.StatusCode;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(
                        AnthropicMessagesProtocolAdapter.OpenAiErrorToAnthropicError(Encoding.UTF8.GetString(bridge.CapturedBytes)),
                        context.RequestAborted).ConfigureAwait(false);
                }
            }
            else
            {
                await using var body = new MemoryStream();
                synthetic.Response.Body = body;
                await _raceService.ForwardAsync(synthetic, pool, chatJson, requirements).ConfigureAwait(false);
                context.Response.StatusCode = synthetic.Response.StatusCode;
                var raw = Encoding.UTF8.GetString(body.ToArray());
                context.Response.ContentType = "application/json";
                if (synthetic.Response.StatusCode is < 200 or >= 300)
                    await context.Response.WriteAsync(AnthropicMessagesProtocolAdapter.OpenAiErrorToAnthropicError(raw), context.RequestAborted).ConfigureAwait(false);
                else
                    await context.Response.WriteAsync(AnthropicMessagesProxy.ChatResponseToMessages(raw, pool.PublicModelId), context.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (ProtocolAdapterException exception)
        {
            if (context.Response.HasStarted) throw;
            await AnthropicMessagesProxy.WriteErrorAsync(context, AnthropicMessagesProxy.ProtocolAdapterStatus(exception), exception.Message, exception.Code).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            if (context.Response.HasStarted) throw;
            await AnthropicMessagesProxy.WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid Messages request body.", "invalid_request_error").ConfigureAwait(false);
        }
    }

    private static DefaultHttpContext NewChatContext(HttpContext source, string rawChatJson, string model)
        => SyntheticHttpContextFactory.CreateForwardedChatContext(source, rawChatJson);
}
