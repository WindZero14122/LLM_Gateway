using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class RacePoolUiRuleAndCoordinatorTests
{
    [Theory]
    [InlineData(0, 2, 1, 120, -120)]
    [InlineData(0, 2, 2, 120, -120)]
    [InlineData(0, 2, 3, 120, 0)]
    [InlineData(2, 0, 0, 80, 80)]
    [InlineData(2, 0, 1, 80, 80)]
    [InlineData(2, 0, 2, 80, 0)]
    [InlineData(1, 1, 0, 100, 0)]
    public void Preview_shifts_only_crossed_items_by_source_height(int from, int to, int index, double height, double expected)
        => Assert.Equal(expected, RacePoolDragRules.PreviewOffset(from, to, index, height));

    [Fact]
    public void Member_drop_requires_same_pool_stage_and_complete_unique_known_order()
    {
        var all = new[] { "a", "b", "c" };
        Assert.True(RacePoolDragRules.ValidateDrop(DragKind.Member, ["a"], ["b", "a", "c"], all, "pool", "pool", RaceMemberStage.Competition, RaceMemberStage.Competition).IsValid);
        Assert.Equal(RacePoolDropRejection.CrossPool, RacePoolDragRules.ValidateDrop(DragKind.Member, ["a"], all, all, "one", "two", RaceMemberStage.Competition, RaceMemberStage.Competition).Rejection);
        Assert.Equal(RacePoolDropRejection.CrossStage, RacePoolDragRules.ValidateDrop(DragKind.Member, ["a"], all, all, "pool", "pool", RaceMemberStage.Competition, RaceMemberStage.Fallback).Rejection);
        Assert.Equal(RacePoolDropRejection.DuplicateId, RacePoolDragRules.ValidateDrop(DragKind.Member, ["a", "a"], all, all, "pool", "pool", RaceMemberStage.Competition, RaceMemberStage.Competition).Rejection);
        Assert.Equal(RacePoolDropRejection.UnknownId, RacePoolDragRules.ValidateDrop(DragKind.Member, ["z"], all, all, "pool", "pool", RaceMemberStage.Competition, RaceMemberStage.Competition).Rejection);
        Assert.Equal(RacePoolDropRejection.MissingId, RacePoolDragRules.ValidateDrop(DragKind.Member, ["a"], ["a", "b"], all, "pool", "pool", RaceMemberStage.Competition, RaceMemberStage.Competition).Rejection);
    }

    [Fact]
    public void Pool_drop_requires_complete_mapping_id_permutation()
    {
        var all = new[] { "race-a", "race-b" };
        Assert.True(RacePoolDragRules.ValidateDrop(DragKind.Pool, ["race-a"], ["race-b", "race-a"], all).IsValid);
        Assert.Equal(RacePoolDropRejection.DuplicateId, RacePoolDragRules.ValidateDrop(DragKind.Pool, ["race-a"], ["race-a", "race-a"], all).Rejection);
        Assert.Equal(RacePoolDropRejection.UnknownId, RacePoolDragRules.ValidateDrop(DragKind.Pool, ["race-a"], ["race-a", "other"], all).Rejection);
        Assert.Equal(RacePoolDropRejection.MissingId, RacePoolDragRules.ValidateDrop(DragKind.Pool, ["race-a"], ["race-a"], all).Rejection);
    }

    [Fact]
    public void Pointer_y_maps_to_midpoint_insertion_index()
    {
        var bounds = new[] { new RacePoolItemBounds("a", 0, 20), new RacePoolItemBounds("b", 20, 40) };
        Assert.Equal(0, RacePoolDragRules.GetInsertionIndex(9, bounds));
        Assert.Equal(1, RacePoolDragRules.GetInsertionIndex(10, bounds));
        Assert.Equal(2, RacePoolDragRules.GetInsertionIndex(50, bounds));
    }

    [Fact]
    public async Task Commands_run_serially_in_submission_order()
    {
        var repository = new FakeRepository(Snapshot());
        var coordinator = new RacePoolMutationCoordinator(repository);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = coordinator.ExecuteAsync(async _ =>
        {
            repository.Calls.Add("operation:first");
            entered.SetResult();
            await release.Task;
            return 1;
        });
        await entered.Task;
        var second = coordinator.ExecuteAsync(_ =>
        {
            repository.Calls.Add("operation:second");
            return Task.FromResult(2);
        });
        release.SetResult();
        Assert.Equal(1, await first);
        Assert.Equal(2, await second);
        Assert.Equal(new[] { "initialize", "load", "operation:first", "initialize", "load", "operation:second" }, repository.Calls);
    }

    [Fact]
    public async Task Reorder_uses_latest_snapshot_and_preserves_mapping_fields()
    {
        var original = Snapshot(exposed: [
            RaceMapping("one", 20, "other-json", false),
            RaceMapping("two", 10, "keep-json", true)]);
        var latestOne = RaceMapping("one", 99, "fresh-json", true);
        var repository = new FakeRepository(original);
        repository.Snapshot = original with { ExposedModels = [latestOne, original.ExposedModels[1]] };
        var result = await new RacePoolMutationCoordinator(repository).ReorderPoolsAsync(["two", "one"]);

        var patchedOne = repository.Reordered.Single(model => model.Id == "one");
        Assert.Equal("fresh-json", patchedOne.RaceConfigJson);
        Assert.True(patchedOne.Enabled);
        Assert.Equal(10, repository.Snapshot.ExposedModels.Single(model => model.Id == "one").SortOrder);
        Assert.Equal(0, repository.Snapshot.ExposedModels.Single(model => model.Id == "two").SortOrder);
        Assert.Equal(10, result.ExposedModels.Single(model => model.Id == "one").SortOrder);
        Assert.Contains("reorder", repository.Calls);
    }

    [Theory]
    [MemberData(nameof(InvalidOrders))]
    public async Task Reorder_rejects_duplicate_unknown_or_missing_ids(string[] order)
    {
        var repository = new FakeRepository(Snapshot(exposed: [RaceMapping("one", 0), RaceMapping("two", 10)]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new RacePoolMutationCoordinator(repository).ReorderPoolsAsync(order));
        Assert.DoesNotContain("reorder", repository.Calls);
    }

    public static IEnumerable<object[]> InvalidOrders =>
    [
        [new[] { "one", "one" }],
        [new[] { "one", "unknown" }],
        [new[] { "one" }]
    ];

    [Fact]
    public async Task Delete_calls_atomic_race_pool_delete_only()
    {
        var repository = new FakeRepository(Snapshot(
            exposed: [new StoredExposedModel("race-exposed", "race-exposed", "race-exposed", "Race", null, null, true, 0, "pool-id")],
            pools: [new StoredRacePool("pool-id", "pool", true, [])]));
        await new RacePoolMutationCoordinator(repository).DeletePoolAsync("race-exposed");
        Assert.Contains("delete-pool:pool-id", repository.Calls);
        Assert.Empty(repository.Upserted);
    }

    [Fact]
    public async Task Failed_command_does_not_block_following_command()
    {
        var repository = new FakeRepository(Snapshot(exposed: [RaceMapping("one", 0)]));
        var coordinator = new RacePoolMutationCoordinator(repository);
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.ExecuteAsync<int>(_ => throw new InvalidOperationException("boom")));
        var result = await coordinator.ExecuteAsync(_ => Task.FromResult(42));
        Assert.Equal(42, result);
    }

    [Fact]
    public async Task Add_member_preserves_existing_enabled_state()
    {
        var repository = CreateMemberRepository();
        var result = await new RacePoolMutationCoordinator(repository).AddMembersAsync("pool", ["new-model"], RaceMemberStage.Competition);
        var members = result.RacePools.Single().Members;
        Assert.False(members.Single(member => member.ProviderModelId == "existing").IsEnabled);
        Assert.True(members.Single(member => member.ProviderModelId == "new-model").IsEnabled);
    }

    [Fact]
    public async Task Reorder_members_changes_only_requested_group_priorities()
    {
        var repository = CreateMemberRepository(withFallback: true);
        var result = await new RacePoolMutationCoordinator(repository).ReorderMembersAsync(
            "race-exposed", RaceMemberStage.Competition, ["member-second", "member-existing"]);
        var pool = result.RacePools.Single();
        Assert.Equal(0, pool.Members.Single(member => member.ProviderModelId == "second").Priority);
        Assert.Equal(10, pool.Members.Single(member => member.ProviderModelId == "existing").Priority);
        Assert.Equal(30, pool.Members.Single(member => member.ProviderModelId == "fallback").Priority);
        Assert.False(pool.Members.Single(member => member.ProviderModelId == "existing").IsEnabled);
    }

    [Fact]
    public void Picker_excludes_disabled_or_missing_providers_and_filters_disabled_or_existing_models()
    {
        var enabledProvider = new StoredProvider("provider-enabled", "Enabled Provider", "", "", true, 0);
        var disabledProvider = new StoredProvider("provider-disabled", "Disabled Provider", "", "", false, 1);
        var snapshot = Snapshot(
            providers: [enabledProvider, disabledProvider],
            models: [
                new StoredProviderModel("disabled-model", "provider-enabled", "disabled-model", "A", "{}", false, 0),
                new StoredProviderModel("member-model", "provider-enabled", "member-model", "B", "{}", true, 1),
                new StoredProviderModel("valid-model", "provider-enabled", "valid-model", "C", "{}", true, 2),
                new StoredProviderModel("disabled-provider-model", "provider-disabled", "disabled-provider-model", "D", "{}", true, 3),
                new StoredProviderModel("orphan-model", "gone", "orphan-model", "E", "{}", true, 4)],
            pools: [new StoredRacePool("pool", "Pool", true, [new StoredRacePoolMember("m", "pool", "member-model", 0, true)])]);
        var catalog = RacePoolPickerCatalog.Build(snapshot, "pool");
        Assert.DoesNotContain(catalog, candidate => candidate.Model.Id == "disabled-provider-model");
        Assert.DoesNotContain(catalog, candidate => candidate.Model.Id == "orphan-model");

        var valid = catalog.Single(candidate => candidate.Model.Id == "valid-model");
        var disabled = catalog.Single(candidate => candidate.Model.Id == "disabled-model");
        var member = catalog.Single(candidate => candidate.Model.Id == "member-model");

        Assert.True(valid.CanSelect);
        Assert.Equal("可添加", valid.StatusText);
        Assert.False(disabled.CanSelect);
        Assert.Equal("模型已停用", disabled.StatusText);
        Assert.False(member.CanSelect);
        Assert.Equal("已在此竞争池", member.StatusText);
    }

    [Fact]
    public void Picker_allows_enabled_codex_oauth_provider_model()
    {
        var provider = new StoredProvider(
            "provider-builtin-codex-oauth", "GPT OAuth", "", "", true, 0, Kind: ProviderKind.CodexOAuth);
        var snapshot = Snapshot(
            providers: [provider],
            models: [new StoredProviderModel("oauth-model", provider.Id, "gpt-5-codex", "GPT-5 Codex", "{}", true, 0)]);

        var candidate = Assert.Single(RacePoolPickerCatalog.Build(snapshot, "pool"));

        Assert.True(candidate.CanSelect);
        Assert.Equal("可添加", candidate.StatusText);
        Assert.Equal("GPT OAuth", candidate.ProviderName);
    }

    [Fact]
    public void Picker_excludes_both_decision_protocols_from_chat_race_pools()
    {
        var provider = new StoredProvider("provider", "Provider", "https://example.test/v1", "", true, 0);
        var snapshot = Snapshot(
            providers: [provider],
            models: [
                new StoredProviderModel("system-one", provider.Id, "system-one", "System One", "{}", true, 0,
                    Protocol: UpstreamProtocol.SystemOne,
                    ModelTypesJson: GatewayConfigurationJson.SerializeModelTypes([ModelType.Decision]),
                    PrimaryModelType: ModelType.Decision),
                new StoredProviderModel("openai-decisions", provider.Id, "decisions", "OpenAI Decisions", "{}", true, 1,
                    Protocol: UpstreamProtocol.OpenAiDecisions,
                    ModelTypesJson: GatewayConfigurationJson.SerializeModelTypes([ModelType.Decision]),
                    PrimaryModelType: ModelType.Decision),
                new StoredProviderModel("chat", provider.Id, "chat", "Chat", "{}", true, 2)]);

        var candidates = RacePoolPickerCatalog.Build(snapshot, "pool");

        var chat = Assert.Single(candidates);
        Assert.Equal("chat", chat.Model.Id);
    }

    [Fact]
    public async Task Add_members_accepts_enabled_codex_oauth_model()
    {
        var repository = CreateMemberRepository();
        var codex = new StoredProvider("provider-builtin-codex-oauth", "GPT OAuth", "", "", true, 9, Kind: ProviderKind.CodexOAuth);
        var codexModel = new StoredProviderModel("codex-model", codex.Id, "gpt-5-codex", "GPT-5 Codex", "{}", true, 4);
        repository.Snapshot = repository.Snapshot with
        {
            Providers = repository.Snapshot.Providers.Append(codex).ToArray(),
            ProviderModels = repository.Snapshot.ProviderModels.Append(codexModel).ToArray()
        };

        var result = await new RacePoolMutationCoordinator(repository).AddMembersAsync("pool", ["codex-model"], RaceMemberStage.Competition);

        Assert.Contains(result.RacePools.Single().Members, member => member.ProviderModelId == "codex-model");
    }

    [Fact]
    public async Task Add_members_rejects_disabled_provider_without_saving()
    {
        var repository = CreateMemberRepository();
        repository.Snapshot = repository.Snapshot with
        {
            Providers = repository.Snapshot.Providers
                .Select(provider => provider.Id == "provider" ? provider with { Enabled = false } : provider)
                .ToArray()
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new RacePoolMutationCoordinator(repository).AddMembersAsync("pool", ["new-model"], RaceMemberStage.Competition));
        Assert.Empty(repository.SavedPools);
    }

    [Fact]
    public async Task Add_members_rejects_retired_builtin_provider_without_saving()
    {
        var repository = CreateMemberRepository();
        var retired = new StoredProvider("provider-builtin-sensenova", "SenseNova", "", "", true, 9);
        var retiredModel = new StoredProviderModel("retired-model", retired.Id, "legacy", "Legacy", "{}", true, 4);
        repository.Snapshot = repository.Snapshot with
        {
            Providers = repository.Snapshot.Providers.Append(retired).ToArray(),
            ProviderModels = repository.Snapshot.ProviderModels.Append(retiredModel).ToArray()
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new RacePoolMutationCoordinator(repository).AddMembersAsync("pool", ["retired-model"], RaceMemberStage.Fallback));
        Assert.Empty(repository.SavedPools);
    }

    [Fact]
    public void Selection_state_survives_filtering_and_drops_invalid_ids_on_reconcile()
    {
        var provider = new StoredProvider("provider-enabled", "Enabled Provider", "", "", true, 0);
        var snapshot = Snapshot(
            providers: [provider],
            models: [
                new StoredProviderModel("valid-model", provider.Id, "valid", "Valid", "{}", true, 0),
                new StoredProviderModel("disabled-model", provider.Id, "disabled", "Disabled", "{}", false, 1)]);
        var candidates = RacePoolPickerCatalog.Build(snapshot, "pool");
        var selection = new RacePoolPickerSelectionState();
        selection.SetSelected("valid-model", true);
        selection.SetSelected("disabled-model", true);

        // Filtering hides rows but must not touch the shared selection.
        Assert.True(RacePoolPickerCatalog.MatchesQuery(candidates.Single(c => c.Model.Id == "valid-model"), "val"));
        Assert.True(selection.IsSelected("valid-model"));

        var removed = selection.Reconcile(candidates);
        Assert.Equal(["disabled-model"], removed);
        Assert.True(selection.IsSelected("valid-model"));

        var resolved = selection.ResolveSelectedModels(candidates);
        Assert.Single(resolved, model => model.Id == "valid-model");
    }

    [Theory]
    [InlineData(ProviderKind.CodexOAuth, "oauth_login_required", OAuthModelCatalogRecoveryAction.ProviderLogin)]
    [InlineData(ProviderKind.AntigravityOAuth, "oauth_account_missing", OAuthModelCatalogRecoveryAction.ProviderLogin)]
    [InlineData(ProviderKind.CodexOAuth, "codex_siwc_catalog_login_required", OAuthModelCatalogRecoveryAction.CatalogAuthorization)]
    [InlineData(ProviderKind.CodexOAuth, "codex_siwc_account_mismatch", OAuthModelCatalogRecoveryAction.CatalogAuthorization)]
    [InlineData(ProviderKind.CodexOAuth, "codex_siwc_permission_missing", OAuthModelCatalogRecoveryAction.CatalogAuthorization)]
    [InlineData(ProviderKind.AntigravityOAuth, "codex_siwc_catalog_login_required", OAuthModelCatalogRecoveryAction.None)]
    [InlineData(ProviderKind.CodexOAuth, "oauth_models_unreachable", OAuthModelCatalogRecoveryAction.None)]
    [InlineData(ProviderKind.CodexOAuth, "http_500", OAuthModelCatalogRecoveryAction.None)]
    [InlineData(ProviderKind.CodexOAuth, null, OAuthModelCatalogRecoveryAction.None)]
    public void Catalog_recovery_maps_codes_to_actions(ProviderKind kind, string? code, OAuthModelCatalogRecoveryAction expected)
        => Assert.Equal(expected, OAuthModelCatalogRecovery.ResolveAction(kind, code));

    private static StoredExposedModel RaceMapping(string id, int order, string? config = null, bool enabled = true)
        => new(id, id, id, "Race", null, config, enabled, order, "pool-" + id);

    private static StoredGatewaySnapshot Snapshot(
        IReadOnlyList<StoredProvider>? providers = null,
        IReadOnlyList<StoredProviderModel>? models = null,
        IReadOnlyList<StoredExposedModel>? exposed = null,
        IReadOnlyList<StoredRacePool>? pools = null)
        => new(providers ?? [], models ?? [], exposed ?? [], [], pools ?? []);

    private static FakeRepository CreateMemberRepository(bool withFallback = false)
    {
        var members = new List<StoredRacePoolMember>
        {
            new("member-existing", "pool", "existing", 0, false),
            new("member-second", "pool", "second", 10, true)
        };
        if (withFallback)
            members.Add(new("member-fallback", "pool", "fallback", 30, true, RaceMemberStage.Fallback));
        var snapshot = Snapshot(
            providers: [new StoredProvider("provider", "Provider", "", "dpapi:v1:x", true, 0)],
            models: [
                new StoredProviderModel("existing", "provider", "existing", "Existing", "{}", true, 0),
                new StoredProviderModel("second", "provider", "second", "Second", "{}", true, 1),
                new StoredProviderModel("new-model", "provider", "new-model", "New", "{}", true, 2),
                new StoredProviderModel("fallback", "provider", "fallback", "Fallback", "{}", true, 3)],
            exposed: [new StoredExposedModel("race-exposed", "race", "Race", "Race", null, null, true, 0, "pool")],
            pools: [new StoredRacePool("pool", "Pool", true, members)]);
        return new FakeRepository(snapshot);
    }

    private sealed class FakeRepository(StoredGatewaySnapshot snapshot) : IStoredGatewayConfigurationRepository
    {
        public StoredGatewaySnapshot Snapshot { get; set; } = snapshot;
        public List<string> Calls { get; } = [];
        public List<StoredExposedModel> Upserted { get; } = [];
        public List<StoredExposedModel> Reordered { get; } = [];
        public List<StoredRacePool> SavedPools { get; } = [];
        public Task InitializeAsync(CancellationToken cancellationToken = default) { Calls.Add("initialize"); return Task.CompletedTask; }
        public Task<StoredGatewaySnapshot> LoadAsync(CancellationToken cancellationToken = default) { Calls.Add("load"); return Task.FromResult(Snapshot); }
        public Task UpsertProviderAsync(StoredProvider provider, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpsertProviderModelAsync(StoredProviderModel providerModel, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpsertExposedModelAsync(StoredExposedModel exposedModel, CancellationToken cancellationToken = default)
        {
            Upserted.Add(exposedModel);
            Snapshot = Snapshot with { ExposedModels = Snapshot.ExposedModels.Select(model => model.Id == exposedModel.Id ? exposedModel : model).ToArray() };
            return Task.CompletedTask;
        }
        public Task ReorderRacePoolsAsync(IReadOnlyList<string> exposedModelIds, CancellationToken cancellationToken = default)
        {
            Calls.Add("reorder");
            var byId = Snapshot.ExposedModels.ToDictionary(static model => model.Id, StringComparer.OrdinalIgnoreCase);
            var updated = exposedModelIds.Select((id, index) => byId[id] with { SortOrder = index * 10 }).ToArray();
            Reordered.AddRange(updated);
            Snapshot = Snapshot with { ExposedModels = updated };
            return Task.CompletedTask;
        }
        public Task SaveRacePoolAsync(StoredRacePool racePool, StoredExposedModel exposed, CancellationToken cancellationToken = default)
        {
            SavedPools.Add(racePool);
            Snapshot = Snapshot with
            {
                RacePools = Snapshot.RacePools.Select(pool => pool.Id == racePool.Id ? racePool : pool).ToArray(),
                ExposedModels = Snapshot.ExposedModels.Select(model => model.Id == exposed.Id ? exposed : model).ToArray()
            };
            return Task.CompletedTask;
        }
        public Task UpsertLocalApiKeyAsync(StoredLocalApiKey localApiKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpsertRacePoolAsync(StoredRacePool racePool, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> RecordLocalApiKeyUseAsync(string localApiKeyId, DateTime usedAtUtc, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateProviderQuotaReferenceAsync(string providerId, string? quotaReferenceJson, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteProviderAsync(string providerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteProviderModelAsync(string providerModelId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteExposedModelAsync(string exposedModelId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteLocalApiKeyAsync(string localApiKeyId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteRacePoolAsync(string racePoolId, CancellationToken cancellationToken = default) { Calls.Add("delete-pool:" + racePoolId); return Task.CompletedTask; }
        public Task UpsertSearchProviderAsync(StoredSearchProvider provider, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteSearchProviderAsync(string providerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateSearchQuotaAsync(StoredSearchQuota quota, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> GetAppSettingAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetAppSettingAsync(string key, string value, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
