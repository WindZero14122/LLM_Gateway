using LLMGateway.Core;
using LLMGateway.Providers.Codex;
using LLMGateway.Server.Diagnostics;

namespace LLMGateway.Server;

/// <summary>
/// Records structured Responses context-budget diagnostics without changing route validation behavior.
/// </summary>
internal static class ResponsesContextBudgetDiagnostics
{
    public static void RecordDirect(ResponsesContextBudgetAssessment assessment, bool outputLimitEnforced)
        => RecordCommon(DiagnosticSession.Current, assessment, outputLimitEnforced);

    public static void RecordRace(
        ResponsesContextBudgetAssessment assessment,
        int? maxEligibleContextWindowTokens,
        bool outputLimitEnforced,
        string? outputLimitSkipReason)
    {
        var session = DiagnosticSession.Current;
        if (session is null)
        {
            return;
        }

        RecordCommon(session, assessment, outputLimitEnforced);
        session.Set("context_budget.max_eligible_context_window_tokens", maxEligibleContextWindowTokens);
        if (outputLimitSkipReason is not null)
        {
            session.Set("context_budget.output_limit_skip_reason", outputLimitSkipReason);
        }
    }

    private static void RecordCommon(
        DiagnosticSession? session,
        ResponsesContextBudgetAssessment assessment,
        bool outputLimitEnforced)
    {
        if (session is null)
        {
            return;
        }

        session.Set("context_budget.context_window_tokens", assessment.ContextWindowTokens);
        session.Set("context_budget.input_utf8_bytes_observed", assessment.InputUtf8Bytes);
        session.Set("context_budget.prepared_request_utf8_bytes_observed", assessment.PreparedRequestUtf8Bytes);
        session.Set("context_budget.explicit_max_output_tokens", assessment.ExplicitMaxOutputTokens);
        session.Set("context_budget.output_limit_enforced", outputLimitEnforced);
        session.Set("context_budget.tokenizer_estimate", "unavailable");
    }
}
