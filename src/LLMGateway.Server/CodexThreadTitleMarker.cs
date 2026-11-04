using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;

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

    internal enum MarkResult
    {
        Marked,
        AlreadyMarked,
        NotTitleRequest,
        MetadataConflict,
        MissingCompletedTitleItem,
        ConflictingTitleText,
        InvalidTitleJson,
        UpstreamNotCompleted
    }

    internal enum MetadataSource
    {
        None,
        Body,
        Header,
        Both,
        Conflict
    }

    internal static bool IsThreadTitleRequest(string rawJson)
        => IsThreadTitleRequest(rawJson, requestMetadata: null);

    internal static bool IsThreadTitleRequest(string rawJson, string? requestMetadata)
        => ClassifyThreadTitleRequest(rawJson, requestMetadata) == MarkResult.Marked;

    private static bool TryReadThreadSource(string? metadataJson, out string? source)
    {
        source = null;
        if (string.IsNullOrWhiteSpace(metadataJson))
        {
            return false;
        }

        try
        {
            using var turnMetadata = JsonDocument.Parse(metadataJson);
            var turnRoot = turnMetadata.RootElement;
            if (turnRoot.ValueKind != JsonValueKind.Object ||
                !turnRoot.TryGetProperty("thread_source", out var sourceNode) ||
                sourceNode.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            source = sourceNode.GetString();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static MarkResult ClassifyThreadTitleRequest(string rawJson, string? requestMetadata)
        => ClassifyThreadTitleRequest(rawJson, requestMetadata, out _);

    internal static MarkResult ClassifyThreadTitleRequest(
        string rawJson,
        string? requestMetadata,
        out MetadataSource metadataSource)
    {
        metadataSource = MetadataSource.None;
        string? bodySource = null;
        string? headerSource = null;
        try
        {
            using var document = JsonDocument.Parse(rawJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("client_metadata", out var metadata) &&
                metadata.ValueKind == JsonValueKind.Object &&
                metadata.TryGetProperty(TurnMetadataKey, out var encodedMetadata) &&
                encodedMetadata.ValueKind == JsonValueKind.String)
            {
                TryReadThreadSource(encodedMetadata.GetString(), out bodySource);
            }
        }
        catch (JsonException)
        {
            return MarkResult.InvalidTitleJson;
        }

        var bodyPresent = bodySource is not null;
        var headerPresent = TryReadThreadSource(requestMetadata, out headerSource);
        if (bodySource is not null && headerSource is not null &&
            !string.Equals(bodySource, headerSource, StringComparison.Ordinal))
        {
            metadataSource = MetadataSource.Conflict;
            return MarkResult.MetadataConflict;
        }

        metadataSource = (bodyPresent, headerPresent) switch
        {
            (true, true) => MetadataSource.Both,
            (true, false) => MetadataSource.Body,
            (false, true) => MetadataSource.Header,
            _ => MetadataSource.None
        };

        return string.Equals(bodySource, ThreadTitleSource, StringComparison.Ordinal) ||
               string.Equals(headerSource, ThreadTitleSource, StringComparison.Ordinal)
            ? MarkResult.Marked
            : MarkResult.NotTitleRequest;
    }

    internal static bool SupportsQuotaFallback(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("text", out var text) ||
                !text.TryGetProperty("format", out var format) ||
                !format.TryGetProperty("schema", out var schema)) return false;
            if (format.GetProperty("type").GetString() != "json_schema" ||
                schema.GetProperty("type").GetString() != "object") return false;
            var properties = schema.GetProperty("properties");
            foreach (var field in new[] { "title", "description" })
            {
                if (!properties.TryGetProperty(field, out var property) ||
                    property.GetProperty("type").GetString() != "string") return false;
                // Support only the observed string constraints; do not claim arbitrary schema compliance.
                foreach (var constraint in property.EnumerateObject())
                    if (constraint.Name is not ("type" or "minLength" or "maxLength" or "description" or "title")) return false;
                var length = field == "title" ? "G:新会话".Length : "新建会话".Length;
                if (property.TryGetProperty("minLength", out var min) && min.GetInt32() > length) return false;
                if (property.TryGetProperty("maxLength", out var max) && max.GetInt32() < length) return false;
            }
            if (schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
            foreach (var constraint in schema.EnumerateObject())
                if (constraint.Name is not ("type" or "properties" or "required" or "additionalProperties" or "$schema" or "description" or "title")) return false;
            if (schema.TryGetProperty("required", out var required))
                foreach (var field in required.EnumerateArray())
                    if (field.GetString() is not ("title" or "description")) return false;
            return true;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException) { return false; }
    }

    internal static string CreateFallbackResponse(bool streaming, string modelId = CodexInternalModels.CurrentThreadTitle)
    {
        const string titleText = "{\"title\":\"新会话\",\"description\":\"新建会话\"}";
        var responseId = "resp_title_" + Guid.NewGuid().ToString("N");
        var itemId = "msg_title_" + Guid.NewGuid().ToString("N");
        var part = new JsonObject
        {
            ["type"] = "output_text",
            ["text"] = titleText
        };
        var message = new JsonObject
        {
            ["id"] = itemId,
            ["type"] = "message",
            ["role"] = "assistant",
            ["status"] = "completed",
            ["content"] = new JsonArray(part.DeepClone())
        };
        var response = new JsonObject
        {
            ["id"] = responseId,
            ["object"] = "response",
            ["created_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["model"] = modelId,
            ["status"] = "completed",
            ["output"] = new JsonArray(message.DeepClone())
        };

        if (!streaming)
        {
            return response.ToJsonString(SerializerOptions);
        }

        var inProgressMessage = message.DeepClone().AsObject();
        inProgressMessage["status"] = "in_progress";
        inProgressMessage["content"] = new JsonArray(new JsonObject
        {
            ["type"] = "output_text",
            ["text"] = string.Empty
        });
        var created = new JsonObject
        {
            ["type"] = "response.created",
            ["response"] = new JsonObject
            {
                ["id"] = responseId,
                ["object"] = "response",
                ["created_at"] = response["created_at"]!.DeepClone(),
                ["model"] = modelId,
                ["status"] = "in_progress",
                ["output"] = new JsonArray()
            }
        };
        var events = new[]
        {
            created,
            new JsonObject
            {
                ["type"] = "response.in_progress",
                ["response"] = new JsonObject
                {
                    ["id"] = responseId,
                    ["object"] = "response",
                    ["created_at"] = response["created_at"]!.DeepClone(),
                    ["model"] = modelId,
                    ["status"] = "in_progress",
                    ["output"] = new JsonArray()
                }
            },
            new JsonObject
            {
                ["type"] = "response.output_item.added",
                ["output_index"] = 0,
                ["item"] = inProgressMessage
            },
            new JsonObject
            {
                ["type"] = "response.content_part.added",
                ["item_id"] = itemId,
                ["output_index"] = 0,
                ["content_index"] = 0,
                ["part"] = new JsonObject { ["type"] = "output_text", ["text"] = string.Empty }
            },
            new JsonObject
            {
                ["type"] = "response.output_text.delta",
                ["item_id"] = itemId,
                ["output_index"] = 0,
                ["content_index"] = 0,
                ["delta"] = titleText
            },
            new JsonObject
            {
                ["type"] = "response.output_text.done",
                ["item_id"] = itemId,
                ["output_index"] = 0,
                ["content_index"] = 0,
                ["text"] = titleText
            },
            new JsonObject
            {
                ["type"] = "response.content_part.done",
                ["item_id"] = itemId,
                ["output_index"] = 0,
                ["content_index"] = 0,
                ["part"] = new JsonObject { ["type"] = "output_text", ["text"] = titleText }
            },
            new JsonObject
            {
                ["type"] = "response.output_item.done",
                ["output_index"] = 0,
                ["item"] = message.DeepClone()
            },
            new JsonObject
            {
                ["type"] = "response.completed",
                ["response"] = response.DeepClone()
            }
        };

        return string.Concat(events.Select(static item => "data: " + item.ToJsonString(SerializerOptions) + "\n\n")) + "data: [DONE]\n\n";
    }

    internal static bool TryMarkJson(string responseJson, out string markedJson)
    {
        var result = TryMarkJsonWithResult(responseJson, out markedJson);
        return result == MarkResult.Marked;
    }

    internal static MarkResult TryMarkJsonWithResult(string responseJson, out string markedJson)
    {
        markedJson = responseJson;
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            return MarkResult.InvalidTitleJson;
        }

        try
        {
            if (JsonNode.Parse(responseJson) is not JsonObject root)
            {
                return MarkResult.InvalidTitleJson;
            }

            if (root["status"] is JsonValue statusNode &&
                statusNode.TryGetValue<string>(out var status) &&
                !string.Equals(status, "completed", StringComparison.Ordinal))
            {
                return MarkResult.UpstreamNotCompleted;
            }

            if (!TryFindSingleAssistantText(root, out var textNode))
            {
                return MarkResult.MissingCompletedTitleItem;
            }

            var titleResult = TryMarkSerializedTitleWithResult(textNode.GetValue<string>(), out var markedText);
            if (titleResult != MarkResult.Marked)
            {
                return titleResult;
            }

            textNode.ReplaceWith(markedText);
            markedJson = root.ToJsonString(SerializerOptions);
            return MarkResult.Marked;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            return MarkResult.InvalidTitleJson;
        }
    }

    /// <summary>
    /// Rewrites the downstream SSE stream only when Codex's final output item
    /// contains one valid title JSON document. Intermediate deltas are reflowed
    /// from that final text so clients never observe two different titles.
    /// </summary>
    internal static bool TryMarkStream(string responseStream, out string markedStream)
    {
        var result = TryMarkStreamWithResult(responseStream, out markedStream);
        return result == MarkResult.Marked;
    }

    internal static MarkResult TryMarkStreamWithResult(string responseStream, out string markedStream)
    {
        markedStream = responseStream;
        if (string.IsNullOrWhiteSpace(responseStream))
        {
            return MarkResult.InvalidTitleJson;
        }

        var payloads = new List<ParsedSseEvent>();
        IReadOnlyList<SseBlock> blocks;
        try
        {
            blocks = ParseSseBlocks(responseStream);
            for (var blockIndex = 0; blockIndex < blocks.Count; blockIndex++)
            {
                if (!TryReadSseData(blocks[blockIndex], out var data) || data == "[DONE]")
                {
                    continue;
                }

                if (JsonNode.Parse(data) is not JsonObject payload ||
                    payload["type"] is not JsonValue typeNode ||
                    !typeNode.TryGetValue<string>(out var type))
                {
                    throw new JsonException("An SSE data block must contain a Responses event object.");
                }

                payloads.Add(new ParsedSseEvent(blockIndex, type, payload));
            }

            var terminalIndex = payloads.FindLastIndex(static item => item.Type == "response.completed");
            if (terminalIndex < 0 ||
                payloads[terminalIndex].Payload["response"] is not JsonObject terminalResponse)
            {
                return MarkResult.UpstreamNotCompleted;
            }

            if (terminalResponse["status"] is JsonValue terminalStatus &&
                terminalStatus.TryGetValue<string>(out var status) &&
                !string.Equals(status, "completed", StringComparison.Ordinal))
            {
                return MarkResult.UpstreamNotCompleted;
            }

            var completedMessages = payloads
                .Select((item, index) => (item, index))
                .Where(entry => entry.item.Type == "response.output_item.done" &&
                                entry.item.Payload["item"] is JsonObject message &&
                                IsCompletedAssistantMessage(message))
                .ToArray();
            if (completedMessages.Length == 0)
            {
                return MarkResult.MissingCompletedTitleItem;
            }

            if (completedMessages.Length != 1)
            {
                return MarkResult.InvalidTitleJson;
            }

            var outputItemIndex = completedMessages[0].index;
            var finalMessage = (JsonObject)completedMessages[0].item.Payload["item"]!;
            if (!TryFindSingleAssistantTextInMessage(
                    finalMessage,
                    out var finalTextNode,
                    out var targetContentIndex))
            {
                return MarkResult.MissingCompletedTitleItem;
            }

            JsonNode? terminalTextNode = null;
            if (TryFindSingleAssistantText(terminalResponse, out var candidateTerminalText) &&
                !string.Equals(finalTextNode.GetValue<string>(), candidateTerminalText.GetValue<string>(), StringComparison.Ordinal))
            {
                return MarkResult.ConflictingTitleText;
            }
            else
            {
                terminalTextNode = candidateTerminalText;
            }

            var titleResult = TryMarkSerializedTitleWithResult(finalTextNode.GetValue<string>(), out var markedText);
            if (titleResult != MarkResult.Marked)
            {
                return titleResult;
            }

            finalTextNode.ReplaceWith(markedText);
            terminalTextNode?.ReplaceWith(markedText);
            payloads[completedMessages[0].index].Changed = true;
            if (terminalTextNode is not null)
            {
                payloads[terminalIndex].Changed = true;
            }

            var seenDelta = false;
            var targetOutputIndex = TryGetNonNegativeInt32(finalMessage["output_index"] is JsonValue outputIndexNode &&
                outputIndexNode.TryGetValue<int>(out var completedOutputIndex)
                ? completedOutputIndex
                : completedMessages[0].item.Payload["output_index"] is JsonValue eventOutputIndexNode &&
                  eventOutputIndexNode.TryGetValue<int>(out var completedEventOutputIndex)
                    ? completedEventOutputIndex
                    : null);
            for (var index = 0; index < payloads.Count; index++)
            {
                var streamEvent = payloads[index];
                var payload = streamEvent.Payload;
                if (streamEvent.Type == "response.output_text.delta" && payload["delta"] is JsonValue delta &&
                    IsTargetEvent(payload, finalMessage, targetOutputIndex, targetContentIndex))
                {
                    if (!seenDelta)
                    {
                        delta.ReplaceWith(markedText);
                    }
                    else
                    {
                        delta.ReplaceWith(string.Empty);
                    }
                    seenDelta = true;
                    streamEvent.Changed = true;
                }
                else if (streamEvent.Type == "response.output_text.done" && payload["text"] is JsonValue done &&
                         IsTargetEvent(payload, finalMessage, targetOutputIndex, targetContentIndex))
                {
                    done.ReplaceWith(markedText);
                    streamEvent.Changed = true;
                }
                else if (streamEvent.Type == "response.content_part.done" &&
                         payload["part"] is JsonObject part &&
                         string.Equals(part["type"]?.GetValue<string>(), "output_text", StringComparison.Ordinal) &&
                         part["text"] is JsonValue partText &&
                         IsTargetEvent(payload, finalMessage, targetOutputIndex, targetContentIndex))
                {
                    partText.ReplaceWith(markedText);
                    streamEvent.Changed = true;
                }
            }

            var changedEvents = payloads
                .Where(static item => item.Changed)
                .ToDictionary(static item => item.BlockIndex);
            var builder = new StringBuilder(responseStream.Length + Prefix.Length + 32);
            for (var blockIndex = 0; blockIndex < blocks.Count; blockIndex++)
            {
                if (changedEvents.TryGetValue(blockIndex, out var changedEvent))
                {
                    builder.Append(RenderSseBlock(
                        blocks[blockIndex],
                        changedEvent.Payload.ToJsonString(SerializerOptions)));
                }
                else
                {
                    builder.Append(blocks[blockIndex].Raw);
                }
            }

            markedStream = builder.ToString();
            return MarkResult.Marked;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            return MarkResult.InvalidTitleJson;
        }
    }

    private static bool IsTargetEvent(
        JsonObject payload,
        JsonObject finalMessage,
        int? targetOutputIndex,
        int? targetContentIndex)
    {
        var hasItemId = payload["item_id"] is not null;
        var hasOutputIndex = payload["output_index"] is not null;
        var hasContentIndex = payload["content_index"] is not null;
        if (!hasItemId && !hasOutputIndex && !hasContentIndex)
        {
            // Compatible Responses servers may omit both identities. The title
            // candidate is accepted only when the stream has exactly one
            // completed assistant message, so these text events belong to it.
            return true;
        }

        if (hasItemId)
        {
            if (payload["item_id"] is not JsonValue itemIdNode ||
                !itemIdNode.TryGetValue<string>(out var eventItemId) ||
                finalMessage["id"] is not JsonValue finalIdNode ||
                !finalIdNode.TryGetValue<string>(out var finalId) ||
                !string.Equals(eventItemId, finalId, StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (hasOutputIndex)
        {
            if (payload["output_index"] is not JsonValue outputIndexNode ||
                !outputIndexNode.TryGetValue<int>(out var eventOutputIndex))
            {
                return false;
            }

            if (targetOutputIndex is { } expectedOutputIndex && eventOutputIndex != expectedOutputIndex)
            {
                return false;
            }
        }

        if (hasContentIndex)
        {
            if (payload["content_index"] is not JsonValue contentIndexNode ||
                !contentIndexNode.TryGetValue<int>(out var eventContentIndex))
            {
                return false;
            }

            if (targetContentIndex is { } expectedContentIndex && eventContentIndex != expectedContentIndex)
            {
                return false;
            }
        }

        return true;
    }

    private static int? TryGetNonNegativeInt32(int? value)
        => value is >= 0 ? value : null;

    private static bool IsCompletedAssistantMessage(JsonObject item)
        => string.Equals(item["type"]?.GetValue<string>(), "message", StringComparison.Ordinal) &&
           string.Equals(item["role"]?.GetValue<string>(), "assistant", StringComparison.Ordinal);

    internal static string DiagnosticResultCode(MarkResult result)
        => result switch
        {
            MarkResult.Marked => "marked",
            MarkResult.AlreadyMarked => "already_marked",
            MarkResult.NotTitleRequest => "not_title_request",
            MarkResult.MetadataConflict => "metadata_conflict",
            MarkResult.MissingCompletedTitleItem => "missing_completed_title_item",
            MarkResult.ConflictingTitleText => "conflicting_title_text",
            MarkResult.InvalidTitleJson => "invalid_title_json",
            MarkResult.UpstreamNotCompleted => "upstream_not_completed",
            _ => "invalid_title_json"
        };

    private static IReadOnlyList<SseBlock> ParseSseBlocks(string stream)
    {
        var lines = new List<SseLine>();
        for (var position = 0; position < stream.Length;)
        {
            var lineStart = position;
            while (position < stream.Length && stream[position] is not ('\r' or '\n'))
            {
                position++;
            }

            var text = stream[lineStart..position];
            var endingStart = position;
            if (position < stream.Length)
            {
                if (stream[position] == '\r' && position + 1 < stream.Length && stream[position + 1] == '\n')
                {
                    position += 2;
                }
                else
                {
                    position++;
                }
            }

            lines.Add(new SseLine(text, stream[endingStart..position]));
        }

        var blocks = new List<SseBlock>();
        var current = new List<SseLine>();
        foreach (var line in lines)
        {
            current.Add(line);
            if (line.Text.Length != 0)
            {
                continue;
            }

            blocks.Add(new SseBlock(string.Concat(current.Select(static item => item.Raw)), current));
            current = [];
        }

        if (current.Count > 0)
        {
            blocks.Add(new SseBlock(string.Concat(current.Select(static item => item.Raw)), current));
        }

        return blocks;
    }

    private static bool TryReadSseData(SseBlock block, out string data)
    {
        var dataLines = block.Lines
            .Where(static line => line.Text.StartsWith("data:", StringComparison.Ordinal))
            .Select(static line => line.Text["data:".Length..].TrimStart())
            .ToArray();
        if (dataLines.Length == 0)
        {
            data = string.Empty;
            return false;
        }

        data = string.Join('\n', dataLines);
        return true;
    }

    private static string RenderSseBlock(SseBlock block, string data)
    {
        var builder = new StringBuilder(block.Raw.Length + data.Length + 8);
        var dataWritten = false;
        foreach (var line in block.Lines)
        {
            if (!line.Text.StartsWith("data:", StringComparison.Ordinal))
            {
                builder.Append(line.Raw);
                continue;
            }

            if (dataWritten)
            {
                continue;
            }

            builder.Append("data: ").Append(data).Append(line.Ending);
            dataWritten = true;
        }

        return builder.ToString();
    }

    private sealed record SseLine(string Text, string Ending)
    {
        public string Raw => Text + Ending;
    }

    private sealed record SseBlock(string Raw, IReadOnlyList<SseLine> Lines);

    private sealed class ParsedSseEvent(int blockIndex, string type, JsonObject payload)
    {
        public int BlockIndex { get; } = blockIndex;
        public string Type { get; } = type;
        public JsonObject Payload { get; } = payload;
        public bool Changed { get; set; }
    }

    internal static bool TryMarkSerializedTitle(string serializedTitle, out string markedSerializedTitle)
    {
        var result = TryMarkSerializedTitleWithResult(serializedTitle, out markedSerializedTitle);
        return result == MarkResult.Marked;
    }

    internal static MarkResult TryMarkSerializedTitleWithResult(string serializedTitle, out string markedSerializedTitle)
    {
        markedSerializedTitle = serializedTitle;
        if (string.IsNullOrWhiteSpace(serializedTitle))
        {
            return MarkResult.InvalidTitleJson;
        }

        try
        {
            if (JsonNode.Parse(serializedTitle) is not JsonObject titleObject ||
                titleObject["title"] is not JsonValue titleValue ||
                !titleValue.TryGetValue<string>(out var title) ||
                !TryFindSingleTitleField(serializedTitle))
            {
                return MarkResult.InvalidTitleJson;
            }

            var titleResult = TryBuildMarkedTitleWithResult(title, out var markedTitle);
            if (titleResult != MarkResult.Marked)
            {
                return titleResult;
            }

            titleValue.ReplaceWith(markedTitle);
            markedSerializedTitle = titleObject.ToJsonString(SerializerOptions);
            return MarkResult.Marked;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            return MarkResult.InvalidTitleJson;
        }
    }

    private static bool TryFindSingleTitleField(string serializedTitle)
    {
        using var document = JsonDocument.Parse(serializedTitle);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var count = 0;
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.NameEquals("title") &&
                property.Value.ValueKind == JsonValueKind.String &&
                property.Value.GetString() is not null)
            {
                count++;
            }
        }

        return count == 1;
    }

    internal static bool TryBuildMarkedTitle(string title, out string markedTitle)
    {
        var result = TryBuildMarkedTitleWithResult(title, out markedTitle);
        return result == MarkResult.Marked;
    }

    internal static MarkResult TryBuildMarkedTitleWithResult(string title, out string markedTitle)
    {
        markedTitle = title;
        if (string.IsNullOrWhiteSpace(title))
        {
            return MarkResult.InvalidTitleJson;
        }

        var trimmed = title.TrimStart();
        if (trimmed.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return MarkResult.AlreadyMarked;
        }

        var available = MaxTitleCharacters - Prefix.Length;
        var content = trimmed.EnumerateRunes().Count() > available
            ? TruncateByScalarValues(trimmed, available)
            : trimmed;
        if (content.Length == 0)
        {
            return MarkResult.InvalidTitleJson;
        }

        markedTitle = Prefix + content;
        return MarkResult.Marked;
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

            if (!TryFindSingleAssistantTextInMessage(message, out var candidate, out _))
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

    private static bool TryFindSingleAssistantTextInMessage(
        JsonObject message,
        out JsonNode textNode,
        out int? contentIndex)
    {
        textNode = null!;
        contentIndex = null;
        if (!string.Equals(message["type"]?.GetValue<string>(), "message", StringComparison.Ordinal) ||
            !string.Equals(message["role"]?.GetValue<string>(), "assistant", StringComparison.Ordinal) ||
            message["content"] is not JsonArray content)
        {
            return false;
        }

        JsonNode? found = null;
        for (var index = 0; index < content.Count; index++)
        {
            var part = content[index];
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
            contentIndex = TryGetNonNegativeInt32(
                outputText["content_index"] is JsonValue contentIndexNode &&
                contentIndexNode.TryGetValue<int>(out var explicitContentIndex)
                    ? explicitContentIndex
                    : index);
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
