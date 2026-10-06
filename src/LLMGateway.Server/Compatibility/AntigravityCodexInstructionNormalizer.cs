using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;

namespace LLMGateway.Server.Compatibility;

internal enum AntigravityInstructionNormalizationStatus
{
    Unchanged,
    Replaced,
    AlreadyCompact
}

internal sealed record CodexInstructionTemplateFingerprint(
    string ProfileId,
    int NormalizedLength,
    string Sha256);

internal sealed record InstructionNormalizationResult(
    string RequestJson,
    AntigravityInstructionNormalizationStatus Status,
    int ReplacedCount,
    int BeforeChars,
    int AfterChars);

/// <summary>
/// Replaces only verified, complete Codex instruction-template prefixes before
/// a request is handed to Antigravity. Unknown user and project instructions are
/// deliberately left untouched.
/// </summary>
public sealed class AntigravityCodexInstructionNormalizer
{
    // Generated from installed Codex bundled catalogs. Values intentionally
    // contain only profile names and digests, never prompt text. The 0.160.0
    // gpt-6.1-sol entry is required because its template is larger than the
    // previously recorded profiles and is not byte-compatible with them.
    internal static readonly CodexInstructionTemplateFingerprint[] DefaultFingerprints =
    [
        new("codex-cli-0.160.0/gpt-6.1-sol", 21769, "E1BDD4F8F0DF4B20F4A0FFC8A861CE819DF45325D8CECDFB92E80379CF8D142E"),
        new("codex-cli-0.157.1/gpt-6-astra", 21420, "35BD51B5F577CB7B24CD5F4629E49E37CB724AB57754CE6F8F202001635BAB8A"),
        new("codex-cli-0.157.1/gpt-5.5", 21459, "2351631DFC5644DC5A45EAACA4139475BD02810EE6CB792D058B551559B3242E"),
        new("codex-cli-0.157.1/gpt-6-sol", 18992, "B1DD8718C037906C53A305C5CBCCB4A4BE35CCBB7837461EC349BFC495412F0D"),
        new("codex-cli-0.157.1/gpt-6-luna", 18037, "B707476816BFE5E571A1BD2179F130FFF2B132DA5AB8E61063ACDB7FD24DAF12"),
        new("codex-cli-0.157.1/gpt-5.6", 17730, "A91357A1CD2727A0BE06D461248D6E3A7274746E38108F548A3ADF2CC2430415"),
        new("codex-cli-0.157.1/gpt-daybreak-blue", 17298, "EBD0D5854ABD07DC38300A71E027204EB028E9FA443C59D18E36FCC24289E818"),
        new("codex-cli-0.157.1/gpt-daybreak-red", 17297, "40A1232C8BD01A87DC2283E5AE3C75F2B054DC2A12CF04E5A279C26E5C541B9B"),
        new("codex-cli-0.157.1/gpt-5.4", 15296, "F8C4032F78FDB19B46F468239C5DC757F745FBB10520E64E1E4AFBF747E52FB8")
    ];

    internal static readonly AntigravityCodexInstructionNormalizer Default = new(
        DefaultFingerprints,
        CodexInstructionTemplates.AntigravityCompact);

    private readonly CodexInstructionTemplateFingerprint[] _fingerprints;
    private readonly string _compactInstructions;
    private readonly string _normalizedCompactInstructions;

    internal AntigravityCodexInstructionNormalizer(
        IEnumerable<CodexInstructionTemplateFingerprint> fingerprints,
        string compactInstructions)
    {
        ArgumentNullException.ThrowIfNull(fingerprints);
        ArgumentException.ThrowIfNullOrWhiteSpace(compactInstructions);

        _fingerprints = fingerprints
            .Where(static fingerprint => fingerprint.NormalizedLength > 0)
            .OrderByDescending(static fingerprint => fingerprint.NormalizedLength)
            .ToArray();
        if (_fingerprints.Any(static fingerprint => !IsValidSha256(fingerprint.Sha256)))
        {
            throw new ArgumentException("Instruction fingerprints must contain a SHA-256 digest.", nameof(fingerprints));
        }

        _compactInstructions = compactInstructions;
        _normalizedCompactInstructions = NormalizeLineEndings(compactInstructions);
    }

    internal InstructionNormalizationResult NormalizeChatRequest(string rawJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(rawJson);
        }
        catch (JsonException)
        {
            return new InstructionNormalizationResult(rawJson, AntigravityInstructionNormalizationStatus.Unchanged, 0, 0, 0);
        }

        if (root is not JsonObject request || request["messages"] is not JsonArray messages)
        {
            return new InstructionNormalizationResult(rawJson, AntigravityInstructionNormalizationStatus.Unchanged, 0, 0, 0);
        }

        var beforeChars = MeasureInstructionChars(messages);
        var compactAlreadyPresent = ContainsCompactInstructions(messages);
        var replacedCount = 0;
        var changed = false;
        var removeIndexes = new List<int>();

        for (var index = 0; index < messages.Count; index++)
        {
            if (messages[index] is not JsonObject message || !IsInstructionRole(message["role"]))
            {
                continue;
            }

            if (NormalizeMessage(message, compactAlreadyPresent, ref replacedCount, out var removeMessage))
            {
                changed = true;
            }

            if (removeMessage)
            {
                removeIndexes.Add(index);
                changed = true;
            }
        }

        for (var index = removeIndexes.Count - 1; index >= 0; index--)
        {
            messages.RemoveAt(removeIndexes[index]);
        }

