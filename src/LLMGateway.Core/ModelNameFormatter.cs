namespace LLMGateway.Core;

/// <summary>Applies display-only ASCII capitalization rules to model names.</summary>
public static class ModelNameFormatter
{
    private const string DeepSeek = "deepseek";

    public static string? Format(string? value)
    {
        if (value is null || value.Length == 0)
        {
            return value;
        }

        var formatted = value.ToCharArray();
        var atWordStart = true;
        for (var index = 0; index < formatted.Length; index++)
        {
            var character = formatted[index];
            if (IsAsciiLetter(character))
            {
                if (atWordStart && character is >= 'a' and <= 'z')
                {
                    formatted[index] = (char)(character - ('a' - 'A'));
                }

                atWordStart = false;
            }
            else
            {
                atWordStart = !char.IsLetterOrDigit(character);
            }
        }

        for (var index = 0; index <= formatted.Length - DeepSeek.Length; index++)
        {
            var hasLeadingBoundary = index == 0 || !char.IsLetterOrDigit(formatted[index - 1]);
            var hasTrailingBoundary = index + DeepSeek.Length == formatted.Length ||
                                      !char.IsLetterOrDigit(formatted[index + DeepSeek.Length]);
            if (!hasLeadingBoundary || !hasTrailingBoundary || !MatchesDeepSeek(formatted, index))
            {
                continue;
            }

            "DeepSeek".CopyTo(0, formatted, index, DeepSeek.Length);
            index += DeepSeek.Length - 1;
        }

        return new string(formatted);
    }

    private static bool IsAsciiLetter(char value) => value is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    private static bool MatchesDeepSeek(char[] value, int start)
    {
        for (var offset = 0; offset < DeepSeek.Length; offset++)
        {
            var character = value[start + offset];
            if (character is >= 'A' and <= 'Z')
            {
                character = (char)(character + ('a' - 'A'));
            }

            if (character != DeepSeek[offset])
            {
                return false;
            }
        }

        return true;
    }
}
