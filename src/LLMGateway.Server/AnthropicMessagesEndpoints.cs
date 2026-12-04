using System.Text;
using System.Text.Json;

namespace LLMGateway.Server;

public static class AnthropicMessagesEndpoints
{
    public static IEndpointRouteBuilder MapAnthropicMessagesEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/v1");
        api.MapPost("/messages", PostMessagesAsync);
        api.MapPost("/messages/count_tokens", PostCountTokensAsync);
        return endpoints;
    }

    private static async Task PostMessagesAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        AnthropicMessagesProxy proxy)
    {
        if (await GatewayEndpointAuthentication.TryAuthenticateAnthropicMessagesAsync(context, authenticator).ConfigureAwait(false))
        {
            return;
        }

        string rawJson;
        try
        {
            rawJson = await RequestBodyReader.ReadUtf8Async(context.Request, 20 * 1024 * 1024, context.RequestAborted).ConfigureAwait(false);
        }
        catch (RequestBodyTooLargeException)
        {
            await AnthropicMessagesProxy.WriteErrorAsync(context, StatusCodes.Status413PayloadTooLarge,
                "Request body exceeds the 20 MiB gateway limit.", "request_too_large").ConfigureAwait(false);
            return;
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            await AnthropicMessagesProxy.WriteErrorAsync(context, StatusCodes.Status413PayloadTooLarge,
                "Request body exceeds the 20 MiB gateway limit.", "request_too_large").ConfigureAwait(false);
            return;
        }
        catch (UnsupportedRequestBodyEncodingException)
        {
            await AnthropicMessagesProxy.WriteErrorAsync(context, StatusCodes.Status415UnsupportedMediaType,
                "The request Content-Encoding is not supported.", "unsupported_media_type").ConfigureAwait(false);
            return;
        }
        catch (DecoderFallbackException)
        {
            await AnthropicMessagesProxy.WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                "Invalid UTF-8 request body.", "invalid_request_error").ConfigureAwait(false);
            return;
        }

        string model;
        try
        {
            using var document = JsonDocument.Parse(rawJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("model", out var value) || value.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(value.GetString()))
                throw new JsonException();
            model = value.GetString()!;
        }
        catch (JsonException)
        {
            await AnthropicMessagesProxy.WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                "The request body must be a JSON object with a non-empty model.", "invalid_request_error").ConfigureAwait(false);
            return;
        }

        await proxy.ForwardAsync(context, rawJson, model).ConfigureAwait(false);
    }

    private static async Task PostCountTokensAsync(HttpContext context, GatewayAuthenticator authenticator)
    {
        if (await GatewayEndpointAuthentication.TryAuthenticateAnthropicMessagesAsync(context, authenticator).ConfigureAwait(false))
        {
            return;
        }

        await AnthropicMessagesProxy.WriteErrorAsync(context, StatusCodes.Status501NotImplemented,
            "Exact token counting is not available for this route.", "unverified_count_unsupported").ConfigureAwait(false);
    }
}
