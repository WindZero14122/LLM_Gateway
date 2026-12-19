using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class ModelImportCatalogTests
{
    private sealed record Model(string Id, string Name, string Metadata = "");
    private static ModelImportCatalog<Model> Create(params string[] ids)
        => new(static model => model.Id, static model => model.Name, ids);

    [Fact]
    public void Search_trims_and_matches_model_id_or_display_name_without_adding_a_selection()
    {
        var catalog = Create();
        var a = new Model("provider-alpha", "Quiet Model");
        var b = new Model("other", "Alpha Visual");
        catalog.ReplaceSnapshot([a, b]);
        Assert.Equal(new[] { a, b }, catalog.Filter("  ALPHA  "));
        Assert.Equal(new[] { a }, catalog.Filter("QUIET"));
        Assert.Equal(new[] { a, b }, catalog.Filter("   "));
        Assert.Empty(catalog.Filter("not there"));
        Assert.Empty(catalog.SelectedFromSnapshot());
    }

    [Fact]
    public void Hidden_selections_persist_and_recovery_keeps_ids_missing_temporarily_but_never_imports_them()
    {
        var catalog = Create();
        catalog.ReplaceSnapshot([new("first", "First"), new("other", "Other")]);
        catalog.SetSelected("FIRST", true);
        Assert.Single(catalog.Filter("other"));
        catalog.SetSelected("other", true);
        Assert.Equal(2, catalog.AvailableSelectionCount);

        var recovered = Create(catalog.CaptureSelection().ToArray());
        recovered.ReplaceSnapshot([new("other", "Current Other", "discovery metadata")]);
        Assert.Equal("discovery metadata", Assert.Single(recovered.SelectedFromSnapshot()).Metadata);
        Assert.Equal(2, recovered.CaptureSelection().Count);

        recovered.ReplaceSnapshot([new("First", "Refreshed First", "new"), new("FIRST", "Duplicate")]);
        Assert.Equal("new", Assert.Single(recovered.SelectedFromSnapshot()).Metadata);
        recovered.SetSelected("FIRST", false);
        Assert.Empty(recovered.SelectedFromSnapshot());
        Assert.Single(recovered.CaptureSelection());
    }
}
