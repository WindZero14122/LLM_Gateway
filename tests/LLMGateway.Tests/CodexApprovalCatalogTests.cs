using System.Text.Json.Nodes;
using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class CodexApprovalCatalogTests
{
    [Fact]
    public void Hidden_reviewer_retains_native_instructions_and_metadata_verbatim()
    {
        const string bundled = """{"models":[{"slug":"gpt-test"},{"slug":"codex-auto-review","visibility":"hide","context_window":272000,"base_instructions":"native policy","model_messages":{"instructions_template":"native template"},"node_repl_auto_review_required":false}]}""";
        const string gateway = """{"models":[{"slug":"gpt-test"},{"slug":"codex-auto-review","visibility":"hide","context_window":999999,"base_instructions":"must not replace"}]}""";
        var actual = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!["models"]![1];
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(bundled)!["models"]![1], actual));
    }

    [Theory]
    [InlineData("list")]
    [InlineData("hide")]
    public void Reviewer_is_never_generated_from_an_ordinary_template(string visibility)
    {
        var bundled = visibility == "hide"
            ? """{"models":[{"slug":"gpt-test"}]}"""
            : """{"models":[{"slug":"gpt-test"},{"slug":"codex-auto-review","visibility":"list"}]}""";
        const string gateway = """{"models":[{"slug":"gpt-test"},{"slug":"codex-auto-review","visibility":"hide"}]}""";
        var models = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!["models"]!.AsArray();
        Assert.Single(models);
        Assert.Equal("gpt-test", models[0]!["slug"]!.GetValue<string>());
    }

    [Fact]
    public void Unroutable_native_reviewer_is_filtered()
    {
        const string bundled = """{"models":[{"slug":"gpt-test"},{"slug":"codex-auto-review","visibility":"hide"}]}""";
        const string gateway = """{"models":[{"slug":"gpt-test"}]}""";
        Assert.Single(JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!["models"]!.AsArray());
    }

    [Theory]
    [InlineData("codex-auto-review")]
    [InlineData("Reviewer")]
    [InlineData("hidden-model")]
    public void Internal_and_hidden_models_cannot_be_selected_as_normal_models(string selection)
    {
        const string catalog = """{"models":[{"slug":"codex-auto-review","display_name":"Reviewer","visibility":"hide"},{"slug":"hidden-model","visibility":"hide"},{"slug":"visible-model"}]}""";
        Assert.Null(CodexModelIdAlias.ResolveCatalogSlug(selection, catalog));
        Assert.Equal("visible-model", CodexModelIdAlias.ResolveCatalogSlug("visible-model", catalog));
    }

    [Fact]
    public void Ordinary_routed_models_never_inherit_reviewer_instructions()
    {
        const string bundled = """{"models":[{"slug":"codex-auto-review","visibility":"hide","base_instructions":"reviewer policy"},{"slug":"gpt-test","base_instructions":"coding instructions"}]}""";
        const string gateway = """{"models":[{"slug":"vendor"}]}""";
        var model = Assert.Single(JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!["models"]!.AsArray());
        Assert.Equal("coding instructions", model!["base_instructions"]!.GetValue<string>());
    }

    [Fact]
    public void Diagnostics_distinguish_local_preparation_from_runtime_verification()
    {
        var local = CodexApprovalConfigurationInspector.Inspect("approvals_reviewer = 'auto_review'\n");
        var prepared = CodexApprovalDiagnostics.Describe(local, true, "Available", true);
        Assert.Contains("隐藏审批模型已准备", prepared);
        Assert.Contains("实际审批尚未验证", prepared);
        Assert.Contains("多个 Codex OAuth", CodexApprovalDiagnostics.Describe(local, true, "Ambiguous", false));
        Assert.DoesNotContain("隐藏审批模型已准备", CodexApprovalDiagnostics.Describe(local, false, "Available", true));
    }
}
