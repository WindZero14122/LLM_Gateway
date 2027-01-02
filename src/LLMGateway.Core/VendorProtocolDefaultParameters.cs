using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLMGateway.Core;

public sealed record VendorProtocolDefaultParameters(
    string? Language = null,
    IReadOnlyList<string>? LanguageHints = null,
    bool? EnableItn = null,
    bool? EnableDiarization = null,
    string? Format = null,
    int? SampleRate = null,
    string? Voice = null,
    string? LanguageType = null,
    string? SpeechMode = null,
    bool? EnableSsml = null)
{
    public const int MaximumJsonLength = 4096;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private static readonly HashSet<string> KnownFields = new(StringComparer.Ordinal)
    {
        "language", "languageHints", "enableItn", "enableDiarization",
        "format", "sampleRate", "voice", "languageType", "speechMode", "enableSsml"
    };

    [JsonIgnore]
    public bool IsEmpty =>
        Language is null &&
        (LanguageHints is null || LanguageHints.Count == 0) &&
        EnableItn is null &&
        EnableDiarization is null &&
        Format is null &&
        SampleRate is null &&
        Voice is null &&
        LanguageType is null &&
        SpeechMode is null &&
        EnableSsml is null;

    public static bool SupportsProtocol(UpstreamProtocol? protocol) => protocol is
        UpstreamProtocol.BailianTranscriptions or
        UpstreamProtocol.BailianAudio3Transcriptions or
        UpstreamProtocol.BailianAudio4Transcriptions or
        UpstreamProtocol.MiMoTranscriptions or
        UpstreamProtocol.BailianSpeech or
        UpstreamProtocol.BailianAudio3Speech or
        UpstreamProtocol.BailianAudio4Speech or
        UpstreamProtocol.MiMoSpeech;

    public static VendorProtocolDefaultParameters? Read(string? json)
        => TryReadRaw(json, out var value) ? value : null;

    public static bool TryReadRaw(string? json, out VendorProtocolDefaultParameters? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(json))
            return true;
        if (json.Length > MaximumJsonLength)
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var prop in root.EnumerateObject())
            {
                if (!KnownFields.Contains(prop.Name) || !seen.Add(prop.Name))
                    return false;
            }

            if (!TryReadOptionalString(root, "language", out var language) ||
                !TryReadOptionalStringList(root, "languageHints", out var languageHints) ||
                !TryReadOptionalBool(root, "enableItn", out var enableItn) ||
                !TryReadOptionalBool(root, "enableDiarization", out var enableDiarization) ||
                !TryReadOptionalString(root, "format", out var format) ||
                !TryReadOptionalInt(root, "sampleRate", out var sampleRate) ||
                !TryReadOptionalString(root, "voice", out var voice) ||
                !TryReadOptionalString(root, "languageType", out var languageType) ||
                !TryReadOptionalString(root, "speechMode", out var speechMode) ||
                !TryReadOptionalBool(root, "enableSsml", out var enableSsml))
            {
                return false;
            }

            var parsed = new VendorProtocolDefaultParameters(
                NormalizeText(language),
                languageHints,
                enableItn,
                enableDiarization,
                NormalizeText(format),
                sampleRate,
                NormalizeText(voice),
                NormalizeText(languageType),
                NormalizeText(speechMode),
                enableSsml);
            value = parsed.IsEmpty ? null : parsed;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    public static bool TryValidateForProtocol(
        UpstreamProtocol protocol,
        VendorProtocolDefaultParameters? value,
        out VendorProtocolDefaultParameters? normalized,
        out string? errorMessage)
    {
        normalized = null;
        errorMessage = null;
        if (!SupportsProtocol(protocol) || value is null || value.IsEmpty)
            return true;

        string? language = null;
        IReadOnlyList<string>? languageHints = null;
        bool? enableItn = null;
        bool? enableDiarization = null;
        string? format = null;
        int? sampleRate = null;
        string? voice = null;
        string? languageType = null;
        string? speechMode = null;
        bool? enableSsml = null;

        switch (protocol)
        {
            case UpstreamProtocol.BailianTranscriptions:
                if (!ValidateText(value.Language, 24, "language", out language, out errorMessage))
                    return false;
                enableItn = value.EnableItn;
                break;

            case UpstreamProtocol.BailianAudio3Transcriptions:
                if (!ValidateFormat(value.Format, ["wav"], out format, out errorMessage) ||
                    !ValidateSampleRate(value.SampleRate, [16000], out sampleRate, out errorMessage) ||
                    !ValidateLanguageHints(value.LanguageHints, out languageHints, out errorMessage))
                    return false;
                break;

            case UpstreamProtocol.BailianAudio4Transcriptions:
                if (!ValidateFormat(value.Format, ["wav"], out format, out errorMessage) ||
                    !ValidateSampleRate(value.SampleRate, [16000], out sampleRate, out errorMessage) ||
                    !ValidateText(value.Language, 24, "language", out language, out errorMessage) ||
                    !ValidateLanguageHints(value.LanguageHints, out languageHints, out errorMessage))
                    return false;
                enableItn = value.EnableItn;
                enableDiarization = value.EnableDiarization;
                break;

            case UpstreamProtocol.MiMoTranscriptions:
                if (!ValidateText(value.Language, 24, "language", out language, out errorMessage))
                    return false;
                break;

            case UpstreamProtocol.BailianSpeech:
                if (!ValidateText(value.Voice, 128, "voice", out voice, out errorMessage) ||
                    !ValidateText(value.LanguageType, 40, "language_type", out languageType, out errorMessage))
                    return false;
                break;

            case UpstreamProtocol.BailianAudio3Speech:
                if (!ValidateText(value.Voice, 128, "voice", out voice, out errorMessage) ||
                    !ValidateFormat(value.Format, ["wav", "mp3"], out format, out errorMessage) ||
                    !ValidateSampleRate(value.SampleRate, [22050], out sampleRate, out errorMessage))
                    return false;
                break;

            case UpstreamProtocol.BailianAudio4Speech:
                if (!ValidateText(value.Voice, 128, "voice", out voice, out errorMessage) ||
                    !ValidateFormat(value.Format, ["wav", "mp3", "pcm"], out format, out errorMessage) ||
                    !ValidateSampleRate(value.SampleRate, [8000, 16000, 22050, 24000, 48000], out sampleRate, out errorMessage) ||
                    !ValidateChoice(value.SpeechMode, ["prosody", "similarity"], "speech_mode", out speechMode, out errorMessage))
                    return false;
                enableSsml = value.EnableSsml;
                break;

            case UpstreamProtocol.MiMoSpeech:
                if (!ValidateText(value.Voice, 128, "voice", out voice, out errorMessage) ||
                    !ValidateFormat(value.Format, ["wav", "mp3", "pcm", "pcm16"], out format, out errorMessage))
                    return false;
                break;
        }

        var candidate = new VendorProtocolDefaultParameters(
            language,
            languageHints,
            enableItn,
            enableDiarization,
            format,
            sampleRate,
            voice,
            languageType,
            speechMode,
            enableSsml);
        normalized = candidate.IsEmpty ? null : candidate;
        return true;
    }

    public static string? SerializeForProtocol(UpstreamProtocol protocol, VendorProtocolDefaultParameters? value)
    {
        if (!TryValidateForProtocol(protocol, value, out var normalized, out var errorMessage))
            throw new ArgumentException(errorMessage ?? "Invalid default parameters.", nameof(value));
        if (normalized is null)
            return null;
        var json = JsonSerializer.Serialize(normalized, SerializerOptions);
        return json.Length <= MaximumJsonLength
            ? json
            : throw new ArgumentException("Default parameters exceed maximum allowed length.", nameof(value));
    }

    private static string? NormalizeText(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool ValidateText(string? raw, int maxLength, string field, out string? value, out string? error)
    {
        error = null;
        value = NormalizeText(raw);
        if (value is null)
            return true;
        if (value.Length > maxLength || value.Any(char.IsControl))
        {
            error = $"Invalid default parameter '{field}': must be at most {maxLength} non-control characters.";
            return false;
        }
        return true;
    }

    private static bool ValidateFormat(string? raw, string[] allowed, out string? value, out string? error)
        => ValidateChoice(raw, allowed, "format", out value, out error);

    private static bool ValidateChoice(string? raw, string[] allowed, string field, out string? value, out string? error)
    {
        error = null;
        value = NormalizeText(raw);
        if (value is null)
            return true;
        if (!allowed.Contains(value, StringComparer.Ordinal))
        {
            error = $"Invalid default parameter '{field}': allowed values are {string.Join(", ", allowed)}.";
            return false;
        }
        return true;
    }

    private static bool ValidateSampleRate(int? raw, int[] allowed, out int? value, out string? error)
    {
        error = null;
        value = raw;
        if (value is null)
            return true;
        if (!allowed.Contains(value.Value))
        {
            error = $"Invalid default parameter 'sample_rate': allowed values are {string.Join(", ", allowed)}.";
            return false;
        }
        return true;
    }

    private static bool ValidateLanguageHints(IReadOnlyList<string>? raw, out IReadOnlyList<string>? value, out string? error)
    {
        error = null;
        value = null;
        if (raw is null || raw.Count == 0)
            return true;

        var items = new List<string>();
        foreach (var entry in raw)
        {
            var trimmed = NormalizeText(entry);
            if (trimmed is null)
                continue;
            if (trimmed.Length is < 2 or > 12 || !trimmed.All(static c => char.IsAsciiLetter(c) || c == '-'))
            {
                error = "Invalid default parameter 'language_hints': each hint must be 2-12 ASCII letters or hyphens.";
                return false;
            }
            items.Add(trimmed);
        }

        if (items.Count > 4)
        {
            error = "Invalid default parameter 'language_hints': at most 4 hints are allowed.";
            return false;
        }

        value = items.Count == 0 ? null : items.AsReadOnly();
        return true;
    }

    private static bool TryReadOptionalString(JsonElement root, string name, out string? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return true;
        if (prop.ValueKind != JsonValueKind.String)
            return false;
        value = prop.GetString();
        return value is null || (value.Length <= 256 && !value.Any(char.IsControl));
    }

    private static bool TryReadOptionalBool(JsonElement root, string name, out bool? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return true;
        if (prop.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        value = prop.GetBoolean();
        return true;
    }

    private static bool TryReadOptionalInt(JsonElement root, string name, out int? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return true;
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out var parsed))
            return false;
        value = parsed;
        return true;
    }

    private static bool TryReadOptionalStringList(JsonElement root, string name, out IReadOnlyList<string>? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return true;
        if (prop.ValueKind != JsonValueKind.Array || prop.GetArrayLength() > 4)
            return false;
        var list = new List<string>(prop.GetArrayLength());
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                return false;
            var str = item.GetString();
            if (string.IsNullOrWhiteSpace(str) || str.Length > 12 || str.Any(char.IsControl))
                return false;
            list.Add(str.Trim());
        }
        value = list.Count == 0 ? null : list.AsReadOnly();
        return true;
    }
}
