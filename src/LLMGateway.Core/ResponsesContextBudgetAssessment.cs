using System.Text;
using System.Text.Json;

namespace LLMGateway.Core;

/// <summary>
/// Performs only the context-budget checks that can be proved from a Responses
/// request without access to the selected model's tokenizer. Prepared-request
/// and input UTF-8 bytes are observations and are never compared with token windows.
/// </summary>
public sealed record ResponsesContextBudgetAssessment(
    int? ContextWindowTokens,
    long? ExplicitMaxOutputTokens,
    long? InputUtf8Bytes,
    long PreparedRequestUtf8Bytes,
    bool IsProvablyOverBudget)
{
    public const string OverBudgetCode = "output_budget_exceeds_context_window";

    public static ResponsesContextBudgetAssessment Assess(
        string requestJson,
        int? contextWindowTokens,
        bool enforceExplicitOutputBudget = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestJson);

        long? maximumOutputTokens = null;
        long? inputBytes = null;
        var preparedRequestBytes = Encoding.UTF8.GetByteCount(requestJson);
        try
        {
            using var document = JsonDocument.Parse(requestJson);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("max_output_tokens", out var maxOutput) &&
                    maxOutput.ValueKind == JsonValueKind.Number && maxOutput.TryGetInt64(out var value) && value >= 0)
                {
                    maximumOutputTokens = value;
                }

                if (root.TryGetProperty("input", out var input))
                {
                    inputBytes = Encoding.UTF8.GetByteCount(input.GetRawText());
                }
            }
        }
        catch (JsonException)
        {
            // Request validation owns malformed JSON; this advisory check never masks it.
        }

        var isProvablyOverBudget = enforceExplicitOutputBudget && contextWindowTokens is > 0 &&
                                   maximumOutputTokens is { } requestedOutput &&
                                   requestedOutput >= contextWindowTokens.Value;

        return new ResponsesContextBudgetAssessment(
            contextWindowTokens is > 0 ? contextWindowTokens : null,
            maximumOutputTokens,
            inputBytes,
            preparedRequestBytes,
            isProvablyOverBudget);
    }
}
