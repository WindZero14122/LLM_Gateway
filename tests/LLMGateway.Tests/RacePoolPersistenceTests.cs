using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace LLMGateway.Tests;

public sealed class RacePoolPersistenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "RacePoolPersistenceTests", Guid.NewGuid().ToString("N"));
    private readonly LocalAppDataDirectoryProvider _directories;
    private readonly SqliteGatewayConfigurationRepository _repository;

    public RacePoolPersistenceTests()
    {
        _directories = new LocalAppDataDirectoryProvider("GatewayData", _root);
        _repository = new SqliteGatewayConfigurationRepository(_directories);
    }

    [Fact]
    public async Task Save_race_pool_atomically_persists_mapping_stages_and_pool_options()
    {
        await SeedAsync();
        var pool = CreatePool();
        var exposed = new StoredExposedModel("exposed", "fast-pool", "Fast Pool", "Race", null, null, true, 4, "pool");

        await _repository.SaveRacePoolAsync(pool, exposed);
        var loaded = await new SqliteGatewayConfigurationRepository(_directories).LoadAsync();

        var savedPool = Assert.Single(loaded.RacePools);
        Assert.Equal(RaceFallbackMode.Race, savedPool.FallbackMode);
        Assert.True(savedPool.EnableInternalReuse);
        Assert.Equal(12, savedPool.CompetitionFirstOutputTimeoutSeconds);
        Assert.Equal(19, savedPool.FallbackFirstOutputTimeoutSeconds);
        Assert.Equal(RaceMemberStage.Fallback, Assert.Single(savedPool.Members, member => member.ProviderModelId == "m2").Stage);
        Assert.Equal("pool", Assert.Single(loaded.ExposedModels).RacePoolId);
    }

    [Fact]
    public async Task Reasoning_defaults_round_trip_and_only_runtime_settings_request_reload()
    {
        await SeedAsync();
        var pool = CreatePool();
        var exposed = new StoredExposedModel("exposed", "fast-pool", "Fast Pool", "Race", null, null, true, 4, "pool");
        await _repository.SaveRacePoolAsync(pool, exposed);
        Assert.Null(Assert.Single((await _repository.LoadAsync()).RacePools).DefaultReasoningEffort);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _directories.GetFilePath("gateway.db"),
            Pooling = false
        }.ToString());
        await connection.OpenAsync();
        await using var revision = connection.CreateCommand();
        revision.CommandText = "SELECT SavedRevision FROM gateway_configuration_revision WHERE Id = 1";
        async Task<long> ReadRevisionAsync() => (long)(await revision.ExecuteScalarAsync())!;

        var before = await ReadRevisionAsync();
        await using var update = connection.CreateCommand();
        update.CommandText = "UPDATE race_pools SET DefaultReasoningEffort = $effort WHERE Id = 'pool'";
        update.Parameters.AddWithValue("$effort", (int)ReasoningEffort.Low);
        Assert.Equal(1, await update.ExecuteNonQueryAsync());
        Assert.True(await ReadRevisionAsync() > before);
        Assert.Equal(ReasoningEffort.Low, Assert.Single((await _repository.LoadAsync()).RacePools).DefaultReasoningEffort);
        await _repository.UpsertRacePoolAsync(pool with { DefaultReasoningEffort = ReasoningEffort.XHigh });
        var saved = Assert.Single((await _repository.LoadAsync()).RacePools);
        Assert.Equal(ReasoningEffort.XHigh, saved.DefaultReasoningEffort);

        before = await ReadRevisionAsync();
        await _repository.SetAppSettingAsync(ReasoningDefaults.ReviewSettingKey, "Low");
        Assert.Equal(before, await ReadRevisionAsync());
        await _repository.SetAppSettingAsync(ReasoningDefaults.VisionSettingKey, "High");
        var inserted = await ReadRevisionAsync();
        Assert.True(inserted > before);
        await _repository.SetAppSettingAsync(ReasoningDefaults.VisionSettingKey, "Medium");
        Assert.True(await ReadRevisionAsync() > inserted);
        var reopened = new SqliteGatewayConfigurationRepository(_directories);
        Assert.Equal("Low", await reopened.GetAppSettingAsync(ReasoningDefaults.ReviewSettingKey));
        Assert.Equal("Medium", await reopened.GetAppSettingAsync(ReasoningDefaults.VisionSettingKey));
        await reopened.SaveRacePoolAsync(saved with { DefaultReasoningEffort = null }, exposed);
        Assert.Null(Assert.Single((await _repository.LoadAsync()).RacePools).DefaultReasoningEffort);
    }

    [Fact]
    public async Task Invalid_member_reference_fails_without_saving_either_pool_or_mapping()
    {
        await SeedAsync();
        var invalid = CreatePool() with
        {
            Members = [new StoredRacePoolMember("member", "pool", "missing", 0, true)]
        };

        await Assert.ThrowsAsync<ArgumentException>(() => _repository.SaveRacePoolAsync(
            invalid, new StoredExposedModel("exposed", "fast-pool", "Fast Pool", "Race", null, null, true, 0, "pool")));

        var loaded = await _repository.LoadAsync();
        Assert.Empty(loaded.RacePools);
        Assert.Empty(loaded.ExposedModels);
    }

    [Fact]
    public async Task Public_id_conflicts_with_case_variant_exposed_id_and_existing_natural_model_name()
    {
        await SeedAsync();
        await _repository.UpsertExposedModelAsync(new StoredExposedModel("direct", "already-used", "Direct", "Direct", "m1", null, true, 0));
        var pool = CreatePool();

        await Assert.ThrowsAsync<ArgumentException>(() => _repository.SaveRacePoolAsync(
            pool, new StoredExposedModel("exposed", "ALREADY-USED", "Fast Pool", "Race", null, null, true, 1, "pool")));
        await Assert.ThrowsAsync<ArgumentException>(() => _repository.SaveRacePoolAsync(
            pool, new StoredExposedModel("exposed", "Provider One/Model One", "Fast Pool", "Race", null, null, true, 1, "pool")));
    }

    [Fact]
    public async Task A_pool_cannot_be_mapped_to_two_exposed_models()
    {
        await SeedAsync();
        await _repository.SaveRacePoolAsync(CreatePool(), new StoredExposedModel("first", "first", "First", "Race", null, null, true, 0, "pool"));

        await Assert.ThrowsAsync<ArgumentException>(() => _repository.SaveRacePoolAsync(
            CreatePool(), new StoredExposedModel("second", "second", "Second", "Race", null, null, true, 1, "pool")));
    }

    [Fact]
    public async Task Renaming_public_id_migrates_only_matching_inspiration_and_mcp_settings()
    {
        await SeedAsync();
        await _repository.SaveRacePoolAsync(
            CreatePool(), new StoredExposedModel("exposed", "old-public-id", "Pool", "Race", null, null, true, 0, "pool"));
        await _repository.SetAppSettingAsync("Inspiration.ReviewModel", "OLD-PUBLIC-ID");
        await _repository.SetAppSettingAsync("Mcp.VisionModel", "old-public-id");
        await _repository.SetAppSettingAsync("DetailedRequestLogging", "old-public-id");
        await _repository.SetAppSettingAsync("Other.Setting", "old-public-id");

        await _repository.SaveRacePoolAsync(
            CreatePool(), new StoredExposedModel("exposed", "new-public-id", "Pool", "Race", null, null, true, 0, "pool"));

        Assert.Equal("new-public-id", await _repository.GetAppSettingAsync("Inspiration.ReviewModel"));
        Assert.Equal("new-public-id", await _repository.GetAppSettingAsync("Mcp.VisionModel"));
        Assert.Equal("old-public-id", await _repository.GetAppSettingAsync("DetailedRequestLogging"));
        Assert.Equal("old-public-id", await _repository.GetAppSettingAsync("Other.Setting"));
        Assert.Equal("new-public-id", Assert.Single((await _repository.LoadAsync()).ExposedModels).PublicModelId);
    }

    [Fact]
    public async Task Save_cannot_overwrite_an_existing_direct_exposed_model()
    {
        await SeedAsync();
        await _repository.UpsertExposedModelAsync(
            new StoredExposedModel("existing", "direct-public-id", "Direct", "Direct", "m1", null, true, 0));

        await Assert.ThrowsAsync<ArgumentException>(() => _repository.SaveRacePoolAsync(
            CreatePool(), new StoredExposedModel("existing", "race-public-id", "Race", "Race", null, null, true, 0, "pool")));

        var snapshot = await _repository.LoadAsync();
        Assert.Empty(snapshot.RacePools);
        var exposed = Assert.Single(snapshot.ExposedModels);
        Assert.Equal("Direct", exposed.Kind);
        Assert.Equal("direct-public-id", exposed.PublicModelId);
    }

    [Fact]
    public async Task Save_cannot_reassign_an_existing_race_exposed_model_from_another_pool()
    {
        await SeedAsync();
        var otherPool = CreatePool("other-pool");
        await _repository.SaveRacePoolAsync(
            otherPool, new StoredExposedModel("existing", "other-public-id", "Other", "Race", null, null, true, 0, "other-pool"));

        await Assert.ThrowsAsync<ArgumentException>(() => _repository.SaveRacePoolAsync(
            CreatePool(), new StoredExposedModel("existing", "race-public-id", "Race", "Race", null, null, true, 1, "pool")));

        var snapshot = await _repository.LoadAsync();
        Assert.Single(snapshot.RacePools);
        var exposed = Assert.Single(snapshot.ExposedModels);
        Assert.Equal("other-pool", exposed.RacePoolId);
        Assert.Equal("other-public-id", exposed.PublicModelId);
    }

    [Fact]
    public async Task Store_rejects_first_output_timeout_above_one_day()
    {
        await SeedAsync();
        var exposed = new StoredExposedModel("exposed", "fast-pool", "Fast Pool", "Race", null, null, true, 0, "pool");
        var invalidPools = new[]
        {
            CreatePool() with { CompetitionFirstOutputTimeoutSeconds = 86_401 },
            CreatePool() with { FallbackFirstOutputTimeoutSeconds = 86_401 },
        };

        foreach (var invalid in invalidPools)
        {
            await Assert.ThrowsAsync<ArgumentException>(() => _repository.SaveRacePoolAsync(invalid, exposed));
            await Assert.ThrowsAsync<ArgumentException>(() => _repository.UpsertRacePoolAsync(invalid));
        }

        var loaded = await _repository.LoadAsync();
        Assert.Empty(loaded.RacePools);
    }

    [Fact]
    public async Task Reorder_race_pools_updates_sort_order_and_preserves_mapping_fields_and_members()
    {
        await SeedAsync();
        var firstPool = CreatePool("pool-a");
        var secondPool = CreatePool("pool-b");
        var firstMapping = new StoredExposedModel("race-a", "public-a", "Race A", "Race", null, "{\"config\":1}", false, 40, firstPool.Id);
        var secondMapping = new StoredExposedModel("race-b", "public-b", "Race B", "Race", null, "{\"config\":2}", true, 10, secondPool.Id);
        await _repository.SaveRacePoolAsync(firstPool, firstMapping);
        await _repository.SaveRacePoolAsync(secondPool, secondMapping);
        await _repository.UpsertExposedModelAsync(new StoredExposedModel("direct", "direct-public", "Direct", "Direct", "m1", null, true, 20));
        var before = await _repository.LoadAsync();

        await _repository.ReorderRacePoolsAsync([secondMapping.Id, firstMapping.Id]);

        var after = await _repository.LoadAsync();
        var savedFirst = Assert.Single(after.ExposedModels, model => model.Id == firstMapping.Id);
        var savedSecond = Assert.Single(after.ExposedModels, model => model.Id == secondMapping.Id);
        Assert.Equal(firstMapping with { SortOrder = 10 }, savedFirst);
        Assert.Equal(secondMapping with { SortOrder = 0 }, savedSecond);
        Assert.Equal(20, Assert.Single(after.ExposedModels, model => model.Id == "direct").SortOrder);
        Assert.Equal(
            before.RacePools.SelectMany(pool => pool.Members).OrderBy(member => member.Id),
            after.RacePools.SelectMany(pool => pool.Members).OrderBy(member => member.Id));
    }

    [Fact]
    public async Task Reorder_race_pools_rejects_duplicate_mapping_ids()
    {
        await SeedRaceMappingsAsync();

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            _repository.ReorderRacePoolsAsync(["race-a", "race-a"]));

        Assert.Contains("appears more than once", exception.Message);
    }

    [Fact]
    public async Task Reorder_race_pools_rejects_unknown_and_missing_mapping_ids()
    {
        await SeedRaceMappingsAsync();

        var unknown = await Assert.ThrowsAsync<ArgumentException>(() =>
            _repository.ReorderRacePoolsAsync(["race-a", "unknown"]));
        Assert.Contains("do not identify a race mapping", unknown.Message);

        var missing = await Assert.ThrowsAsync<ArgumentException>(() =>
            _repository.ReorderRacePoolsAsync(["race-a"]));
        Assert.Contains("missing race mapping", missing.Message);
    }

    [Fact]
    public async Task Reorder_race_pools_rejects_non_race_mapping_ids()
    {
        await SeedRaceMappingsAsync();
        await _repository.UpsertExposedModelAsync(new StoredExposedModel("direct", "direct-public", "Direct", "Direct", "m1", null, true, 20));

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            _repository.ReorderRacePoolsAsync(["race-a", "race-b", "direct"]));

        Assert.Contains("do not identify a race mapping", exception.Message);
    }

    private async Task SeedRaceMappingsAsync()
    {
        await SeedAsync();
        await _repository.SaveRacePoolAsync(
            CreatePool("pool-a"), new StoredExposedModel("race-a", "public-a", "Race A", "Race", null, null, true, 0, "pool-a"));
        await _repository.SaveRacePoolAsync(
            CreatePool("pool-b"), new StoredExposedModel("race-b", "public-b", "Race B", "Race", null, null, true, 10, "pool-b"));
    }

    private async Task SeedAsync()
    {
        await _repository.InitializeAsync();
        await _repository.UpsertProviderAsync(new StoredProvider("provider", "Provider One", "https://example.invalid/v1", "dpapi:v1:a2V5", true, 0));
        await _repository.UpsertProviderModelAsync(new StoredProviderModel("m1", "provider", "one", "Model One", "{}", true, 0));
        await _repository.UpsertProviderModelAsync(new StoredProviderModel("m2", "provider", "two", "Model Two", "{}", true, 1));
    }

    private static StoredRacePool CreatePool(string poolId = "pool") => new(
        poolId, "Pool", true,
        [
            new StoredRacePoolMember($"member-1-{poolId}", poolId, "m1", 0, true),
            new StoredRacePoolMember($"member-2-{poolId}", poolId, "m2", 1, true, RaceMemberStage.Fallback)
        ],
        RaceFallbackMode.Race, true, 12, 19);

    public void Dispose()
    {
        var connection = new SqliteConnection($"Data Source={Path.GetFullPath(_directories.GetFilePath("gateway.db"))}");
        SqliteConnection.ClearPool(connection);
        connection.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Save_and_load_race_pool_with_codex_oauth_provider_member_succeeds()
    {
        await _repository.InitializeAsync();
        var oauthProvider = new StoredProvider(
            "provider-builtin-codex-oauth",
            "GPT OAuth",
            string.Empty,
            string.Empty,
            true,
            0,
            Kind: ProviderKind.CodexOAuth,
            Protocol: UpstreamProtocol.Responses);
        await _repository.UpsertProviderAsync(oauthProvider);
        var oauthModel = new StoredProviderModel(
            "m-gpt-oauth",
            oauthProvider.Id,
            "gpt-6.1-sol",
            "GPT-6.1 Sol",
            "{}",
            true,
            0);
        await _repository.UpsertProviderModelAsync(oauthModel);

        var pool = new StoredRacePool(
            "oauth-pool",
            "OAuth Race Pool",
            true,
            [new StoredRacePoolMember("member-oauth", "oauth-pool", oauthModel.Id, 0, true, RaceMemberStage.Competition)],
            RaceFallbackMode.Serial,
            true,
            30,
            30);
        var exposed = new StoredExposedModel("exposed-oauth", "auto-fast-oauth", "Auto Fast OAuth", "Race", null, null, true, 0, pool.Id);

        await _repository.SaveRacePoolAsync(pool, exposed);

        var snapshot = await _repository.LoadAsync();
        var savedPool = Assert.Single(snapshot.RacePools, p => p.Id == pool.Id);
        Assert.True(savedPool.EnableInternalReuse);
        var member = Assert.Single(savedPool.Members);
        Assert.Equal(oauthModel.Id, member.ProviderModelId);
        Assert.Equal(RaceMemberStage.Competition, member.Stage);

        var savedExposed = Assert.Single(snapshot.ExposedModels, e => e.Id == exposed.Id);
        Assert.Equal("auto-fast-oauth", savedExposed.PublicModelId);
    }
}
