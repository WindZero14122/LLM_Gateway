using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Server;

/// <summary>
/// Adds the visible <c>G:</c> marker to the hidden title request Codex emits
/// for a newly created thread. Only the downstream Responses payload is
/// changed; the request sent upstream and ordinary conversation responses are
/// left untouched.
/// </summary>
internal static class CodexThreadTitleMarker
{
    internal const string Prefix = "G:";
    internal const int MaxTitleCharacters = 36;
    private const string TurnMetadataKey = "x-codex-turn-metadata";
    private const string ThreadTitleSource = "thread_title";
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static bool IsThreadTitleRequest(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(rawJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("client_metadata", out var metadata) ||
                metadata.ValueKind != JsonValueKind.Object ||
                !metadata.TryGetProperty(TurnMetadataKey, out var encodedMetadata) ||
                encodedMetadata.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var metadataJson = encodedMetadata.GetString();
            if (string.IsNullOrWhiteSpace(metadataJson))
            {
                return false;
            }

            using var turnMetadata = JsonDocument.Parse(metadataJson);
            var turnRoot = turnMetadata.RootElement;
            return turnRoot.ValueKind == JsonValueKind.Object &&
                   turnRoot.TryGetProperty("thread_source", out var source) &&
                   source.ValueKind == JsonValueKind.String &&
                   string.Equals(source.GetString(), ThreadTitleSource, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool TryMarkJson(string responseJson, out string markedJson)
    {
        markedJson = responseJson;
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            return false;
        }

        try
        {
            if (JsonNode.Parse(responseJson) is not JsonObject root ||
                !TryFindSingleAssistantText(root, out var textNode) ||
                !TryMarkSerializedTitle(textNode.GetValue<string>(), out var markedText))
            {
                return false;
            }

            textNode.ReplaceWith(markedText);
            markedJson = root.ToJsonString(SerializerOptions);
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Rewrites the downstream SSE stream only when Codex's final output item
    /// contains one valid title JSON document. Intermediate deltas are reflowed
    /// from that final text so clients never observe two different titles.
    /// </summary>
    internal static bool TryMarkStream(string responseStream, out string markedStream)
    {
        markedStream = responseStream;
        if (string.IsNullOrWhiteSpace(responseStream))
        {
            return false;
        }

        var payloads = new List<(string Type, JsonObject Payload)>();
        try
        {
            var dataLines = new List<string>();
            foreach (var line in responseStream.Split('\n'))
            {
                var trimmed = line.TrimEnd('\r');
                if (trimmed.Length == 0)
                {
                    AddStreamPayload(dataLines, payloads);
                    dataLines.Clear();
                    continue;
                }

                if (!trimmed.StartsWith("data:", StringComparison.Ordinal))
                {
                    continue;
                }

                var data = trimmed["data:".Length..].TrimStart();
                dataLines.Add(data);
            }
            AddStreamPayload(dataLines, payloads);

            var terminalIndex = payloads.FindLastIndex(static item =>
                item.Type is "response.completed" or "response.incomplete");
            if (terminalIndex < 0 ||
                payloads[terminalIndex].Payload["response"] is not JsonObject terminalResponse ||
                !TryFindSingleAssistantText(terminalResponse, out var terminalTextNode))
            {
                return false;
            }

            var outputItemIndex = payloads.FindLastIndex(static item =>
                item.Type == "response.output_item.done" &&
                item.Payload["item"] is JsonObject message &&
                string.Equals(message["type"]?.GetValue<string>(), "message", StringComparison.Ordinal));
            if (outputItemIndex < 0 ||
                payloads[outputItemIndex].Payload["item"] is not JsonObject finalMessage ||
                !TryFindSingleAssistantTextInMessage(finalMessage, out var finalTextNode) ||
                !string.Equals(finalTextNode.GetValue<string>(), terminalTextNode.GetValue<string>(), StringComparison.Ordinal))
            {
                return false;
            }

            if (!TryMarkSerializedTitle(finalTextNode.GetValue<string>(), out var markedText))
            {
                return false;
            }

            finalTextNode.ReplaceWith(markedText);
            terminalTextNode.ReplaceWith(markedText);

            var emittedDelta = false;
            for (var index = 0; index < payloads.Count; index++)
            {
                var (type, payload) = payloads[index];
                if (type == "response.output_text.delta" && payload["delta"] is JsonValue delta)
                {
                    delta.ReplaceWith(emittedDelta ? string.Empty : markedText);
                    emittedDelta = true;
                }
                else if (type == "response.output_text.done" && payload["text"] is JsonValue done)
                {
                    done.ReplaceWith(markedText);
                }
                else if (type == "response.content_part.done" &&
                         payload["part"] is JsonObject part &&
                         string.Equals(part["type"]?.GetValue<string>(), "output_text", StringComparison.Ordinal) &&
                         part["text"] is JsonValue partText)
                {
                    partText.ReplaceWith(markedText);
                }
            }

            var builder = new StringBuilder(responseStream.Length + Prefix.Length + 32);
            foreach (var (type, payload) in payloads)
            {
                builder.Append("event: ").Append(type).Append('\n');
                builder.Append("data: ").Append(payload.ToJsonString(SerializerOptions)).Append("\n\n");
            }

            markedStream = builder.ToString();
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    private static bool AddStreamPayload(List<string> dataLines, List<(string Type, JsonObject Payload)> payloads)
    {
        if (dataLines.Count == 0)
        {
            return true;
        }

        var data = string.Join('\n', dataLines);
        if (data == "[DONE]")
        {
            return true;
        }

        if (JsonNode.Parse(data) is not JsonObject payload ||
            payload["type"] is not JsonValue typeNode ||
            !typeNode.TryGetValue<string>(out var type))
        {
            throw new JsonException("An SSE data block must contain a Responses event object.");
        }

        payloads.Add((type, payload));
        return true;
    }

    internal static bool TryMarkSerializedTitle(string serializedTitle, out string markedSerializedTitle)
    {
        markedSerializedTitle = serializedTitle;
        if (string.IsNullOrWhiteSpace(serializedTitle))
        {
            return false;
        }

        try
        {
            if (JsonNode.Parse(serializedTitle) is not JsonObject titleObject ||
                titleObject["title"] is not JsonValue titleValue ||
                !titleValue.TryGetValue<string>(out var title) ||
                !TryBuildMarkedTitle(title, out var markedTitle))
            {
                return false;
            }

            titleValue.ReplaceWith(markedTitle);
            markedSerializedTitle = titleObject.ToJsonString(SerializerOptions);
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    internal static bool TryBuildMarkedTitle(string title, out string markedTitle)
    {
        markedTitle = title;
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var trimmed = title.TrimStart();
        if (trimmed.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var available = MaxTitleCharacters - Prefix.Length;
        var content = trimmed.EnumerateRunes().Count() > available
            ? TruncateByScalarValues(trimmed, available)
            : trimmed;
        if (content.Length == 0)
        {
            return false;
        }

        markedTitle = Prefix + content;
        return true;
    }

    private static bool TryFindSingleAssistantText(JsonObject root, out JsonNode textNode)
    {
        textNode = null!;
        if (root["output"] is not JsonArray output)
        {
            return false;
        }

        JsonNode? found = null;
        foreach (var item in output)
        {
            if (item is not JsonObject message)
            {
                continue;
            }

            if (!TryFindSingleAssistantTextInMessage(message, out var candidate))
            {
                continue;
            }

            if (found is not null)
            {
                textNode = null!;
                return false;
            }

            found = candidate;
        }

        if (found is null)
        {
            return false;
        }

        textNode = found;
        return true;
    }

    private static bool TryFindSingleAssistantTextInMessage(JsonObject message, out JsonNode textNode)
    {
        textNode = null!;
        if (!string.Equals(message["type"]?.GetValue<string>(), "message", StringComparison.Ordinal) ||
            !string.Equals(message["role"]?.GetValue<string>(), "assistant", StringComparison.Ordinal) ||
            message["content"] is not JsonArray content)
        {
            return false;
        }

        JsonNode? found = null;
        foreach (var part in content)
        {
            if (part is not JsonObject outputText ||
                !string.Equals(outputText["type"]?.GetValue<string>(), "output_text", StringComparison.Ordinal) ||
                outputText["text"] is not JsonValue text ||
                text.GetValueKind() != JsonValueKind.String)
            {
                continue;
            }

            if (found is not null)
            {
                return false;
            }

            found = text;
        }

        if (found is null)
        {
            return false;
        }

        textNode = found;
        return true;
    }

    private static string TruncateByScalarValues(string value, int maxLength)
    {
        var builder = new StringBuilder();
        var count = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (count >= maxLength)
            {
                break;
            }

            builder.Append(rune);
            count++;
        }

        return builder.ToString();
    }
}
