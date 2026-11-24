using System.Text.Json;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class OAuthQuotaEstimateResponseParserTests
{
    private const string Estimate = """
        {
          "estimatedCycleLimitCny": 12.5,
          "observedPercentDelta": 2,
          "gatewayCostCny": 0.25,
          "unknownAttemptCount": 0,
          "sampleCount": 2,
          "observedFromUtc": "2026-11-24T01:00:00Z",
          "observedToUtc": "2026-11-24T02:00:00Z",
          "windowMinutes": 300,
          "resetsAtUtc": "2026-11-24T05:00:00Z",
          "confidence": "中"
        }
        """;

    [Fact]
    public void Nested_metadata_takes_precedence_over_legacy_top_level_flags()
    {
        using var document = JsonDocument.Parse($$"""
            { "primary": {
                "estimatedCycleLimitCny": 12.5,
                "observedPercentDelta": 2,
                "gatewayCostCny": 0.25,
                "unknownAttemptCount": 0,
                "sampleCount": 2,
                "observedFromUtc": "2026-11-24T01:00:00Z",
                "observedToUtc": "2026-11-24T02:00:00Z",
                "quality": "conservative",
                "isHistorical": true,
                "isLowerBound": true,
                "metadata": { "quality": "complete", "isHistorical": false, "warnings": ["measured"] }
              }
            }
            """);

        var window = OAuthQuotaEstimateResponseParser.ParseWindow(document.RootElement, "primary");

        Assert.NotNull(window);
        Assert.Equal("complete", window!.Quality);
        Assert.False(window.IsHistorical);
        Assert.Equal(["measured"], window.Warnings);
    }

    [Fact]
    public void Legacy_response_without_metadata_maps_lower_bound_to_conservative()
    {
        using var document = JsonDocument.Parse($$"""
            { "primary": {
                "estimatedCycleLimitCny": 12.5,
                "observedPercentDelta": 2,
                "gatewayCostCny": 0.25,
                "observedFromUtc": "2026-11-24T01:00:00Z",
                "observedToUtc": "2026-11-24T02:00:00Z",
                "isHistorical": true,
                "isLowerBound": true
              }
            }
            """);

        var window = OAuthQuotaEstimateResponseParser.ParseWindow(document.RootElement, "primary");

        Assert.NotNull(window);
        Assert.Equal("conservative", window!.Quality);
        Assert.True(window.IsHistorical);
    }

    [Fact]
    public void Legacy_complete_response_without_quality_flags_is_not_marked_conservative()
    {
        using var document = JsonDocument.Parse($$"""
            { "primary": {
                "estimatedCycleLimitCny": 12.5,
                "observedPercentDelta": 2,
                "gatewayCostCny": 0.25,
                "observedFromUtc": "2026-11-24T01:00:00Z",
                "observedToUtc": "2026-11-24T02:00:00Z",
                "isLowerBound": false
              }
            }
            """);

        var window = OAuthQuotaEstimateResponseParser.ParseWindow(document.RootElement, "primary");

        Assert.NotNull(window);
        Assert.Equal("complete", window!.Quality);
        Assert.False(window.IsHistorical);
    }

    [Fact]
    public void Nested_metadata_exposes_pricing_coverage_counts()
    {
        using var document = JsonDocument.Parse("""
            { "primary": {
                "estimatedCycleLimitCny": 12.5,
                "observedPercentDelta": 2,
                "gatewayCostCny": 0.25,
                "observedFromUtc": "2026-11-24T01:00:00Z",
                "observedToUtc": "2026-11-24T02:00:00Z",
                "metadata": {
                  "quality": "conservative",
                  "confidence": "低",
                  "fullyPricedAttemptCount": 2,
                  "partiallyPricedAttemptCount": 1,
                  "unpricedAttemptCount": 3,
                  "unattributedAttemptCount": 4,
                  "warnings": ["partial_pricing_detected"]
                }
              }
            }
            """);

        var window = OAuthQuotaEstimateResponseParser.ParseWindow(document.RootElement, "primary");

        Assert.NotNull(window);
        Assert.Equal(2, window!.FullyPricedAttemptCount);
        Assert.Equal(1, window.PartiallyPricedAttemptCount);
        Assert.Equal(3, window.UnpricedAttemptCount);
        Assert.Equal(4, window.UnattributedAttemptCount);
    }
}
