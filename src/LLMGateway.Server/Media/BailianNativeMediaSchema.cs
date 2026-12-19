using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Server.Media;

/// <summary>Native documented subsets. Never send URL inputs or caller's callback/egress parameters.</summary>
internal static class BailianNativeMediaSchema
{
    internal const string ConsentHeader = "X-LLMGateway-Allow-Cloud-Processing";

    internal static bool Accepts(JsonElement root, ModelType type)
    {
        if (!HasOnly(root, "model", "input", "parameters") ||
            !root.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Object)
            return false;
        var parameters = root.TryGetProperty("parameters", out var p) ? p : default;
        if (parameters.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined)) return false;
        return type switch
        {
            ModelType.SpeechRecognition => Asr(input, parameters),
            ModelType.SpeechSynthesis => Tts(input, parameters),
            ModelType.ImageGeneration => Image(input, parameters),
            ModelType.VideoGeneration => Video(input, parameters),
            _ => false
        };
    }

    private static bool Asr(JsonElement input, JsonElement parameters)
    {
        if (!HasOnly(parameters, "format", "sample_rate", "language_hints") || Read(parameters, "format") != "wav" ||
            !Optional(parameters, "sample_rate", static value => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var rate) && rate == 16000) ||
            !Optional(parameters, "language_hints", static value => value.ValueKind == JsonValueKind.Array &&
                value.GetArrayLength() is > 0 and <= 4 && value.EnumerateArray().All(static hint =>
                    hint.ValueKind == JsonValueKind.String && hint.GetString() is { Length: >= 2 and <= 12 } text &&
                    text.All(static c => char.IsAsciiLetter(c) || c == '-'))))
            return false;
        var content = OneMessage(input);
        if (!HasOnly(content, "type", "input_audio") || Read(content, "type") != "input_audio" ||
            !content.TryGetProperty("input_audio", out var audio) || !HasOnly(audio, "data") ||
            Read(audio, "data") is not { } data ||
            !data.StartsWith("data:audio/wav;base64,", StringComparison.Ordinal)) return false;
        var payload = data["data:audio/wav;base64,".Length..];
        if (payload.Length is <= 0 or > BailianWaveInput.MaximumBase64Length) return false;
        try
        {
            var wave = Convert.FromBase64String(payload);
            return BailianWaveInput.ReadDurationMilliseconds(wave) > 0;
        }
        catch (FormatException) { return false; }
    }

    private static bool Tts(JsonElement input, JsonElement parameters)
        => parameters.ValueKind == JsonValueKind.Undefined &&
           HasOnly(input, "text", "voice", "format", "sample_rate") &&
           ValidText(Read(input, "text"), 2000) &&
           Read(input, "voice") is { Length: > 0 and <= 128 } voice &&
           voice.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') &&
           Optional(input, "format", static value => value.ValueKind == JsonValueKind.String && value.GetString() is "mp3" or "wav") &&
           Optional(input, "sample_rate", static value => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var rate) && rate == 22050);

    private static bool Image(JsonElement input, JsonElement parameters)
    {
        var content = OneMessage(input);
        return HasOnly(content, "text") && ValidText(Read(content, "text"), 2000) &&
            (parameters.ValueKind == JsonValueKind.Undefined ||
             HasOnly(parameters, "size", "n", "watermark", "prompt_extend") &&
             Optional(parameters, "size", static value => value.ValueKind == JsonValueKind.String &&
                value.GetString() is "1024*1024" or "1280*720" or "720*1280") &&
             Optional(parameters, "n", static value => value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out var count) && count == 1) &&
             Optional(parameters, "watermark", Boolean) && Optional(parameters, "prompt_extend", Boolean));
    }

    private static bool Video(JsonElement input, JsonElement parameters)
        => HasOnly(input, "prompt") && ValidText(Read(input, "prompt"), 2000) &&
           (parameters.ValueKind == JsonValueKind.Undefined ||
            HasOnly(parameters, "resolution", "ratio", "duration", "audio", "prompt_extend", "watermark") &&
            Optional(parameters, "resolution", static value => value.ValueKind == JsonValueKind.String && value.GetString() == "720P") &&
            Optional(parameters, "ratio", static value => value.ValueKind == JsonValueKind.String && value.GetString() is "16:9" or "9:16" or "1:1") &&
            Optional(parameters, "duration", static value => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var duration) && duration == 5) &&
            Optional(parameters, "audio", Boolean) && Optional(parameters, "prompt_extend", Boolean) &&
            Optional(parameters, "watermark", Boolean));

    private static JsonElement OneMessage(JsonElement input)
    {
        if (!HasOnly(input, "messages") ||
            !input.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array || messages.GetArrayLength() != 1)
            return default;
        var message = messages[0];
        if (!HasOnly(message, "role", "content") || Read(message, "role") != "user" ||
            !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array || content.GetArrayLength() != 1)
            return default;
        return content[0];
    }

    private static bool HasOnly(JsonElement value, params string[] fields)
        => value.ValueKind == JsonValueKind.Object && value.EnumerateObject().All(property => fields.Contains(property.Name, StringComparer.Ordinal));

    private static bool Optional(JsonElement value, string key, Func<JsonElement, bool> valid)
        => value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(key, out var property) || valid(property);

    private static bool Boolean(JsonElement value) => value.ValueKind is JsonValueKind.True or JsonValueKind.False;
    private static string? Read(JsonElement value, string name) => BailianNativeMediaProtocol.ReadString(value, name);
    private static bool ValidText(string? value, int maximum) => value is { Length: > 0 } && value.Length <= maximum &&
        !string.IsNullOrWhiteSpace(value) && !value.Any(static c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'));
}
