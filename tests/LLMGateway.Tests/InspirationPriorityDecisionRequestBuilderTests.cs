using System.Text.Json;
using LLMGateway.Core.Inspirations;

namespace LLMGateway.Tests;

public sealed class InspirationPriorityDecisionRequestBuilderTests
{
    private static InspirationPriorityDecisionInput Input(params InspirationReviewImage[] images)
        => new("标题", "正文", "项目背景", images);

    [Fact]
    public void BuildOpenAiJson_uses_native_choice_with_four_ordered_priority_values_and_images()
    {
        var json = InspirationPriorityDecisionRequestBuilder.BuildOpenAiJson(
            "gpt-6-luna",
            Input(new InspirationReviewImage("image/png", [1, 2], 1)));

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal("gpt-6-luna", root.GetProperty("model").GetString());
        var input = root.GetProperty("input");
        Assert.Equal("developer", input[0].GetProperty("role").GetString());
        Assert.Equal("user", input[1].GetProperty("role").GetString());
        var parts = input[1].GetProperty("content");
        using var idea = JsonDocument.Parse(parts[0].GetProperty("text").GetString()!);
        Assert.Equal("标题", idea.RootElement.GetProperty("title").GetString());
        Assert.Equal("正文", idea.RootElement.GetProperty("body").GetString());
        Assert.Equal("data:image/png;base64,AQI=", parts[2].GetProperty("image_url").GetString());
        var question = root.GetProperty("questions")[0];
        Assert.Equal("choice", question.GetProperty("type").GetString());
        Assert.Equal("priority", question.GetProperty("name").GetString());
        Assert.Equal(new[] { "P0", "P1", "P2", "P3" },
            question.GetProperty("choices").EnumerateArray()
                .Select(choice => choice.GetProperty("value").GetString()).ToArray());
        Assert.DoesNotContain("response_format", json);
    }

    [Fact]
    public void BuildTypeSafeJson_uses_system_one_choice_question_and_structured_state()
    {
        var json = InspirationPriorityDecisionRequestBuilder.BuildTypeSafeJson("jev-latest", Input());

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal("jev-latest", root.GetProperty("model").GetString());
        Assert.Equal("标题", root.GetProperty("state").GetProperty("title").GetString());
        var question = root.GetProperty("questions").GetProperty("priority");
        Assert.Equal("choice", question.GetProperty("type").GetString());
        Assert.Equal(new[] { "P0", "P1", "P2", "P3" },
            question.GetProperty("criteria").EnumerateObject().Select(value => value.Name).ToArray());
        Assert.Contains("只按以下固定级别定义作出分类", question.GetProperty("instructions").GetString());
    }

    [Fact]
    public void TypeSafe_image_input_fails_explicitly_instead_of_silently_omitting_attachments()
    {
        var input = Input(new InspirationReviewImage("image/png", [1], 1));

        var exception = Assert.Throws<NotSupportedException>(() =>
            InspirationPriorityDecisionRequestBuilder.BuildTypeSafeJson("jev-latest", input));

        Assert.Contains("移除附图", exception.Message);
    }

    [Fact]
    public void ParseOpenAiResponse_reads_choice_confidence_probabilities_and_usage()
    {
        const string response = """
            {
              "model": "gpt-6-luna",
              "answers": [{
                "name": "priority",
                "type": "choice",
                "choice": "P1",
                "confidence": 0.82,
                "probabilities": [
                  {"value":"P0","probability":0.03},
                  {"value":"P1","probability":0.82},
                  {"value":"P2","probability":0.10},
                  {"value":"P3","probability":0.05}
                ]
              }],
              "usage": {"input_tokens": 123, "output_tokens": 8}
            }
            """;

        var parsed = InspirationPriorityDecisionRequestBuilder.ParseOpenAiResponse(response, "requested-model");

        Assert.Equal(InspirationPriority.P1, parsed.Priority);
        Assert.Equal("gpt-6-luna", parsed.Model);
        Assert.Equal(0.82, parsed.Confidence);
        Assert.Equal(0.82, parsed.Probabilities!["P1"]);
        Assert.Equal(123, parsed.InputTokens);
        Assert.Equal(8, parsed.OutputTokens);
    }

    [Fact]
    public void BuildOpenAiDecisionsJson_preserves_named_choice_questions_and_rejects_score()
    {
        const string systemOneRequest = """{"model":"upstream","state":{"value":"blue"},"questions":{"color":{"type":"choice","instructions":"Pick one.","criteria":{"blue":"Blue","red":"Red"}}}}""";

        var json = InspirationPriorityDecisionRequestBuilder.BuildOpenAiDecisionsJson(systemOneRequest, "gpt-decision");

        using var document = JsonDocument.Parse(json);
        var question = document.RootElement.GetProperty("questions")[0];
        Assert.Equal("gpt-decision", document.RootElement.GetProperty("model").GetString());
        Assert.Equal("color", question.GetProperty("name").GetString());
        Assert.Equal("blue", question.GetProperty("choices")[0].GetProperty("value").GetString());

        const string scoreRequest = """{"model":"upstream","state":{"value":"blue"},"questions":{"score":{"type":"score","criteria":["low","high"]}}}""";
        Assert.Throws<NotSupportedException>(() =>
            InspirationPriorityDecisionRequestBuilder.BuildOpenAiDecisionsJson(scoreRequest, "gpt-decision"));
    }