        if (!changed)
        {
            return new InstructionNormalizationResult(
                rawJson,
                compactAlreadyPresent ? AntigravityInstructionNormalizationStatus.AlreadyCompact : AntigravityInstructionNormalizationStatus.Unchanged,
                0,
                beforeChars,
                beforeChars);
        }

        var normalizedJson = request.ToJsonString();
        return new InstructionNormalizationResult(
            normalizedJson,
            AntigravityInstructionNormalizationStatus.Replaced,
            replacedCount,
            beforeChars,
            MeasureInstructionChars(messages));
    }

    private bool NormalizeMessage(
        JsonObject message,
        bool compactAlreadyPresent,
        ref int replacedCount,
        out bool removeMessage)
    {
        removeMessage = false;
        if (message["content"] is JsonValue contentValue && contentValue.TryGetValue<string>(out var text))
        {
            if (!TryNormalizeText(text, compactAlreadyPresent, ref replacedCount, out var normalizedText))
            {
                return false;
            }

            if (normalizedText.Length == 0)
            {
                removeMessage = true;
            }
            else
            {
                message["content"] = normalizedText;
            }

            return true;
        }

        if (message["content"] is not JsonArray content)
        {
            return false;
        }

        var changed = false;
        for (var index = content.Count - 1; index >= 0; index--)
        {
            if (content[index] is not JsonObject part ||
                part["type"]?.GetValue<string>() is not ("text" or "input_text" or "output_text") ||
                part["text"] is not JsonValue partTextValue ||
                !partTextValue.TryGetValue<string>(out var partText))
            {
                continue;
            }

            if (!TryNormalizeText(partText, compactAlreadyPresent, ref replacedCount, out var normalizedPart))
            {
                continue;
            }

            changed = true;
            if (normalizedPart.Length == 0)
            {
                content.RemoveAt(index);
            }
            else
            {
                part["text"] = normalizedPart;
            }
        }

        if (changed && content.Count == 0)
        {
            removeMessage = true;
        }

        return changed;
    }

    private bool TryNormalizeText(
        string text,
        bool compactAlreadyPresent,
        ref int replacedCount,
        out string normalizedText)
    {
        normalizedText = text;
        var normalized = NormalizeLineEndings(text);
        if (normalized.StartsWith(_normalizedCompactInstructions, StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var fingerprint in _fingerprints)
        {
            if (!HasInstructionPrefix(normalized, fingerprint))
            {
                continue;
            }

            var suffix = SliceOriginalSuffix(text, fingerprint.NormalizedLength);
            normalizedText = compactAlreadyPresent || replacedCount > 0
                ? suffix
                : _compactInstructions + suffix;
            replacedCount++;
            return true;
        }

        return false;
    }

    private bool HasInstructionPrefix(string normalizedText, CodexInstructionTemplateFingerprint fingerprint)
    {
        if (normalizedText.Length < fingerprint.NormalizedLength)
        {
            return false;
        }

        if (normalizedText.Length > fingerprint.NormalizedLength &&
            normalizedText[fingerprint.NormalizedLength] != '\n' &&
            normalizedText[fingerprint.NormalizedLength - 1] != '\n')
        {
            return false;
        }

        var prefix = normalizedText[..fingerprint.NormalizedLength];
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix)));
        return string.Equals(hash, fingerprint.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static string SliceOriginalSuffix(string text, int normalizedLength)
    {
        var originalIndex = 0;
        var normalizedIndex = 0;
        while (normalizedIndex < normalizedLength && originalIndex < text.Length)
        {
            if (text[originalIndex] == '\r')
            {
                originalIndex += originalIndex + 1 < text.Length && text[originalIndex + 1] == '\n' ? 2 : 1;
            }
            else
            {
                originalIndex++;
            }

            normalizedIndex++;
        }

        return originalIndex >= text.Length ? string.Empty : text[originalIndex..];
    }

    private bool ContainsCompactInstructions(JsonArray messages)
    {
        foreach (var message in messages.OfType<JsonObject>())
        {
            if (!IsInstructionRole(message["role"]))
            {
                continue;
            }

            if (message["content"] is JsonValue value && value.TryGetValue<string>(out var text) &&
                NormalizeLineEndings(text).StartsWith(_normalizedCompactInstructions, StringComparison.Ordinal))
            {
                return true;
            }

            if (message["content"] is JsonArray content &&
                content.OfType<JsonObject>().Any(part =>
                    part["type"]?.GetValue<string>() is "text" or "input_text" or "output_text" &&
                    part["text"] is JsonValue partValue &&
                    partValue.TryGetValue<string>(out var partText) &&
                    NormalizeLineEndings(partText).StartsWith(_normalizedCompactInstructions, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private static int MeasureInstructionChars(JsonArray messages)
    {
        var count = 0;
        foreach (var message in messages.OfType<JsonObject>())
        {
            if (!IsInstructionRole(message["role"]))
            {
                continue;
            }

            if (message["content"] is JsonValue value && value.TryGetValue<string>(out var text))
            {
                count += text.Length;
            }
            else if (message["content"] is JsonArray content)
            {
                foreach (var part in content.OfType<JsonObject>())
                {
                    if (part["text"] is JsonValue partValue && partValue.TryGetValue<string>(out var partText))
                    {
                        count += partText.Length;
                    }
                }
            }
        }

        return count;
    }

    private static bool IsInstructionRole(JsonNode? role)
        => role is JsonValue value &&
           value.TryGetValue<string>(out var text) &&
           (string.Equals(text, "system", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(text, "developer", StringComparison.OrdinalIgnoreCase));

    private static string NormalizeLineEndings(string text)
        => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static bool IsValidSha256(string value)
        => value.Length == 64 && value.All(static character => Uri.IsHexDigit(character));
}
