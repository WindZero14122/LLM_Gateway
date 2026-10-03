using LLMGateway.Core;
using LLMGateway.Core.Integrations;

namespace LLMGateway.Tests;

public sealed class DshReasoningEffortSynchronizerTests
{
    [Fact]
    public void Inserts_into_realistic_desktop_config()
    {
        const string yaml = "- id: llm-pi-ai\n  config:\n    providers:\n      llm-gateway:\n        models:\n          - id: alpha\n            name: Alpha\n";
        var result = Update(yaml, Model("alpha", ReasoningEffort.Low, ReasoningEffort.High));
        Assert.Contains("            reasoningEfforts:\n              low: low\n              high: high\n", result.Text);
        Assert.Equal(new DshReasoningEffortChange("alpha", "未声明", "low/high"), Assert.Single(result.Changes));
    }

    [Fact]
    public void Replaces_existing_multiline_block()
    {
        const string yaml = "- id: llm-pi-ai\n  config:\n    providers:\n      llm-gateway:\n        models:\n          - id: alpha\n            reasoningEfforts:\n              low: low\n              max: max\n            note: keep\n";
        var result = Update(yaml, Model("alpha", ReasoningEffort.Medium));
        Assert.Contains("            reasoningEfforts:\n              medium: medium\n            note: keep\n", result.Text);
        Assert.Equal("low/max", Assert.Single(result.Changes).Previous);
    }

    [Fact]
    public void Replaces_false_with_efforts_and_efforts_with_false()
    {
        const string yaml = "- id: llm-pi-ai\n  config:\n    providers:\n      llm-gateway:\n        models:\n          - id: alpha\n            reasoningEfforts: false\n          - id: beta\n            reasoningEfforts:\n              high: high\n";
        var result = DshReasoningEffortSynchronizer.Update(yaml, "llm-gateway", new[]
        {
            Model("alpha", ReasoningEffort.Max), Model("beta", ReasoningEffort.None)
        });
        Assert.Contains("            reasoningEfforts:\n              max: max\n", result.Text);
        Assert.Contains("            reasoningEfforts: false\n", result.Text);
        Assert.Equal(new[] { "false", "high" }, result.Changes.Select(static change => change.Previous));
        Assert.Equal(new[] { "max", "false" }, result.Changes.Select(static change => change.Updated));
    }

    [Fact]
    public void Missing_model_returns_original_text()
    {
        const string yaml = "- id: llm-pi-ai\n  config:\n    providers:\n      llm-gateway:\n        models:\n          - id: alpha\n";
        var result = Update(yaml, Model("absent", ReasoningEffort.Low));
        Assert.Same(yaml, result.Text);
        Assert.Empty(result.Changes);
    }

    [Fact]
    public void Already_synchronized_entry_is_omitted_from_changes()
    {
        const string yaml = "- id: llm-pi-ai\n  config:\n    providers:\n      llm-gateway:\n        models:\n          - id: alpha\n            reasoningEfforts:\n              low: low\n              high: high\n";
        var result = Update(yaml, Model("alpha", ReasoningEffort.High, ReasoningEffort.Low));
        Assert.Same(yaml, result.Text);
        Assert.Empty(result.Changes);
    }

    [Theory]
    [InlineData("\n", true)]
    [InlineData("\r\n", false)]
    public void Preserves_crlf_and_final_newline_state(string newline, bool finalNewline)
    {
        var yaml = string.Join(newline, new[]
        {
            "- id: llm-pi-ai", "  config:", "    providers:", "      llm-gateway:", "        models:", "          - id: alpha"
        }) + (finalNewline ? newline : string.Empty);
        var result = Update(yaml, Model("alpha", ReasoningEffort.Low));
        Assert.Equal(finalNewline, result.Text.EndsWith(newline, StringComparison.Ordinal));
        Assert.DoesNotContain("\n", newline == "\r\n" ? result.Text.Replace("\r\n", string.Empty, StringComparison.Ordinal) : string.Empty);
        Assert.DoesNotContain("\r", newline == "\n" ? result.Text : string.Empty);
    }

    [Fact]
    public void Inserts_at_eof_without_changing_missing_final_newline()
    {
        const string yaml = "- id: llm-pi-ai\r\n  config:\r\n    providers:\r\n      llm-gateway:\r\n        models:\r\n          - id: alpha";
        var result = Update(yaml, Model("alpha", ReasoningEffort.Low));
        Assert.EndsWith("              low: low", result.Text, StringComparison.Ordinal);
        Assert.False(result.Text.EndsWith("\r\n", StringComparison.Ordinal));
    }

    [Fact]
    public void Accepts_quoted_provider_and_model_ids()
    {
        const string yaml = "- id: 'llm-pi-ai'\n  config:\n    providers:\n      \"llm-gateway\":\n        models:\n          - id: 'public/model:one'\n";
        var result = DshReasoningEffortSynchronizer.Update(yaml, "llm-gateway", new[] { Model("public/model:one", ReasoningEffort.XHigh) });
        Assert.Contains("              xhigh: xhigh", result.Text);
        Assert.Single(result.Changes);
    }

    [Fact]
    public void Duplicate_matching_model_ids_throw()
    {
        const string yaml = "- id: llm-pi-ai\n  config:\n    providers:\n      llm-gateway:\n        models:\n          - id: alpha\n          - id: alpha\n";
        Assert.Throws<InvalidDataException>(() => Update(yaml, Model("alpha", ReasoningEffort.Low)));
    }

    [Theory]
    [InlineData("        models: nope\n")]
    [InlineData("        models:\n          alpha: true\n")]
    public void Malformed_models_block_throws(string models)
    {
        var yaml = "- id: llm-pi-ai\n  config:\n    providers:\n      llm-gateway:\n" + models;
        Assert.Throws<InvalidDataException>(() => Update(yaml, Model("alpha", ReasoningEffort.Low)));
    }

    [Fact]
    public void Leaves_unrelated_providers_and_models_untouched()
    {
        const string yaml = "- id: llm-pi-ai\n  config:\n    providers:\n      other:\n        models:\n          - id: alpha\n            note: untouched\n      llm-gateway:\n        models:\n          - id: alpha\n            note: target\n";
        var result = Update(yaml, Model("alpha", ReasoningEffort.Low));
        Assert.Contains("      other:\n        models:\n          - id: alpha\n            note: untouched\n", result.Text);
        Assert.Contains("            note: target\n            reasoningEfforts:\n", result.Text);
    }

    private static DshReasoningEffortUpdate Update(string yaml, DshReasoningEffortModel model) =>
        DshReasoningEffortSynchronizer.Update(yaml, "llm-gateway", new[] { model });

    private static DshReasoningEffortModel Model(string id, params ReasoningEffort[] efforts) => new(id, efforts);
}
