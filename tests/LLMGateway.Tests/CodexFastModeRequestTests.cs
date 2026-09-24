using System.Text.Json;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexFastModeRequestTests
{
    [Fact]
    public void Enabled_fast_mode_uses_oauth_compatible_priority_alias()
    {
        var result = CodexFastModeRequest.Apply("{\"model\":\"gpt-test\",\"input\":[]}", useFastMode: true);

        using var document = JsonDocument.Parse(result);
        Assert.Equal("priority", document.RootElement.GetProperty("service_tier").GetString());
    }

    [Fact]
    public void Enabled_fast_mode_overrides_existing_tier_without_duplicate_case_variants()
    {
        var result = CodexFastModeRequest.Apply("{\"model\":\"gpt-test\",\"service_tier\":\"default\",\"SERVICE_TIER\":\"flex\"}", useFastMode: true);

        using var document = JsonDocument.Parse(result);
        Assert.Equal("priority", document.RootElement.GetProperty("service_tier").GetString());
        Assert.Equal(1, document.RootElement.EnumerateObject().Count(property => string.Equals(property.Name, "service_tier", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void Disabled_fast_mode_preserves_the_original_json_and_explicit_tier()
    {
        const string rawJson = "{ \"service_tier\": \"default\", \"model\": \"gpt-test\" }";

        var result = CodexFastModeRequest.Apply(rawJson, useFastMode: false);

        Assert.Same(rawJson, result);
        using var document = JsonDocument.Parse(result);
        Assert.Equal("default", document.RootElement.GetProperty("service_tier").GetString());
    }
}
