using System.Text.Json;

namespace LLMGateway.Core;

public sealed record MeaningfulOutputResult
{
    public OutputValidity Validity { get; }

    public bool IsMeaningful => Validity == OutputValidity.Meaningful;

    public OutputFormat Format { get; }

    public string Reason { get; }

    public MeaningfulOutputResult(OutputValidity validity, OutputFormat format, string reason)
    {
        Validity = validity;
        Format = format;
        Reason = DomainGuard.Required(reason, nameof(reason));
    }

    public static MeaningfulOutputResult Empty(OutputFormat format, string reason = "No meaningful output was found.")
        => new(OutputValidity.Empty, format, reason);

    public static MeaningfulOutputResult Meaningful(OutputFormat format, string reason = "Meaningful output was found.")
        => new(OutputValidity.Meaningful, format, reason);

    public static MeaningfulOutputResult Invalid(OutputFormat format, string reason)
        => new(OutputValidity.Invalid, format, reason);
}

public interface IMeaningfulOutputDetector
{
    bool IsMeaningful(string? output);

    bool IsMeaningful(string? output, OutputFormat format) => Detect(output, format).IsMeaningful;

    MeaningfulOutputResult Detect(string? output, OutputFormat format = OutputFormat.Auto);
}

/// <summary>
/// Detects actual generated content in plain text, JSON, and SSE chunks. Empty
/// choices, usage-only chunks, comments, and <c>[DONE]</c> are not output.
/// </summary>
public sealed class MeaningfulOutputDetector : IMeaningfulOutputDetector
{
    public bool IsMeaningful(string? output) => Detect(output).IsMeaningful;

    public MeaningfulOutputResult Detect(string? output, OutputFormat format = OutputFormat.Auto)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return MeaningfulOutputResult.Empty(format == OutputFormat.Auto ? OutputFormat.PlainText : format);
        }

        var trimmed = output.Trim();
        if (trimmed.Equals("[DONE]", StringComparison.OrdinalIgnoreCase))
        {
            return MeaningfulOutputResult.Empty(OutputFormat.PlainText, "The stream terminator is not output.");
        }

        var resolvedFormat = format == OutputFormat.Auto ? InferFormat(trimmed) : format;
        return resolvedFormat switch
        {
            OutputFormat.ServerSentEvents => DetectSse(output),
            OutputFormat.Json => DetectJson(output),
            _ => MeaningfulOutputResult.Meaningful(OutputFormat.PlainText)
        };
    }

    private static OutputFormat InferFormat(string output)
    {
        if (output.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || output.Contains("\ndata:", StringComparison.OrdinalIgnoreCase)
            || output.Contains("\r\ndata:", StringComparison.OrdinalIgnoreCase))
        {
            return OutputFormat.ServerSentEvents;
        }

        if (output.StartsWith("{", StringComparison.Ordinal) || output.StartsWith("[", StringComparison.Ordinal))
        {
            return OutputFormat.Json;
        }

        return OutputFormat.PlainText;
    }

    private MeaningfulOutputResult DetectSse(string output)
    {
        var sawData = false;
        var sawInvalidJson = false;
        foreach (var line in output.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith(":", StringComparison.Ordinal))
            {
                continue;
            }

            if (!trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            sawData = true;
            var payload = trimmed[5..].TrimStart();
            if (payload.Length == 0 || payload.Equals("[DONE]", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var result = Detect(payload, InferFormat(payload));
            if (result.IsMeaningful)
            {
                return MeaningfulOutputResult.Meaningful(OutputFormat.ServerSentEvents);
            }

            sawInvalidJson |= result.Validity == OutputValidity.Invalid;
        }

        if (sawInvalidJson)
        {
            return MeaningfulOutputResult.Invalid(OutputFormat.ServerSentEvents, "An SSE data payload was not valid JSON.");
        }

        return MeaningfulOutputResult.Empty(
            OutputFormat.ServerSentEvents,
            sawData ? "SSE data contained no meaningful content." : "No SSE data field was found.");
    }

    private static MeaningfulOutputResult DetectJson(string output)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            var state = InspectJson(document.RootElement);
            return state switch
            {
                JsonMeaningState.Meaningful => MeaningfulOutputResult.Meaningful(OutputFormat.Json),
                JsonMeaningState.Invalid => MeaningfulOutputResult.Invalid(OutputFormat.Json, "The JSON output contains an error payload."),
                _ => MeaningfulOutputResult.Empty(OutputFormat.Json, "The JSON output contains no meaningful content.")
            };
        }
        catch (JsonException)
        {
            return MeaningfulOutputResult.Invalid(OutputFormat.Json, "Output was not valid JSON.");
        }
    }

    private enum JsonMeaningState
    {
        Empty,
        Meaningful,
        Invalid
    }

    private static JsonMeaningState InspectJson(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                return string.IsNullOrWhiteSpace(value)
                    || value!.Equals("[DONE]", StringComparison.OrdinalIgnoreCase)
                    ? JsonMeaningState.Empty
                    : JsonMeaningState.Meaningful;
            case JsonValueKind.Array:
                var arrayState = JsonMeaningState.Empty;
                foreach (var item in element.EnumerateArray())
                {
                    var state = InspectJson(item);
                    if (state == JsonMeaningState.Meaningful)
                    {
                        return state;
                    }

                    if (state == JsonMeaningState.Invalid)
                    {
                        arrayState = state;
                    }
                }

                return arrayState;
            case JsonValueKind.Object:
                if (element.TryGetProperty("error", out var error)
                    && error.ValueKind is not JsonValueKind.Null
                    && error.ValueKind is not JsonValueKind.Undefined)
                {
                    return JsonMeaningState.Invalid;
                }

                // Check the known text-bearing fields first, then recurse into
                // nested response/message/output structures.
                foreach (var propertyName in new[]
                {
                    "output_text", "content", "text", "reasoning_content", "reasoning", "arguments"
                })
                {
                    if (element.TryGetProperty(propertyName, out var propertyValue))
                    {
                        var state = InspectJson(propertyValue);
                        if (state == JsonMeaningState.Meaningful)
                        {
                            return state;
                        }
                    }
                }

                if (element.TryGetProperty("choices", out var choices))
                {
                    var state = InspectJson(choices);
                    if (state == JsonMeaningState.Meaningful)
                    {
                        return state;
                    }
                }

                if (element.TryGetProperty("message", out var message))
                {
                    var state = InspectJson(message);
                    if (state == JsonMeaningState.Meaningful)
                    {
                        return state;
                    }
                }

                if (element.TryGetProperty("delta", out var delta))
                {
                    var state = InspectJson(delta);
                    if (state == JsonMeaningState.Meaningful)
                    {
                        return state;
                    }
                }

                foreach (var toolField in new[] { "tool_calls", "function_call", "function" })
                {
                    if (element.TryGetProperty(toolField, out var toolOutput) &&
                        InspectJson(toolOutput) == JsonMeaningState.Meaningful)
                        return JsonMeaningState.Meaningful;
                }

                if (element.TryGetProperty("output", out var output))
                {
                    var state = InspectJson(output);
                    if (state == JsonMeaningState.Meaningful)
                    {
                        return state;
                    }
                }

                return JsonMeaningState.Empty;
            default:
                return JsonMeaningState.Empty;
        }
    }
}
