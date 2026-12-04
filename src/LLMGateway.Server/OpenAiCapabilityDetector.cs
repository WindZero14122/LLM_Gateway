using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Server;

/// <summary>
/// Infers capability requirements from OpenAI Chat Completions JSON requests so
/// direct chat routing and cross-protocol race relays share the same rules.
/// </summary>
internal static class OpenAiCapabilityDetector
{
    public static CapabilityRequirements DetectFromChatRequest(string chatJson)
    {
        using var document = JsonDocument.Parse(chatJson);
        return DetectFromChatRequest(document.RootElement);
    }

    public static CapabilityRequirements DetectFromChatRequest(JsonElement root)
    {
        var required = new HashSet<Capability>();
        if (root.TryGetProperty("tools", out var tools) &&
            tools.ValueKind == JsonValueKind.Array &&
            tools.GetArrayLength() > 0)
        {
            required.Add(Capability.ToolCalling);
        }

        if (root.TryGetProperty("response_format", out var responseFormat) &&
            responseFormat.ValueKind == JsonValueKind.Object &&
            responseFormat.TryGetProperty("type", out var responseType) &&
            responseType.GetString() is "json_schema")
        {
            required.Add(Capability.StructuredOutput);
        }

        if (root.TryGetProperty("messages", out var messages))
        {
            if (ContainsMediaContent(messages, "image_url", "input_image"))
            {
                required.Add(Capability.Vision);
            }

            if (ContainsMediaContent(messages, "video_url", "input_video"))
            {
                required.Add(Capability.Video);
            }
        }

        return new CapabilityRequirements(required);
    }

    private static bool ContainsMediaContent(JsonElement messages, string chatType, string responsesType)
    {
        if (messages.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var message in messages.EnumerateArray())
        {
            if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object &&
                    part.TryGetProperty("type", out var type) &&
                    type.ValueKind == JsonValueKind.String &&
                    (type.GetString() == chatType || type.GetString() == responsesType))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
