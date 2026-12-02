using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Core.Usage;

namespace LLMGateway.Tests;

public sealed class BailianSystemOneProtocolTests
{
    private const string PublicRequestJson = """
        {
          "model": "public-bailian-decision",
          "state": {
            "ticket_id": "fixture-1001",
            "content": "Synthetic support ticket for protocol validation."
          },
          "image": {
            "url": "https://images.example.invalid/fixture.png"
          },
          "questions": {
            "department": {
              "type": "choice",
              "instructions": "Choose the best department.",
              "criteria": {
                "billing": "Billing questions",
                "technical": "Technical support"
              }
            },
            "escalate": {
              "type": "noul",
              "instructions": "Should this be escalated immediately?",
              "criteria": {
                "true": "Immediate escalation is needed",
                "false": "Immediate escalation is not needed"
              }
            },
            "severity": {
              "type": "score",
              "instructions": "Rate the severity from low to critical.",
              "criteria": ["low", "moderate", "high", "critical"]
            }
          }
        }
        """;

    private const string ValidResponseJson = """
        {
          "model": "decision-model",
          "request_id": "fixture-request-1",
          "answers": {
            "department": {
              "type": "choice",
              "choice": "billing",
              "confidence": 0.88,
              "probabilities": { "billing": 0.94, "technical": 0.06 }
            },
            "escalate": {
              "type": "noul",
              "noul": 0.99
            },
            "severity": {
              "type": "score",
              "score": 2.25,
              "confidence": 0.91,
              "legend": {
                "0": "low",
                "1": "moderate",
                "2": "high",
                "3": "critical"
              },
              "probabilities": { "0": 0.0, "1": 0.01, "2": 0.73, "3": 0.26 }
            }
          },
          "usage": { "input_tokens": 125 },
          "latency_ms": 52.9
        }
        """;

