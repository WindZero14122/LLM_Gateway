using LLMGateway.Core;
using System.Text;

namespace LLMGateway.Tests;

public sealed class ResponsesContextBudgetAssessmentTests
{
    [Fact]
    public void Rejects_only_an_explicit_output_budget_that_consumes_the_entire_window()
    {
        var result = ResponsesContextBudgetAssessment.Assess(
            "{\"input\":\"task\",\"max_output_tokens\":400000}", 400_000);

        Assert.True(result.IsProvablyOverBudget);
        Assert.Equal(400_000, result.ContextWindowTokens);
        Assert.Equal(400_000, result.ExplicitMaxOutputTokens);
    }

    [Theory]
    [InlineData("{\"input\":\"task\",\"max_output_tokens\":399999}", 400000)]
    [InlineData("{\"input\":\"task\",\"max_output_tokens\":999999}", null)]
    [InlineData("not-json", 400000)]
    public void Does_not_infer_a_token_overflow_from_utf8_size_or_missing_metadata(string json, int? window)
    {
        var result = ResponsesContextBudgetAssessment.Assess(json, window);

        Assert.False(result.IsProvablyOverBudget);
    }

    [Fact]
    public void Reports_input_bytes_as_an_observation_not_a_token_estimate()
    {
        var request = "{\"input\":\"" + new string('汉', 100_000) + "\"}";

        var result = ResponsesContextBudgetAssessment.Assess(request, 100_000);

        Assert.True(result.InputUtf8Bytes > 100_000);
        Assert.Equal(Encoding.UTF8.GetByteCount("\"" + new string('汉', 100_000) + "\""), result.InputUtf8Bytes);
        Assert.Equal(Encoding.UTF8.GetByteCount(request), result.PreparedRequestUtf8Bytes);
        Assert.False(result.IsProvablyOverBudget);
    }

    [Fact]
    public void Allows_output_that_fits_the_largest_race_member_even_if_the_smallest_does_not()
    {
        const string request = "{\"input\":\"task\",\"max_output_tokens\":100000}";

        var smallest = ResponsesContextBudgetAssessment.Assess(request, 64_000);
        var largest = ResponsesContextBudgetAssessment.Assess(request, 256_000);

        Assert.True(smallest.IsProvablyOverBudget);
        Assert.False(largest.IsProvablyOverBudget);
    }

    [Fact]
    public void Can_observe_but_disable_rejection_for_clients_that_strip_max_output_tokens()
    {
        var result = ResponsesContextBudgetAssessment.Assess(
            "{\"input\":\"task\",\"max_output_tokens\":400000}", 400_000,
            enforceExplicitOutputBudget: false);

        Assert.False(result.IsProvablyOverBudget);
        Assert.Equal(400_000, result.ExplicitMaxOutputTokens);
    }
}
