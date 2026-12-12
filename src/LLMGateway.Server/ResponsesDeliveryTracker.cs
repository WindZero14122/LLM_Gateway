using System.Text;
using System.Text.Json;
using LLMGateway.Core.Usage;

namespace LLMGateway.Server;

/// <summary>Observes only bytes successfully written downstream. Transport EOF is not a Responses completion signal.</summary>
internal sealed class ResponsesDeliveryTracker(bool streaming, Action<JsonElement>? observeFrame = null)
{
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder _line = new();
    private readonly StringBuilder _data = new();
    private int _dataLineCount;
    private string? _eventType;
    private bool _discardFrame;
    private const int MaximumFrameCharacters = 20 * 1024 * 1024;

    internal bool Completed { get; private set; }
    internal bool Failed { get; private set; }
    internal bool MissingTerminalEvent => streaming && !Completed && !Failed;
    internal UsageTokens Tokens { get; private set; } = UsageTokens.Unknown;
    internal bool ReplayPayloadInvalid { get; private set; }

    internal void Append(ReadOnlySpan<byte> bytes)
    {
        if (!streaming) return;

        Span<char> chars = stackalloc char[4096];
        while (!bytes.IsEmpty)
        {
            var input = bytes[..Math.Min(bytes.Length, 2048)];
            _decoder.Convert(input, chars, flush: false, out var bytesUsed, out var charsUsed, out _);
            bytes = bytes[bytesUsed..];
            ProcessCharacters(chars[..charsUsed]);
        }
    }

    private void ProcessCharacters(ReadOnlySpan<char> characters)
    {
        var segmentStart = 0;
        while (segmentStart < characters.Length)
        {
            var newlineOffset = characters[segmentStart..].IndexOf('\n');
            if (newlineOffset < 0) break;

            var lineSegment = characters.Slice(segmentStart, newlineOffset);
            if (_line.Length == 0)
            {
                ProcessLine(lineSegment.TrimEnd('\r'));
            }
            else
            {
                AppendLine(lineSegment);
                ProcessLine(_line.ToString().AsSpan().TrimEnd('\r'));
                _line.Clear();
            }

            segmentStart += newlineOffset + 1;
        }

        if (segmentStart < characters.Length)
        {
            AppendLine(characters[segmentStart..]);
        }
    }

    private void AppendLine(ReadOnlySpan<char> characters)
    {
        var count = Math.Min(characters.Length, MaximumFrameCharacters - _line.Length);
        _line.Append(characters[..count]);
        _discardFrame |= count != characters.Length;
    }

    internal void Finish(ReadOnlySpan<byte> payload)
    {
        // SSE frames require their blank-line delimiter. An unterminated event
        // or an output_text.delta containing the word "completed" is not proof.
        if (!streaming) ObserveJson(Encoding.UTF8.GetString(payload), null);
    }

    internal void Finish(string payload)
    {
        // The endpoint already materializes this payload for replay and usage capture.
        // Reuse it for non-streaming completion detection instead of decoding again.
        if (!streaming) ObserveJson(payload, null);
    }

    private void ProcessLine(ReadOnlySpan<char> line)
    {
        if (line.IsEmpty)
        {
            if (!_discardFrame && _data.Length > 0) ObserveJson(_data.ToString(), _eventType);
            if (_dataLineCount > 1) ReplayPayloadInvalid = true;
            _data.Clear();
            _dataLineCount = 0;
            _eventType = null;
            _discardFrame = false;
            return;
        }
        if (_discardFrame) return;
        if (line.StartsWith("event:", StringComparison.Ordinal))
            _eventType = line[6..].TrimStart(' ').ToString();
        if (!line.StartsWith("data:", StringComparison.Ordinal)) return;
        var value = line[5..];
        if (value.StartsWith(' ')) value = value[1..];
        if (value.Trim().SequenceEqual("[DONE]")) return;
        if (_data.Length + value.Length + 1 > MaximumFrameCharacters)
        {
            _discardFrame = true;
            return;
        }
        _dataLineCount++;
        if (_data.Length > 0) _data.Append('\n');
        _data.Append(value);
    }

    private void ObserveJson(string json, string? eventType)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                ReplayPayloadInvalid = true;
                return;
            }
            static string? ReadString(JsonElement value, string name)
                => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
            static bool HasError(JsonElement value)
                => value.TryGetProperty("error", out var error) && error.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
            var declaredType = ReadString(root, "type");
            var type = declaredType ?? eventType;
            if (declaredType == "response.completed" &&
                root.TryGetProperty("response", out var completedResponse) &&
                completedResponse.ValueKind != JsonValueKind.Object)
            {
                ReplayPayloadInvalid = true;
            }
            var response = root.TryGetProperty("response", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;
            var status = ReadString(response, "status");
            observeFrame?.Invoke(root);
            Tokens = ResponsesEndpoint.ParseResponsesUsage(root) ?? Tokens;
            if (eventType is "error" or "response.failed" or "response.incomplete" ||
                (eventType?.StartsWith("response.", StringComparison.Ordinal) == true && declaredType is not null && declaredType != eventType) ||
                type is "error" or "response.failed" or "response.incomplete" ||
                status is "failed" or "incomplete" or "cancelled" || HasError(root) || HasError(response))
                Failed = true;
            else if ((!streaming && status == "completed") ||
                (streaming && type == "response.completed" && nested.ValueKind == JsonValueKind.Object && (status is null or "completed")))
                Completed = true;
        }
        catch (JsonException)
        {
            ReplayPayloadInvalid = true;
            // Malformed data / [DONE] must not manufacture success.
        }
    }

    internal int ResolveStatus(int httpStatus, bool clientAborted, int? transportFailure = null)
    {
        if (httpStatus >= 400) return httpStatus;
        if (Failed) return StatusCodes.Status502BadGateway;
        if (Completed) return httpStatus;
        if (clientAborted) return StatusCodes.Status499ClientClosedRequest;
        return transportFailure ?? StatusCodes.Status502BadGateway;
    }
}