    [Fact]
    public void Constants_match_the_official_system_one_contract()
    {
        Assert.Equal("decision-model", BailianSystemOneProtocol.DefaultModel);
        Assert.EndsWith("/compatible-mode/v1/systemone", BailianSystemOneProtocol.Endpoint, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://llm-123.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/systemone", true)]
    [InlineData("https://dashscope.aliyuncs.com/compatible-mode/v1/systemone", false)]
    [InlineData("https://llm-123.cn-beijing.maas.aliyuncs.com.evil.invalid/compatible-mode/v1/systemone", false)]
    [InlineData("https://llm-123.cn-beijing.maas.aliyuncs.com@evil.invalid/compatible-mode/v1/systemone", false)]
    [InlineData("http://llm-123.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/systemone", false)]
    [InlineData("https://llm-123.cn-beijing.maas.aliyuncs.com:444/compatible-mode/v1/systemone", false)]
    [InlineData("https://llm-123.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/systemone?extra=1", false)]
    public void Only_the_official_workspace_endpoint_accepts_credentials(string value, bool allowed)
        => Assert.Equal(allowed, BailianSystemOneProtocol.IsEndpoint(value));

    [Fact]
    public void ReadModel_returns_the_public_model_id()
    {
        Assert.Equal("public-bailian-decision", BailianSystemOneProtocol.ReadModel(PublicRequestJson));
    }

    [Fact]
    public void BuildRequest_preserves_a_single_official_choice_criterion()
    {
        const string request = """{"model":"public","state":"fixture","questions":{"q":{"type":"choice","criteria":{"a":"Only option"}}}}""";
        var upstream = BailianSystemOneProtocol.BuildRequest(request, BailianSystemOneProtocol.DefaultModel);
        Assert.True(BailianSystemOneProtocol.IsValidResponse(upstream,
            """{"answers":{"q":{"type":"choice","choice":"a","confidence":1,"probabilities":{"a":1}}}}"""));
    }

    [Fact]
    public void BuildRequest_rewrites_only_model_and_preserves_official_request_fields()
    {
        var expected = JsonNode.Parse(PublicRequestJson)!.AsObject();
        expected["model"] = BailianSystemOneProtocol.DefaultModel;

        var actual = JsonNode.Parse(BailianSystemOneProtocol.BuildRequest(
            PublicRequestJson,
            BailianSystemOneProtocol.DefaultModel))!;

        Assert.True(JsonNode.DeepEquals(expected, actual));
    }

    [Theory]
    [InlineData("\"Synthetic state text.\"")]
    [InlineData("{\"conversation\":\"Synthetic state object.\"}")]
    [InlineData("[\"Synthetic state item.\"]")]
    public void BuildRequest_preserves_each_official_state_json_shape(string stateJson)
    {
        var request = JsonNode.Parse(PublicRequestJson)!.AsObject();
        request["state"] = JsonNode.Parse(stateJson);
        request["model"] = BailianSystemOneProtocol.DefaultModel;

        var actual = JsonNode.Parse(BailianSystemOneProtocol.BuildRequest(
            request.ToJsonString(),
            BailianSystemOneProtocol.DefaultModel))!;

        Assert.True(JsonNode.DeepEquals(request, actual));
    }

    [Fact]
    public void BuildRequest_preserves_the_official_multi_image_shape()
    {
        var request = JsonNode.Parse(PublicRequestJson)!.AsObject();
        request.Remove("image");
        request["images"] = new JsonArray(
            new JsonObject { ["url"] = "https://images.example.invalid/fixture-1.png" },
            new JsonObject { ["url"] = "https://images.example.invalid/fixture-2.png" });
        var expected = request.DeepClone().AsObject();
        expected["model"] = BailianSystemOneProtocol.DefaultModel;

        var actual = JsonNode.Parse(BailianSystemOneProtocol.BuildRequest(
            request.ToJsonString(),
            BailianSystemOneProtocol.DefaultModel))!;

        Assert.True(JsonNode.DeepEquals(expected, actual));
    }

    [Fact]
    public void IsValidResponse_accepts_all_official_answer_types()
    {
        var upstreamRequest = BailianSystemOneProtocol.BuildRequest(
            PublicRequestJson,
            BailianSystemOneProtocol.DefaultModel);

        Assert.True(BailianSystemOneProtocol.IsValidResponse(upstreamRequest, ValidResponseJson));
    }

    [Fact]
    public void IsValidResponse_rejects_a_missing_requested_answer()
    {
        var response = ParseValidResponse();
        response["answers"]!.AsObject().Remove("escalate");

        AssertInvalidResponse(response);
    }

    [Fact]
    public void IsValidResponse_rejects_an_answer_type_that_differs_from_its_question()
    {
        var response = ParseValidResponse();
        response["answers"]!["department"]!["type"] = "noul";

        AssertInvalidResponse(response);
    }

    [Fact]
    public void IsValidResponse_rejects_a_choice_outside_the_declared_criteria()
    {
        var response = ParseValidResponse();
        response["answers"]!["department"]!["choice"] = "refund";

        AssertInvalidResponse(response);
    }

    [Fact]
    public void IsValidResponse_rejects_a_noul_probability_outside_zero_to_one()
    {
        var response = ParseValidResponse();
        response["answers"]!["escalate"]!["noul"] = 1.01;

        AssertInvalidResponse(response);
    }

    [Fact]
    public void IsValidResponse_rejects_a_boolean_choice_instead_of_the_official_noul_number()
    {
        var response = ParseValidResponse();
        var answer = response["answers"]!["escalate"]!.AsObject();
        answer.Remove("noul");
        answer["choice"] = true;

        AssertInvalidResponse(response);
    }

    [Fact]
    public void IsValidResponse_rejects_a_score_outside_the_criteria_index_range()
    {
        var response = ParseValidResponse();
        response["answers"]!["severity"]!["score"] = 3.01;

        AssertInvalidResponse(response);
    }

    [Fact]
    public void IsValidResponse_rejects_probabilities_that_do_not_sum_to_one()
    {
        var response = ParseValidResponse();
        response["answers"]!["department"]!["probabilities"]!["billing"] = 0.99;

        AssertInvalidResponse(response);
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(1.01)]
    public void IsValidResponse_rejects_confidence_outside_zero_to_one(double confidence)
    {
        var response = ParseValidResponse();
        response["answers"]!["department"]!["confidence"] = confidence;

        AssertInvalidResponse(response);
    }

    [Theory]
    [InlineData("yes_no")]
    [InlineData("rating")]
    [InlineData("numerical")]
    public void BuildRequest_rejects_types_not_defined_by_the_official_contract(string type)
    {
        var request = JsonNode.Parse(PublicRequestJson)!.AsObject();
        request["questions"]!["department"]!["type"] = type;

        Assert.Throws<ArgumentException>(() => BailianSystemOneProtocol.BuildRequest(
            request.ToJsonString(),
            BailianSystemOneProtocol.DefaultModel));
    }

    [Fact]
    public void BuildRequest_rejects_malformed_json_with_a_documented_exception_type()
    {
        var exception = Record.Exception(() => BailianSystemOneProtocol.BuildRequest(
            "{ malformed",
            BailianSystemOneProtocol.DefaultModel));

        Assert.NotNull(exception);
        Assert.True(exception is JsonException or ArgumentException,
            $"Expected JsonException or ArgumentException, got {exception?.GetType().Name ?? "null"}.");
    }

    [Fact]
    public void ReadUsage_maps_input_tokens_without_fabricating_unreported_token_counts()
    {
        var usage = BailianSystemOneProtocol.ReadUsage(ValidResponseJson);

        Assert.Equal(new UsageTokens(125, null, null, null, null, null), usage);
    }

    [Fact]
    public void ReadUsage_keeps_missing_usage_unknown()
    {
        var response = ParseValidResponse();
        response.AsObject().Remove("usage");

        Assert.Equal(UsageTokens.Unknown, BailianSystemOneProtocol.ReadUsage(response.ToJsonString()));
    }

    private static JsonObject ParseValidResponse() => JsonNode.Parse(ValidResponseJson)!.AsObject();

    private static void AssertInvalidResponse(JsonObject response)
    {
        Assert.True(IsValidResponse(ParseValidResponse()), "The official response fixture must be accepted.");
        Assert.False(IsValidResponse(response));
    }

    private static bool IsValidResponse(JsonObject response) => BailianSystemOneProtocol.IsValidResponse(
        BailianSystemOneProtocol.BuildRequest(PublicRequestJson, BailianSystemOneProtocol.DefaultModel),
        response.ToJsonString());
}
