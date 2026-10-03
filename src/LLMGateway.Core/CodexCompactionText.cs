using System.Text;

namespace LLMGateway.Core;

/// <summary>
/// The summary envelope the Gateway mints when it performs a Codex remote
/// compaction on behalf of a third-party upstream, plus the codex-rs prompt and
/// framing text that keep a replayed summary consistent with Codex's own.
/// <para>
/// Codex only checks that a compaction turn produced exactly one
/// <c>{"type":"compaction"}</c> output item; it does not verify that the payload
/// is OpenAI ciphertext. That lets the Gateway carry the summary in its own
/// transparent envelope and decode it back into text when the client replays the
/// item on a later turn.
/// </para>
/// </summary>
public static class CodexCompactionText
{
    /// <summary>
    /// Envelope marker for Gateway-owned summaries. It is not encryption; it only
    /// distinguishes our blob from an opaque OpenAI-encrypted one. Deliberately
    /// different from OpenCodex's <c>ocx1:</c> so neither side misreads the other.
    /// </summary>
    public const string EnvelopePrefix = "lgw1:";

    /// <summary>
    /// Mirrors codex-rs <c>core/templates/compact/prompt.md</c>: the instruction
    /// Codex itself uses when a model has to summarize its own context.
    /// </summary>
    public const string CompactPrompt = """
        You are performing a CONTEXT CHECKPOINT COMPACTION. Create a handoff summary for another LLM that will resume the task.

        Include:
        - Current progress and key decisions made
        - Important context, constraints, or user preferences
        - What remains to be done (clear next steps)
        - Any critical data, examples, or references needed to continue

        Be concise, structured, and focused on helping the next LLM seamlessly continue the work.
        """;

    /// <summary>
    /// Mirrors codex-rs <c>core/templates/compact/summary_prefix.md</c> so a
    /// replayed summary reads exactly like one Codex would have inserted itself.
    /// </summary>
    public const string SummaryPrefix =
        "Another language model started to solve this problem and produced a summary of its thinking process. You also have access to the state of the tools that were used by that language model. Use this to build on the work that has already been done and avoid duplicating work. Here is the summary produced by the other language model, use the information in this summary to assist with your own analysis:";

    private static readonly string[] CompactionItemTypes = ["compaction", "compaction_summary", "context_compaction"];

    /// <summary>
    /// Every item type in the compact wire family. Each carries an
    /// <c>encrypted_content</c> blob the client replays on later turns.
    /// </summary>
    public static bool IsCompactionItemType(string? type) =>
        type is not null && CompactionItemTypes.Contains(type, StringComparer.OrdinalIgnoreCase);

    public static string Encode(string summary) =>
        EnvelopePrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(summary));

    /// <summary>Returns null for an opaque OpenAI blob or anything that does not decode.</summary>
    public static string? Decode(string? encryptedContent)
    {
        if (encryptedContent is null || !encryptedContent.StartsWith(EnvelopePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(Convert.FromBase64String(encryptedContent[EnvelopePrefix.Length..]));
        }
        catch (Exception exception) when (exception is FormatException or DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>Renders a replayed compaction item as text a routed model can read.</summary>
    public static string ToReplayText(string? encryptedContent)
    {
        var summary = Decode(encryptedContent);
        if (string.IsNullOrWhiteSpace(summary))
        {
            throw new FormatException("The compaction content is opaque or is not a valid Gateway summary envelope.");
        }

        return SummaryPrefix + "\n\n" + summary;
    }
}
