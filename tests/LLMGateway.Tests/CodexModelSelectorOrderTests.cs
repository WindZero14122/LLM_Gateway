using System.Text.Json.Nodes;
using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class CodexModelSelectorOrderTests
{
    [Fact]
    public void Serialize_and_deserialize_ignore_blanks_and_duplicates()
    {
        var serialized = CodexModelSelectorOrder.Serialize(["beta", "", "alpha", "beta"]);

        Assert.Equal(["beta", "alpha"], CodexModelSelectorOrder.Deserialize(serialized));
        Assert.Empty(CodexModelSelectorOrder.Deserialize("not-json"));
    }

    [Fact]
    public void ResolveOrder_places_saved_available_models_first_and_appends_new_models()
    {
        var resolved = CodexModelSelectorOrder.ResolveOrder(
            ["alpha", "beta", "gamma", "new"],
            """["stale","gamma","alpha"]""");

        Assert.Equal(["gamma", "alpha", "beta", "new"], resolved);
    }

    [Fact]
    public void ResolveOrder_with_cleared_order_restores_available_catalog_order()
    {
        var resolved = CodexModelSelectorOrder.ResolveOrder(
            ["alpha", "beta", "gamma"],
            serializedOrder: null);

        Assert.Equal(["alpha", "beta", "gamma"], resolved);
    }

    [Fact]
    public void Apply_reorders_rows_rewrites_priority_and_preserves_model_metadata()
    {
        const string catalog = """
            {"revision":"sentinel","models":[
              {"slug":"alpha","display_name":"Alpha","priority":7,"nested":{"kept":true}},
              {"slug":"beta","display_name":"Beta","priority":8},
              {"slug":"gamma","display_name":"Gamma","priority":9}
            ]}
            """;

        var ordered = JsonNode.Parse(CodexModelSelectorOrder.Apply(
            catalog,
            """["gamma","alpha"]"""))!.AsObject();
        var models = ordered["models"]!.AsArray();

        Assert.Equal("sentinel", ordered["revision"]!.GetValue<string>());
        Assert.Equal(["gamma", "alpha", "beta"], models.Select(static model => model!["slug"]!.GetValue<string>()));
        Assert.Equal([0, 1, 2], models.Select(static model => model!["priority"]!.GetValue<int>()));
        Assert.Equal("Alpha", models[1]!["display_name"]!.GetValue<string>());
        Assert.True(models[1]!["nested"]!["kept"]!.GetValue<bool>());
    }

    [Fact]
    public void Apply_without_saved_order_preserves_catalog_json_exactly()
    {
        const string catalog = """{"models":[{"slug":"alpha","priority":7}]}""";

        Assert.Equal(catalog, CodexModelSelectorOrder.Apply(catalog, null));
        Assert.Equal(catalog, CodexModelSelectorOrder.Apply(catalog, "[]"));
    }
}