    [Fact]
    public void ParseTypeSafeResponse_reads_choice_confidence_probabilities_and_resolved_model()
    {
        const string response = """
            {
              "model": "jev-1.13.0",
              "answers": {
                "priority": {
                  "type": "choice",
                  "choice": "P2",
                  "confidence": 0.58,
                  "probabilities": {"P0":0.03,"P1":0.14,"P2":0.58,"P3":0.25}
                }
              },
              "usage": {"input_tokens": 151, "output_tokens": 6}
            }
            """;

        var parsed = InspirationPriorityDecisionRequestBuilder.ParseTypeSafeResponse(response, "jev-latest");

        Assert.Equal(InspirationPriority.P2, parsed.Priority);
        Assert.Equal("jev-1.13.0", parsed.Model);
        Assert.Equal(0.58, parsed.Confidence);
        Assert.Equal(0.25, parsed.Probabilities!["P3"]);
        Assert.Equal(151, parsed.InputTokens);
        Assert.Equal(6, parsed.OutputTokens);
    }

    [Theory]
    [InlineData("P4", 0.9)]
    [InlineData("P1", -0.1)]
    [InlineData("P1", 1.2)]
    public void Decision_response_rejects_out_of_domain_choices_and_probabilities(string priority, double confidence)
    {
        var response = $$"""
            {"model":"gpt-6-luna","answers":[{"name":"priority","type":"choice","choice":"{{priority}}","confidence":{{confidence}},"probabilities":[{"value":"P0","probability":0.25},{"value":"P1","probability":0.25},{"value":"P2","probability":0.25},{"value":"P3","probability":0.25}]}]}
            """;

        Assert.Throws<InvalidDataException>(() =>
            InspirationPriorityDecisionRequestBuilder.ParseOpenAiResponse(response, "gpt-6-luna"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("3")]
    public void Native_decision_choice_must_be_a_named_priority(string choice)
    {
        var response = $$"""
            {"model":"gpt-6-luna","answers":[{"name":"priority","type":"choice","choice":"{{choice}}","confidence":0.9,"probabilities":[{"value":"P0","probability":0.25},{"value":"P1","probability":0.25},{"value":"P2","probability":0.25},{"value":"P3","probability":0.25}]}]}
            """;

        Assert.Throws<InvalidDataException>(() =>
            InspirationPriorityDecisionRequestBuilder.ParseOpenAiResponse(response, "gpt-6-luna"));
    }

    [Theory]
    [InlineData("new-openai-key", false, "new-typesafe-key", false, true)]
    [InlineData(null, true, null, true, true)]
    [InlineData("new-openai-key", false, null, false, false)]
    [InlineData(null, false, "new-typesafe-key", false, false)]
    public void Malformed_settings_can_only_be_replaced_when_both_keys_are_explicitly_resolved(
        string? openAiKey,
        bool clearOpenAiKey,
        string? typeSafeKey,
        bool clearTypeSafeKey,
        bool expected)
    {
        Assert.Equal(expected, InspirationPriorityDecisionSettingsRecoveryPolicy.CanReplaceMalformedSettings(
            openAiKey, clearOpenAiKey, typeSafeKey, clearTypeSafeKey));
    }

    [Fact]
    public void Settings_normalization_handles_internal_model_id()
    {
        var settingsWithBlank = InspirationPriorityDecisionSettings.Default with
        {
            InternalModelId = "   "
        };
        Assert.Null(settingsWithBlank.Normalize().InternalModelId);

        var settingsWithModel = InspirationPriorityDecisionSettings.Default with
        {
            InternalModelId = "  custom-llm-model  "
        };
        Assert.Equal("custom-llm-model", settingsWithModel.Normalize().InternalModelId);
    }

    [Fact]
    public void Confidence_threshold_is_normalized_and_engine_is_stable()
    {
        var settings = InspirationPriorityDecisionSettings.Default with
        {
            MinimumConfidence = double.NaN,
            OpenAiModel = " "
        };

        var normalized = settings.Normalize();

        Assert.Equal(0.9, normalized.MinimumConfidence);
        Assert.Equal("gpt-6-luna", normalized.OpenAiModel);
        Assert.Equal(InspirationPriorityDecisionEngine.InternalModel, normalized.Engine);
    }

    [Fact]
    public void Internal_model_preserves_existing_auto_apply_behavior()
    {
        var result = new InspirationPriorityDecisionResult(InspirationPriority.P1, "internal_model", "body-model",
            null, null, null, null);

        var application = InspirationPriorityDecisionPolicy.Evaluate(result, InspirationPriorityDecisionSettings.Default);

        Assert.Equal(InspirationReviewState.Reviewed, application.ReviewState);
        Assert.Equal(InspirationPriority.P1, application.PriorityToApply);
        Assert.True(application.AutoApplied);
        Assert.False(application.NeedsConfirmation);
    }

    [Theory]
    [InlineData(false, 0.95, InspirationReviewState.PrioritySuggestionReady, false)]
    [InlineData(true, 0.89, InspirationReviewState.PriorityNeedsConfirmation, false)]
    [InlineData(true, 0.90, InspirationReviewState.Reviewed, true)]
    public void Native_decision_application_respects_opt_in_and_confidence_floor(
        bool autoApply,
        double confidence,
        InspirationReviewState expectedState,
        bool expectedApplied)
    {
        var settings = InspirationPriorityDecisionSettings.Default with
        {
            Engine = InspirationPriorityDecisionEngine.OpenAiDecisions,
            AutoApply = autoApply,
            MinimumConfidence = 0.9
        };
        var result = new InspirationPriorityDecisionResult(InspirationPriority.P2, "openai_decisions", "gpt-6-luna",
            confidence, null, null, null);

        var application = InspirationPriorityDecisionPolicy.Evaluate(result, settings);

        Assert.Equal(expectedState, application.ReviewState);
        Assert.Equal(expectedApplied ? InspirationPriority.P2 : null, application.PriorityToApply);
        Assert.Equal(expectedApplied, application.AutoApplied);
        Assert.Equal(confidence < 0.9, application.NeedsConfirmation);
    }
}
