using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core.Antigravity;

namespace LLMGateway.Providers.Antigravity;

/// <summary>Pure JSON translation from OpenAI Chat Completions to the Cloud Code Assist envelope.</summary>
public static class AntigravityRequestAdapter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string ChatCompletionsToAntigravity(
        string rawJson,
        string? project,
        string? requestId = null)
    {
        using var document = ParseObject(rawJson, "The Chat Completions request must be a JSON object.");
        var root = document.RootElement;
        var model = RequiredString(root, "model");
        var argonLevel = ResolveArgonLevel(model, ReadString(root, "reasoning_effort"));
        if (argonLevel is not null) model = "gemini-4-argon-" + argonLevel;
        var isGeminiModel = AntigravityModelFamily.FromModelId(model) == AntigravityModelFamily.Gemini;
        if (!root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
        {
            throw InvalidRequest("messages must be an array.", "messages");
        }

        var systemParts = new JsonArray();
        var contents = new JsonArray();
        var toolNames = CollectToolCallNames(messages);
        foreach (var message in messages.EnumerateArray())
        {
            if (message.ValueKind != JsonValueKind.Object)
            {
                throw InvalidRequest("Each message must be an object.", "messages");
            }

            var role = RequiredString(message, "role");
            var parts = role == "tool" ? new JsonArray() : ConvertContent(message, isGeminiModel);
            if (role is "system" or "developer")
            {
                foreach (var part in parts)
                {
                    systemParts.Add(part?.DeepClone());
                }
                continue;
            }

            var googleRole = role switch
            {
                "user" => "user",
                "assistant" => "model",
                "tool" => "user",
                _ => throw InvalidRequest("Only system, developer, user, assistant, and tool roles are supported.", "messages.role")
            };

            if (role == "tool")
            {
                var callId = ReadString(message, "tool_call_id");
                var name = ReadString(message, "name") ?? (callId is not null && toolNames.TryGetValue(callId, out var found) ? found : null);
                if (string.IsNullOrWhiteSpace(name))
                {
                    throw InvalidRequest("A tool result must identify its function name or tool_call_id.", "messages.tool_call_id");
                }

                parts.Add(new JsonObject
                {
                    ["functionResponse"] = new JsonObject
                    {
                        ["name"] = name,
                        ["response"] = new JsonObject { ["content"] = ReadContentAsText(message) }
                    }
                });
            }

            contents.Add(new JsonObject
            {
                ["role"] = googleRole,
                ["parts"] = parts
            });
        }

        var request = new JsonObject { ["contents"] = contents };
        if (systemParts.Count > 0)
        {
            request["systemInstruction"] = new JsonObject { ["role"] = "user", ["parts"] = systemParts };
        }

        var generationConfig = new JsonObject();
        Copy(root, generationConfig, "temperature", "temperature");
        Copy(root, generationConfig, "top_p", "topP");
        if (root.TryGetProperty("response_format", out var responseFormat) &&
            responseFormat.ValueKind == JsonValueKind.Object &&
            ReadString(responseFormat, "type") == "json_object" &&
            AntigravityModelFamily.FromModelId(model) == AntigravityModelFamily.Gemini)
        {
            generationConfig["responseMimeType"] = "application/json";
        }
        if (root.TryGetProperty("max_completion_tokens", out var completionTokens))
        {
            generationConfig["maxOutputTokens"] = JsonNode.Parse(completionTokens.GetRawText());
        }
        else
        {
            Copy(root, generationConfig, "max_tokens", "maxOutputTokens");
        }

        if (argonLevel is not null)
        {
            generationConfig["maxOutputTokens"] ??= JsonValue.Create(65536);
            generationConfig["thinkingConfig"] = new JsonObject
            {
                ["includeThoughts"] = true,
                ["thinkingLevel"] = argonLevel.ToUpperInvariant()
            };
        }

        if (root.TryGetProperty("stop", out var stop))
        {
            if (stop.ValueKind == JsonValueKind.Array)
            {
                generationConfig["stopSequences"] = JsonNode.Parse(stop.GetRawText());
            }
            else if (stop.ValueKind == JsonValueKind.String)
            {
                generationConfig["stopSequences"] = new JsonArray(JsonValue.Create(stop.GetString()));
            }
            else
            {
                throw InvalidRequest("stop must be a string or an array of strings.", "stop");
            }
        }
        if (generationConfig.Count > 0)
        {
            request["generationConfig"] = generationConfig;
        }

        var toolConfig = ConvertToolChoice(root);
        if (toolConfig is not null)
        {
            request["toolConfig"] = toolConfig;
        }

        if (root.TryGetProperty("tools", out var tools))
        {
            request["tools"] = ConvertTools(tools, model);
        }

        // CPA's Antigravity executor sends Claude through VALIDATED tool mode,
        // including requests without declared tools. The regular Gemini modes
        // are rejected by Claude-backed models on this endpoint.
        if (model.Contains("claude", StringComparison.OrdinalIgnoreCase))
        {
            request["toolConfig"] ??= new JsonObject();
            ((JsonObject)request["toolConfig"]!)["functionCallingConfig"] ??= new JsonObject();
            ((JsonObject)((JsonObject)request["toolConfig"]!)["functionCallingConfig"]!)["mode"] = "VALIDATED";
        }

        var isClaude = model.Contains("claude", StringComparison.OrdinalIgnoreCase);
        var isNonGemini = isClaude || model.Contains("gpt-", StringComparison.OrdinalIgnoreCase);
        var labels = new JsonObject
        {
            ["last_step_index"] = "1",
            ["trajectory_id"] = Guid.NewGuid().ToString("D"),
            ["used_claude"] = isClaude ? "true" : "false",
            ["used_claude_conservative"] = isClaude ? "true" : "false",
            ["used_non_gemini_model"] = isNonGemini ? "true" : "false"
        };
        var modelEnum = GetModelEnum(model);
        if (modelEnum is not null)
        {
            labels["model_enum"] = modelEnum;
        }
        request["labels"] = labels;
        request["sessionId"] = ResolveSessionId(root, messages);

        var orderedRequest = new JsonObject();
        string[] order = ["contents", "systemInstruction", "tools", "toolConfig", "labels", "generationConfig", "sessionId"];
        foreach (var key in order)
        {
            if (request.TryGetPropertyValue(key, out var node) && node is not null)
            {
                orderedRequest[key] = node.DeepClone();
            }
        }
        foreach (var (key, value) in request)
        {
            if (!order.Contains(key) && value is not null)
            {
                orderedRequest[key] = value.DeepClone();
            }
        }

        var isImageGeneration = model.Contains("image", StringComparison.OrdinalIgnoreCase);
        var isPlaceholderProject = string.IsNullOrWhiteSpace(project) ||
            string.Equals(project, "inductive-dreamer-qrkws", StringComparison.OrdinalIgnoreCase);

        var envelope = new JsonObject
        {
            ["model"] = model,
            ["userAgent"] = "antigravity",
            ["requestId"] = string.IsNullOrWhiteSpace(requestId) ? "agent-" + Guid.NewGuid().ToString("D") : requestId,
            ["requestType"] = isImageGeneration ? "image_gen" : "agent"
        };
        if (!isPlaceholderProject)
        {
            envelope["project"] = project;
        }
        envelope["request"] = orderedRequest;
        return envelope.ToJsonString(JsonOptions);
    }

    private static readonly Dictionary<string, string> ModelEnumMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gemini-4-argon-low"] = "MODEL_PLACEHOLDER_M419",
        ["gemini-4-argon-medium"] = "MODEL_PLACEHOLDER_M418",
        ["gemini-4-argon-high"] = "MODEL_PLACEHOLDER_M417",
        ["gemini-4-argon"] = "MODEL_PLACEHOLDER_M418",
        ["gemini-3.8-flash-low"] = "MODEL_PLACEHOLDER_M320",
        ["gemini-3.8-flash-medium"] = "MODEL_PLACEHOLDER_M319",
        ["gemini-3.8-flash-high"] = "MODEL_PLACEHOLDER_M318",
        ["gemini-3.8-flash"] = "MODEL_PLACEHOLDER_M319",
        ["gemini-3.5-flash-low"] = "MODEL_PLACEHOLDER_M20",
        ["gemini-3.5-flash-extra-low"] = "MODEL_PLACEHOLDER_M187",
        ["gemini-3-flash-agent"] = "MODEL_PLACEHOLDER_M132",
        ["gemini-3.1-pro-low"] = "MODEL_PLACEHOLDER_M36",
        ["gemini-3.1-pro-high"] = "MODEL_PLACEHOLDER_M37",
        ["gemini-pro-agent"] = "MODEL_PLACEHOLDER_M16",
        ["claude-sonnet-4-6"] = "MODEL_PLACEHOLDER_M35",
        ["claude-opus-4-6-thinking"] = "MODEL_PLACEHOLDER_M26"
    };

    public static string? GetModelEnum(string model)
    {
        var normalized = model.ToLowerInvariant();
        if (normalized.StartsWith("antigravity-", StringComparison.Ordinal)) normalized = normalized[12..];
        return ModelEnumMap.TryGetValue(normalized, out var modelEnum) ? modelEnum : null;
    }

    public static bool IsArgonModel(string model) => ResolveArgonLevel(model, null) is not null;

    public static string? ResolveArgonLevel(string model, string? effort)
    {
        var normalized = model.ToLowerInvariant();
        if (normalized.StartsWith("antigravity-", StringComparison.Ordinal)) normalized = normalized[12..];
        const string family = "gemini-4-argon";
        if (normalized != family && normalized != family + "-low" && normalized != family + "-medium" && normalized != family + "-high") return null;
        if (normalized != family) return normalized[(family.Length + 1)..];
        if (effort is not null)
        {
            var level = effort.ToLowerInvariant();
            if (level is not ("low" or "medium" or "high")) throw InvalidRequest("Gemini 4 Argon supports low, medium, or high reasoning effort.", "reasoning_effort");
            return level;
        }
        return normalized == family ? "medium" : normalized[(family.Length + 1)..];
    }

    private static JsonObject? ConvertToolChoice(JsonElement root)
    {
        if (!root.TryGetProperty("tool_choice", out var choice))
        {
            return null;
        }

        string? mode = choice.ValueKind == JsonValueKind.String ? choice.GetString() : null;
        string? functionName = null;
        if (choice.ValueKind == JsonValueKind.Object)
        {
            mode = ReadString(choice, "type");
            if (choice.TryGetProperty("function", out var function))
            {
                functionName = ReadString(function, "name");
            }
        }

        var functionCallingConfig = new JsonObject();
        if (!string.IsNullOrWhiteSpace(functionName))
        {
            functionCallingConfig["mode"] = "ANY";
            functionCallingConfig["allowedFunctionNames"] = new JsonArray(JsonValue.Create(functionName));
        }
        else
        {
            functionCallingConfig["mode"] = mode?.ToLowerInvariant() switch
            {
                "none" => "NONE",
                "required" or "any" => "ANY",
                "auto" or "function" => "AUTO",
                _ => throw InvalidRequest("tool_choice must be auto, none, required, or a function selector.", "tool_choice")
            };
        }

        return new JsonObject { ["functionCallingConfig"] = functionCallingConfig };
    }

    private static string ResolveSessionId(JsonElement root, JsonElement messages)
    {
        foreach (var key in new[] { "session_id", "sessionId", "conversation_id", "conversationId", "prompt_cache_key" })
        {
            if (ReadString(root, key) is { Length: > 0 } value)
            {
                return value;
            }
        }

        foreach (var message in messages.EnumerateArray())
        {
            if (ReadString(message, "role") != "user" || !message.TryGetProperty("content", out var content))
            {
                continue;
            }

            var firstText = content.ValueKind switch
            {
                JsonValueKind.String => content.GetString(),
                JsonValueKind.Array => content.EnumerateArray()
                    .Select(static part => part.ValueKind == JsonValueKind.Object &&
                        ReadString(part, "type") == "text" && part.TryGetProperty("text", out var text) &&
                        text.ValueKind == JsonValueKind.String ? text.GetString() : null)
                    .FirstOrDefault(static text => !string.IsNullOrWhiteSpace(text)),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(firstText))
            {
                var digest = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(firstText));
                var positive = BinaryPrimitives.ReadInt64BigEndian(digest.AsSpan(0, sizeof(long))) & long.MaxValue;
                return "-" + positive.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        return "-" + Random.Shared.NextInt64(1, long.MaxValue).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static JsonArray ConvertContent(JsonElement message, bool isGeminiModel)
    {
        var result = new JsonArray();
        if (message.TryGetProperty("content", out var content) && content.ValueKind != JsonValueKind.Null)
        {
            if (content.ValueKind == JsonValueKind.String)
            {
                result.Add(new JsonObject { ["text"] = content.GetString() });
            }
            else if (content.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object)
                    {
                        throw InvalidRequest("Content parts must be objects.", "messages.content");
                    }

                    var type = ReadString(part, "type");
                    if (type == "text" && part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                    {
                        result.Add(new JsonObject { ["text"] = text.GetString() });
                    }
                    else if (type == "image_url")
                    {
                        result.Add(ConvertImage(part));
                    }
                    else if (type == "video_url")
                    {
                        if (!isGeminiModel)
                        {
                            throw InvalidRequest("Video input is only enabled for Gemini models.", "messages.content.type");
                        }
                        result.Add(ConvertVideo(part));
                    }
                    else
                    {
                        throw InvalidRequest("Only text, image_url, and video_url content parts are supported.", "messages.content.type");
                    }
                }
            }
            else
            {
                throw InvalidRequest("Message content must be a string, an array, or null.", "messages.content");
            }
        }

        if (ReadString(message, "role") == "assistant" && message.TryGetProperty("tool_calls", out var calls))
        {
            if (calls.ValueKind != JsonValueKind.Array)
            {
                throw InvalidRequest("tool_calls must be an array.", "messages.tool_calls");
            }

            foreach (var call in calls.EnumerateArray())
            {
                if (!call.TryGetProperty("function", out var function) || function.ValueKind != JsonValueKind.Object)
                {
                    throw InvalidRequest("Each tool call must contain a function object.", "messages.tool_calls");
                }

                var name = RequiredString(function, "name");
                var arguments = ReadString(function, "arguments") ?? "{}";
                JsonNode? args;
                try
                {
                    args = JsonNode.Parse(arguments);
                }
                catch (JsonException)
                {
                    // Gemini functionCall.args is an object; preserve malformed or non-object
                    // argument text safely as a string rather than losing the call.
                    args = JsonValue.Create(arguments);
                }

                var functionCall = new JsonObject { ["name"] = name, ["args"] = args };
                var functionCallPart = new JsonObject { ["functionCall"] = functionCall };
                if (ReadThoughtSignature(call) is { Length: > 0 } thoughtSignature)
                {
                    if (ReadString(call, "id") is { Length: > 0 } callId)
                    {
                        functionCall["id"] = callId;
                    }
                    functionCallPart["thoughtSignature"] = thoughtSignature;
                }

                result.Add(functionCallPart);
            }
        }

        return result;
    }

    private static string? ReadThoughtSignature(JsonElement toolCall)
    {
        if (!toolCall.TryGetProperty("extra_content", out var extraContent) ||
            extraContent.ValueKind != JsonValueKind.Object ||
            !extraContent.TryGetProperty("google", out var google) ||
            google.ValueKind != JsonValueKind.Object ||
            !google.TryGetProperty("thought_signature", out var signature) ||
            signature.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return signature.GetString();
    }

    private static JsonObject ConvertVideo(JsonElement part)
    {
        const string parameter = "messages.content.video_url";
        foreach (var property in part.EnumerateObject())
        {
            if (property.Name is not ("type" or "video_url"))
            {
                throw InvalidRequest("Unsupported video content field.", parameter);
            }
        }

        if (!part.TryGetProperty("video_url", out var video) ||
            video.ValueKind is not (JsonValueKind.String or JsonValueKind.Object))
        {
            throw InvalidRequest("video_url must be a URL string or an object containing url.", parameter);
        }

        string? declaredMime = null;
        if (video.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in video.EnumerateObject())
            {
                if (property.Name is not ("url" or "mime_type"))
                {
                    throw InvalidRequest("Unsupported video_url field.", parameter);
                }
            }
            if (video.TryGetProperty("mime_type", out var mime))
            {
                declaredMime = mime.ValueKind == JsonValueKind.String ? mime.GetString() : null;
                if (!IsVideoMimeType(declaredMime))
                {
                    throw InvalidRequest("mime_type must be a video MIME type.", parameter + ".mime_type");
                }
            }
        }

        var url = video.ValueKind == JsonValueKind.String ? video.GetString() : ReadString(video, "url");
        if (string.IsNullOrWhiteSpace(url))
        {
            throw InvalidRequest("video_url.url must be a non-empty string.", parameter + ".url");
        }

        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = url.IndexOf(',');
            var semicolon = url.IndexOf(';');
            if (semicolon < 0 || comma <= semicolon ||
                !url.AsSpan(semicolon, comma - semicolon).Equals(";base64", StringComparison.OrdinalIgnoreCase))
            {
                throw InvalidRequest("Only base64-encoded video data URLs are supported.", parameter + ".url");
            }

            var mimeType = url[5..semicolon];
            var data = url.AsSpan(comma + 1);
            if (!IsVideoMimeType(mimeType) || data.IsEmpty ||
                !System.Buffers.Text.Base64.IsValid(data) ||
                (declaredMime is not null && !declaredMime.Equals(mimeType, StringComparison.OrdinalIgnoreCase)))
            {
                throw InvalidRequest("The video data URL must contain a matching video MIME type and valid base64 data.", parameter + ".url");
            }

            return new JsonObject
            {
                ["inlineData"] = new JsonObject { ["mimeType"] = mimeType, ["data"] = data.ToString() }
            };
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(uri.UserInfo) || string.IsNullOrEmpty(uri.Host))
        {
            throw InvalidRequest("video_url must be an HTTP(S) URL or base64 video data URL.", parameter + ".url");
        }

        // Extension inference is limited to known formats. An opaque URL needs an
        // explicit MIME type; silently assuming MP4 can misrepresent its contents.
        var resolvedMime = declaredMime ?? Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
        {
            ".mp4" or ".m4v" => "video/mp4",
            ".webm" => "video/webm",
            ".mov" => "video/quicktime",
            ".mpeg" or ".mpg" => "video/mpeg",
            ".avi" => "video/x-msvideo",
            ".wmv" => "video/x-ms-wmv",
            ".flv" => "video/x-flv",
            ".3gp" or ".3gpp" => "video/3gpp",
            _ => throw InvalidRequest("Video URLs without a recognized extension require mime_type.", parameter + ".mime_type")
        };
        return new JsonObject
        {
            ["fileData"] = new JsonObject { ["mimeType"] = resolvedMime, ["fileUri"] = uri.AbsoluteUri }
        };
    }

    private static bool IsVideoMimeType(string? value) =>
        value is { Length: > 6 } && value.StartsWith("video/", StringComparison.OrdinalIgnoreCase) &&
        value.AsSpan(6).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789!#$&^_.+-".AsSpan()) < 0;

    private static JsonObject ConvertImage(JsonElement part)
    {
        if (!part.TryGetProperty("image_url", out var image))
        {
            throw InvalidRequest("image_url content must include image_url.", "messages.content.image_url");
        }

        var url = image.ValueKind == JsonValueKind.String ? image.GetString() : ReadString(image, "url");
        if (string.IsNullOrWhiteSpace(url))
        {
            throw InvalidRequest("image_url.url must be a non-empty string.", "messages.content.image_url.url");
        }

        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = url.IndexOf(',');
            var semicolon = url.IndexOf(';');
            if (comma < 0 || semicolon < 0 || semicolon > comma || !url.AsSpan(semicolon, comma - semicolon).Contains("base64", StringComparison.OrdinalIgnoreCase))
            {
                throw InvalidRequest("Only base64-encoded image data URLs are supported.", "messages.content.image_url.url");
            }

            var mimeType = url[5..semicolon];
            if (!mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                throw InvalidRequest("The data URL must contain an image MIME type.", "messages.content.image_url.url");
            }

            return new JsonObject
            {
                ["inlineData"] = new JsonObject
                {
                    ["mimeType"] = mimeType,
                    ["data"] = url[(comma + 1)..]
                }
            };
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
        {
            var mimeType = image.ValueKind == JsonValueKind.Object ? ReadString(image, "mime_type") : null;
            return new JsonObject
            {
                ["fileData"] = new JsonObject
                {
                    ["mimeType"] = mimeType ?? "image/jpeg",
                    ["fileUri"] = uri.AbsoluteUri
                }
            };
        }

        throw InvalidRequest("image_url must be an HTTP(S) URL or base64 image data URL.", "messages.content.image_url.url");
    }

    private static JsonArray ConvertTools(JsonElement tools, string model)
    {
        if (tools.ValueKind != JsonValueKind.Array)
        {
            throw InvalidRequest("tools must be an array.", "tools");
        }

        var functionDeclarations = new JsonArray();
        var usesJsonSchema = AntigravityModelFamily.FromModelId(model) == AntigravityModelFamily.Gemini;
        var toolDeclarations = tools.EnumerateArray().ToArray();
        for (var index = 0; index < toolDeclarations.Length; index++)
        {
            var tool = toolDeclarations[index];
            if (ReadString(tool, "type") != "function" || !tool.TryGetProperty("function", out var function) || function.ValueKind != JsonValueKind.Object)
            {
                throw InvalidRequest("Only OpenAI function tools are supported.", "tools");
            }

            var declaration = new JsonObject { ["name"] = RequiredString(function, "name") };
            Copy(function, declaration, "description", "description");
            if (function.TryGetProperty("parameters", out var parameters))
            {
                if (usesJsonSchema)
                {
                    if (parameters.ValueKind != JsonValueKind.Object)
                    {
                        throw InvalidRequest(
                            $"Gemini tool parameters at index {index} must be a JSON object.",
                            $"tools[{index}].function.parameters");
                    }

                    declaration["parametersJsonSchema"] = JsonNode.Parse(parameters.GetRawText());
                }
                else
                {
                    declaration["parameters"] = JsonNode.Parse(parameters.GetRawText());
                }
            }
            functionDeclarations.Add(declaration);
        }

        return new JsonArray { new JsonObject { ["functionDeclarations"] = functionDeclarations } };
    }

    private static Dictionary<string, string> CollectToolCallNames(JsonElement messages)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in messages.EnumerateArray())
        {
            if (!message.TryGetProperty("tool_calls", out var calls) || calls.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            foreach (var call in calls.EnumerateArray())
            {
                var id = ReadString(call, "id");
                var name = call.TryGetProperty("function", out var function) ? ReadString(function, "name") : null;
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name)) result[id] = name;
            }
        }
        return result;
    }

    private static string ReadContentAsText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content) || content.ValueKind == JsonValueKind.Null) return string.Empty;
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? string.Empty;
        return content.GetRawText();
    }

    private static JsonDocument ParseObject(string json, string message)
    {
        try
        {
            var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
            document.Dispose();
            throw InvalidRequest(message, null);
        }
        catch (JsonException)
        {
            throw InvalidRequest("The request contains malformed JSON.", null);
        }
    }

    private static string RequiredString(JsonElement element, string property)
        => ReadString(element, property) is { Length: > 0 } value
            ? value
            : throw InvalidRequest($"{property} must be a non-empty string.", property);

    private static string? ReadString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static void Copy(JsonElement source, JsonObject target, string sourceName, string targetName)
    {
        if (source.TryGetProperty(sourceName, out var value)) target[targetName] = JsonNode.Parse(value.GetRawText());
    }

    private static AntigravityProtocolException InvalidRequest(string message, string? parameter)
        => new("invalid_request_error", message, parameter);
}

/// <summary>A sanitized error raised when an Antigravity protocol payload cannot be translated.</summary>
public sealed class AntigravityProtocolException : InvalidOperationException
{
    public AntigravityProtocolException(string code, string message, string? parameter = null) : base(message)
    {
        Code = code;
        Parameter = parameter;
    }

    public string Code { get; }
    public string? Parameter { get; }
}
