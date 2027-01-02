using LLMGateway.App;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;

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
        Assert.Empty(catalog.SelectedModels());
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
        Assert.Equal("discovery metadata", Assert.Single(recovered.SelectedModels()).Metadata);
        Assert.Equal(2, recovered.CaptureSelection().Count);

        recovered.ReplaceSnapshot([new("First", "Refreshed First", "new"), new("FIRST", "Duplicate")]);
        Assert.Equal("new", Assert.Single(recovered.SelectedModels()).Metadata);
        recovered.SetSelected("FIRST", false);
        Assert.Empty(recovered.SelectedModels());
        Assert.Single(recovered.CaptureSelection());
    }

    [Fact]
    public void Enter_stages_canonical_catalog_matches_and_new_ids_without_duplicates()
    {
        var catalog = Create("Beta");
        var alpha = new Model("Alpha", "A Friendly Name", "upstream metadata");
        var beta = new Model("Beta", "Beta");
        catalog.ReplaceSnapshot([alpha, beta]);

        Assert.Empty(catalog.Filter("MoDeL-X"));
        Assert.Equal(new[] { beta }, catalog.SelectedModels()); // filtering alone does not stage
        var result = catalog.StageIds(" alpha , BETA, model-x， MODEL-X , model-y\n ", id => new Model(id, id));
        Assert.Equal((3, 1, 0), result);
        Assert.Equal(new[] { "Alpha", "Beta", "model-x", "model-y" }, catalog.SelectedModels().Select(model => model.Id));
        Assert.Same(alpha, catalog.SelectedModels().First());
        Assert.Equal(4, catalog.AvailableSelectionCount);
        Assert.Equal((0, 2, 0), catalog.StageIds(" ALPHA,MODEL-X ", id => new Model(id, id)));
        Assert.Equal(4, catalog.Count);
    }

    [Fact]
    public void Enter_works_without_catalog_and_ignores_blank_and_invalid_tokens()
    {
        var catalog = Create();
        Assert.Equal((0, 0, 0), catalog.StageIds(" ,，\r\n  ", id => new Model(id, id)));
        Assert.Equal((1, 0, 2), catalog.StageIds("Display Name, bad\tID, custom/id ", id => new Model(id, id)));
        Assert.Equal("custom/id", Assert.Single(catalog.SelectedModels()).Id);
        Assert.Equal("custom/id", Assert.Single(catalog.Filter("CUSTOM")).Id);
        catalog.SetSelected("custom/id", false);
        Assert.Empty(catalog.SelectedModels());
    }

    [Fact]
    public void Entered_rows_survive_refresh_and_recovery_without_importing_unsubmitted_filter_text()
    {
        var catalog = Create();
        catalog.ReplaceSnapshot([new("existing", "From upstream"), new("vanished", "Old discovery")]);
        catalog.SetSelected("vanished", true);
        catalog.StageIds("existing, entered", id => new Model(id, id));
        Assert.Empty(catalog.Filter("never-submitted"));

        var recovered = new ModelImportCatalog<Model>(
            static model => model.Id, static model => model.Name, catalog.CaptureSelection(), catalog.CaptureEntered());
        Assert.Equal(new[] { "existing", "entered" }, recovered.SelectedModels().Select(model => model.Id));
        Assert.False(recovered.IsSelected("never-submitted"));
        recovered.ReplaceSnapshot([new("Entered", "Now discoverable", "new metadata")]);
        Assert.Equal("new metadata", Assert.Single(recovered.Filter("ENTereD")).Metadata);
        recovered.ReplaceSnapshot([]);
        Assert.Equal("new metadata", Assert.Single(recovered.Filter("ENTereD")).Metadata);
        Assert.Equal(2, recovered.Count);
        recovered.SetSelected("entered", false);
        Assert.Equal("existing", Assert.Single(recovered.SelectedModels()).Id);
    }

    [Fact]
    public void Entered_commandcode_model_retains_its_import_name_endpoints_and_context_during_refresh()
    {
        var entry = new CommandCodeModelCatalogEntry("gpt-test", "Plain Name", ["/v1/responses"], 96_000);
        var model = OAuthModelOption.FromCommandCode(entry);
        var catalog = new ModelImportCatalog<OAuthModelOption>(
            static item => item.Id, static item => item.DisplayName, []);
        catalog.ReplaceSnapshot([model]);
        catalog.StageIds("GPT-TEST, manual", id => new OAuthModelOption(id, id));

        catalog.ReplaceSnapshot([]);
        var recovered = new ModelImportCatalog<OAuthModelOption>(
            static item => item.Id, static item => item.DisplayName, catalog.CaptureSelection(), catalog.CaptureEntered());
        recovered.ReplaceSnapshot([OAuthModelOption.FromCommandCode(new("other", "Other", ["/v1/messages"], 32_000))]);
        var entered = Assert.Single(recovered.SelectedModels(), item => item.Id == entry.Id);
        Assert.Equal("Plain Name (gpt-test)", entered.DisplayName);
        var imported = Assert.IsType<CommandCodeModelCatalogEntry>(entered.CommandCodeEntry);
        Assert.Same(entry, imported);
        Assert.Equal("Plain Name", imported.Name);
        Assert.Equal("/v1/responses", Assert.Single(imported.SupportedEndpoints));
        Assert.Equal(96_000, imported.ContextLength);
        Assert.Null(Assert.Single(recovered.SelectedModels(), static item => item.Id == "manual").CommandCodeEntry);

        var newer = new CommandCodeModelCatalogEntry(entry.Id, "New Name", ["/v1/chat/completions"], 128_000);
        recovered.ReplaceSnapshot([OAuthModelOption.FromCommandCode(newer)]);
        Assert.Same(newer, Assert.Single(recovered.SelectedModels(), item => item.Id == entry.Id).CommandCodeEntry);
    }

    [Fact]
    public void Enter_gesture_ignores_ime_commit_and_requires_focus_to_hold_until_key_release()
    {
        var gesture = new ModelImportEnterGesture();
        Assert.False(gesture.Begin(physicalEnter: false, repeated: false, now: 0));
        Assert.False(gesture.Release(physicalEnter: true));

        gesture.CompositionStarted();
        Assert.False(gesture.Begin(physicalEnter: true, repeated: false, now: 100));
        gesture.CompositionEnded(120);
        Assert.False(gesture.Release(physicalEnter: true));
        Assert.False(gesture.Begin(physicalEnter: true, repeated: false, now: 130));
        Assert.False(gesture.Release(physicalEnter: true));

        Assert.True(gesture.Begin(physicalEnter: true, repeated: false, now: 250));
        Assert.False(gesture.Begin(physicalEnter: true, repeated: true, now: 260));
        Assert.True(gesture.Release(physicalEnter: true));
        Assert.False(gesture.Release(physicalEnter: true));

        Assert.True(gesture.Begin(physicalEnter: true, repeated: false, now: 270));
        gesture.Cancel();
        Assert.False(gesture.Release(physicalEnter: true));

        Assert.True(gesture.Begin(physicalEnter: true, repeated: false, now: 300));
        gesture.CompositionStarted();
        gesture.CompositionEnded(310);
        Assert.False(gesture.Release(physicalEnter: true));
    }

    [Fact]
    public void CollectExistingUpstreamIds_filters_by_provider_ignores_blanks_and_deduplicates()
    {
        StoredProviderModel Row(string id, string providerId, string upstreamId)
            => new(id, providerId, upstreamId, upstreamId, "{}", true, 0);

        var rows = new[]
        {
            Row("m1", "prov-a", "gpt-4.1"),
            Row("m2", "PROV-A", "GPT-4.1"),
            Row("m3", "prov-a", "claude-3.7"),
            Row("m4", "prov-a", "   "),
            Row("m5", "prov-b", "gemini-2.5"),
        };

        var existing = ModelImportCatalog.CollectExistingUpstreamIds(rows, "prov-a");
        Assert.Equal(new[] { "gpt-4.1", "claude-3.7" }, existing);

        var catalog = new ModelImportCatalog<OAuthModelOption>(
            static model => model.Id,
            static model => model.DisplayName,
            existing);
        catalog.ReplaceSnapshot([
            new OAuthModelOption("GPT-4.1", "GPT-4.1"),
            new OAuthModelOption("new-model", "New Model"),
            new OAuthModelOption("gemini-2.5", "Gemini 2.5"),
        ]);

        Assert.True(catalog.IsSelected("GPT-4.1"));
        Assert.False(catalog.IsSelected("new-model"));
        Assert.False(catalog.IsSelected("gemini-2.5"));
        Assert.Equal(new[] { "GPT-4.1" }, catalog.SelectedModels().Select(static model => model.Id));
        Assert.Equal(3, catalog.Filter(string.Empty).Count);
        Assert.DoesNotContain(catalog.Filter(string.Empty), static model => model.Id == "claude-3.7");
    }
}
