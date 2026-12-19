using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Tests;

public sealed class SqliteGatewayConfigurationRepositoryTests : IDisposable
{
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Provider_scrollbar_seed_materializes_40_disabled_cards_from_real_migrations()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "LLMGateway.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        var seed = await File.ReadAllTextAsync(Path.Combine(root.FullName, "eng", "Smoke-ProviderScrollbarFixture.sql"));

        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = directories.GetFilePath("gateway.db")
        }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = seed;
            Assert.Equal(40, await command.ExecuteNonQueryAsync());
            command.CommandText = "SELECT COUNT(*) FROM providers WHERE typeof(CredentialStrategy) = 'integer' AND CredentialStrategy = 0";
            Assert.Equal(40L, await command.ExecuteScalarAsync());
        }

        var providers = (await repository.LoadAsync()).Providers;
        Assert.Equal(40, providers.Count);
        Assert.Equal("scrollbar-fixture-01", providers[0].Id);
        Assert.Equal("Scrollbar fixture 01", providers[0].Name);
        Assert.Equal("scrollbar-fixture-40", providers[^1].Id);
        Assert.All(providers, provider =>
        {
            Assert.False(provider.Enabled);
            Assert.Equal(string.Empty, provider.ProtectedApiKey);
            Assert.Equal(ProviderCredentialStrategy.LegacySingle, provider.CredentialStrategy);
            Assert.Equal(ProviderKind.OpenAiCompatibleApiKey, provider.Kind);
            Assert.Equal(UpstreamProtocol.ChatCompletions, provider.Protocol);
            Assert.Equal("http://127.0.0.1:1/v1", provider.BaseUrl);
        });
    }

    [Fact]
    public async Task Explicit_bailian_native_add_is_canonical_insert_only_and_rename_preserves_disabled_configuration()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();
        var owner = new StoredProvider("token-plan", "Token Plan", BailianMediaProvider.TokenPlanBaseUrl, new WindowsDpapiSecretProtector().Protect("sk-sp-synthetic-fixture"), true, 0,
            Kind: ProviderKind.BailianTokenPlan);
        await repository.UpsertProviderAsync(owner);
        var paid = owner with
        {
            Id = "paid", Kind = ProviderKind.BailianPayAsYouGo, BaseUrl = BailianMediaProvider.PayAsYouGoBaseUrl, ProtectedApiKey = new WindowsDpapiSecretProtector().Protect("sk-synthetic-fixture")
        };
        await repository.UpsertProviderAsync(paid);

        Assert.False(await repository.TryAddBailianNativeModelAsync(paid, ModelType.VideoGeneration, "Paid"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            repository.TryAddBailianNativeModelAsync(owner, ModelType.Embedding, "Unsupported"));
        Assert.False(await repository.TryAddBailianNativeModelAsync(owner, ModelType.SpeechRecognition, "Existing ASR"));

        var video = BailianNativeModelCatalog.VideoGeneration;
        Assert.False(await repository.TryAddBailianNativeModelAsync(owner with { ProtectedApiKey = "invalid envelope" }, video.ModelType, "Invalid"));
        var emptyKey = new WindowsDpapiSecretProtector().Protect(ProviderApiKeyConstants.UnconfiguredMarker);
        await repository.UpsertProviderAsync(owner with { Enabled = false, ProtectedApiKey = emptyKey });
        Assert.False(await repository.TryAddBailianNativeModelAsync(owner, video.ModelType, "Stale enabled row"));
        Assert.False(await repository.TryAddBailianNativeModelAsync(owner with { Enabled = false, ProtectedApiKey = emptyKey },
            video.ModelType, "Unconfigured row"));
        await repository.UpsertProviderAsync(owner with { CredentialRevision = owner.CredentialRevision + 1 });
        Assert.False(await repository.TryAddBailianNativeModelAsync(owner, video.ModelType, "Stale credential generation"));
        owner = Assert.Single((await repository.LoadAsync()).Providers, provider => provider.Id == owner.Id);
        var callers = await Task.WhenAll(
            repository.TryAddBailianNativeModelAsync(owner, video.ModelType, "Video A"),
            repository.TryAddBailianNativeModelAsync(owner, video.ModelType, "Video B"));
        Assert.Single(callers, static result => result);
        var saved = Assert.Single((await repository.LoadAsync()).ProviderModels, item => item.PrimaryModelType == video.ModelType);
        Assert.Equal(video.GetProviderModelId(owner.Id), saved.Id);
        Assert.Equal(video.UpstreamModelId, saved.UpstreamModelId);
        Assert.True(saved.Enabled);
        Assert.Null(saved.Protocol);
        var disabled = saved with { Enabled = false, CapabilitiesJson = GatewayConfigurationJson.SerializeCapabilities(
            new CapabilityProfile(new Dictionary<Capability, CapabilityState> { [Capability.Video] = CapabilityState.Supported })) };
        await repository.UpsertProviderModelAsync(disabled);
        Assert.False(await repository.TryAddBailianNativeModelAsync(owner, video.ModelType, "Do not overwrite"));
        await repository.UpsertProviderAsync(owner with { Enabled = false });
        Assert.True(await repository.TryRenameBailianNativeModelAsync(owner.Id, video.ModelType, "Renamed Video"));
        var renamed = Assert.Single((await repository.LoadAsync()).ProviderModels, item => item.Id == saved.Id);
        Assert.Equal(disabled with { DisplayName = "Renamed Video" }, renamed);
        Assert.False(await repository.TryRenameBailianNativeModelAsync("paid", video.ModelType, "Wrong owner"));

        var legacyDuplicate = renamed with { Id = renamed.Id.ToUpperInvariant(), DisplayName = "Legacy duplicate" };
        Assert.NotEqual(renamed.Id, legacyDuplicate.Id);
        await repository.UpsertProviderModelAsync(legacyDuplicate);
        Assert.False(await repository.TryRenameBailianNativeModelAsync(owner.Id, video.ModelType, "Do not touch either row"));
        var afterAmbiguousRename = (await repository.LoadAsync()).ProviderModels;
        Assert.Contains(renamed, afterAmbiguousRename);
        Assert.Contains(legacyDuplicate, afterAmbiguousRename);
    }

    [Fact]
    public async Task Unconfigured_system_one_supplier_can_be_saved_before_its_key()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();
        var provider = new StoredProvider(
            "profile-builtin-bailian:draft",
            "阿里云百炼",
            string.Empty,
            string.Empty,
            false,
            0,
            Kind: ProviderKind.OpenAiCompatibleApiKey,
            Protocol: UpstreamProtocol.SystemOne);

        await repository.UpsertProviderAsync(provider);

        var saved = Assert.Single((await repository.LoadAsync()).Providers);
        Assert.Equal(UpstreamProtocol.SystemOne, saved.Protocol);
        Assert.Equal(string.Empty, saved.ProtectedApiKey);
        Assert.False(saved.Enabled);
        await Assert.ThrowsAsync<ArgumentException>(() => repository.UpsertProviderAsync(
            provider with { Protocol = UpstreamProtocol.ChatCompletions }));
    }

    [Fact]
    public async Task Enabling_multi_key_mode_atomically_migrates_primary_key_and_checks_revision()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();
        const string legacyProtected = "dpapi:v1:bGVnYWN5";
        await repository.UpsertProviderAsync(new StoredProvider(
            "multi", "Multi", "https://multi.example/v1", legacyProtected, true, 0));

        var before = await repository.LoadAsync();
        var provider = Assert.Single(before.Providers);
        var legacy = Assert.Single(before.ProviderCredentials!);
        Assert.Equal(provider.PrimaryCredentialId, legacy.Id);
        Assert.Equal(legacyProtected, legacy.ProtectedApiKey);

        var second = new StoredProviderCredential(
            "cred-second", provider.Id, "备用 Key", "dpapi:v1:c2Vjb25k", provider.BaseUrl,
            UpstreamProtocol.ChatCompletions, Enabled: false, SortOrder: 10);
        await repository.SaveProviderCredentialsAsync(
            provider.Id, provider.CredentialRevision, ProviderCredentialStrategy.RoundRobin,
            [legacy with { Enabled = true, SortOrder = 0 }, second], legacy.Id, legacyKeyIsUnconfigured: false);

        var after = await repository.LoadAsync();
        var savedProvider = Assert.Single(after.Providers);
        Assert.Equal(ProviderCredentialStrategy.RoundRobin, savedProvider.CredentialStrategy);
        Assert.Equal(legacy.Id, savedProvider.PrimaryCredentialId);
        Assert.Equal(string.Empty, savedProvider.ProtectedApiKey);
        Assert.Equal(1, savedProvider.CredentialRevision);
        Assert.Equal(2, after.ProviderCredentials!.Count);
        Assert.All(after.ProviderCredentials, credential => Assert.StartsWith("dpapi:v1:", credential.ProtectedApiKey));

        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.SaveProviderCredentialsAsync(
            provider.Id, provider.CredentialRevision, ProviderCredentialStrategy.PrimaryBackup,
            after.ProviderCredentials, legacy.Id, legacyKeyIsUnconfigured: false));
        Assert.Equal(2, (await repository.LoadAsync()).ProviderCredentials!.Count);
    }

    [Fact]
    public async Task Returning_to_single_key_keeps_only_the_selected_primary_and_restores_legacy_fields()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();
        const string legacyProtected = "dpapi:v1:bGVnYWN5";
        await repository.UpsertProviderAsync(new StoredProvider(
            "single-rollback", "Single Rollback", "https://rollback.example/v1", legacyProtected, true, 0));

        var before = await repository.LoadAsync();
        var provider = Assert.Single(before.Providers);
        var primary = Assert.Single(before.ProviderCredentials!);
        var selected = new StoredProviderCredential(
            "selected", provider.Id, "Selected", "dpapi:v1:c2VsZWN0ZWQ=", provider.BaseUrl,
            UpstreamProtocol.ChatCompletions, Enabled: true, SortOrder: 10);
        var removed = new StoredProviderCredential(
            "removed", provider.Id, "Removed", "dpapi:v1:cmVtb3ZlZA==", provider.BaseUrl,
            UpstreamProtocol.ChatCompletions, Enabled: true, SortOrder: 20);

        await repository.SaveProviderCredentialsAsync(
            provider.Id, provider.CredentialRevision, ProviderCredentialStrategy.PrimaryBackup,
            [primary, selected, removed], primary.Id, legacyKeyIsUnconfigured: false);

        var managed = await repository.LoadAsync();
        var managedProvider = Assert.Single(managed.Providers);
        Assert.Equal(3, managed.ProviderCredentials!.Count);
        var selectedManaged = managed.ProviderCredentials!.Single(credential => credential.Id == selected.Id);

        var restoredProvider = managedProvider with
        {
            ProtectedApiKey = selectedManaged.ProtectedApiKey,
            CredentialStrategy = ProviderCredentialStrategy.LegacySingle,
            PrimaryCredentialId = selected.Id
        };
        await repository.SaveProviderConfigurationAsync(new ProviderConfigurationSaveRequest(
            restoredProvider,
            ProviderId: null,
            ExpectedCredentialRevision: managedProvider.CredentialRevision,
            CredentialStrategy: ProviderCredentialStrategy.LegacySingle,
            Credentials: [],
            PrimaryCredentialId: selected.Id,
            LegacyKeyIsUnconfigured: false,
            ExpectedProvider: managedProvider));

        var after = await repository.LoadAsync();
        var saved = Assert.Single(after.Providers);
        Assert.Equal(ProviderCredentialStrategy.LegacySingle, saved.CredentialStrategy);
        Assert.Equal(selected.Id, saved.PrimaryCredentialId);
        Assert.Equal(selectedManaged.ProtectedApiKey, saved.ProtectedApiKey);
        Assert.Equal(selectedManaged.ProtectedApiKey, Assert.Single(after.ProviderCredentials!).ProtectedApiKey);
        Assert.DoesNotContain(after.ProviderCredentials!, credential => credential.Id == removed.Id || credential.Id == primary.Id);
    }

    [Fact]
    public async Task Unified_provider_save_persists_settings_credentials_and_optional_setting_together()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();
        const string legacyProtected = "dpapi:v1:bGVnYWN5";
        await repository.UpsertProviderAsync(new StoredProvider(
            "multi", "Multi", "https://multi.example/v1", legacyProtected, true, 0));

        var before = await repository.LoadAsync();
        var provider = Assert.Single(before.Providers);
        var legacy = Assert.Single(before.ProviderCredentials!);
        var second = new StoredProviderCredential(
            "cred-second", provider.Id, "备用 Key", "dpapi:v1:c2Vjb25k", provider.BaseUrl,
            UpstreamProtocol.ChatCompletions, Enabled: true, SortOrder: 10);
        var updatedProvider = provider with
        {
            Name = "Multi Updated",
            Enabled = false,
            CredentialStrategy = ProviderCredentialStrategy.PrimaryBackup,
            PrimaryCredentialId = legacy.Id
        };

        await repository.SaveProviderConfigurationAsync(new ProviderConfigurationSaveRequest(
            updatedProvider,
            ProviderId: null,
            ExpectedCredentialRevision: provider.CredentialRevision,
            CredentialStrategy: ProviderCredentialStrategy.PrimaryBackup,
            Credentials: [legacy with { SortOrder = 0 }, second],
            PrimaryCredentialId: legacy.Id,
            LegacyKeyIsUnconfigured: false,
            AppSettingKey: "provider.network.multi",
            AppSettingValue: "direct",
            ExpectedProvider: provider));

        var after = await repository.LoadAsync();
        var savedProvider = Assert.Single(after.Providers);
        Assert.Equal("Multi Updated", savedProvider.Name);
        Assert.False(savedProvider.Enabled);
        Assert.Equal(ProviderCredentialStrategy.PrimaryBackup, savedProvider.CredentialStrategy);
        Assert.Equal(legacy.Id, savedProvider.PrimaryCredentialId);
        Assert.Equal(2, after.ProviderCredentials!.Count);
        Assert.Equal("direct", await repository.GetAppSettingAsync("provider.network.multi"));
    }

    [Fact]
    public async Task Unified_provider_save_rolls_back_provider_and_credentials_when_setting_write_fails()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();
        const string legacyProtected = "dpapi:v1:bGVnYWN5";
        await repository.UpsertProviderAsync(new StoredProvider(
            "multi", "Multi", "https://multi.example/v1", legacyProtected, true, 0));
        var before = await repository.LoadAsync();
        var provider = Assert.Single(before.Providers);
        var legacy = Assert.Single(before.ProviderCredentials!);
        var second = new StoredProviderCredential(
            "cred-second", provider.Id, "备用 Key", "dpapi:v1:c2Vjb25k", provider.BaseUrl,
            UpstreamProtocol.ChatCompletions, Enabled: true, SortOrder: 10);

        await Assert.ThrowsAsync<ArgumentException>(() => repository.SaveProviderConfigurationAsync(new ProviderConfigurationSaveRequest(
            provider with
            {
                Name = "Should Roll Back",
                CredentialStrategy = ProviderCredentialStrategy.PrimaryBackup,
                PrimaryCredentialId = legacy.Id
            },
            ProviderId: null,
            ExpectedCredentialRevision: provider.CredentialRevision,
            CredentialStrategy: ProviderCredentialStrategy.PrimaryBackup,
            Credentials: [legacy with { SortOrder = 0 }, second],
            PrimaryCredentialId: legacy.Id,
            LegacyKeyIsUnconfigured: false,
            AppSettingKey: null,
            AppSettingValue: "orphan-value",
            ExpectedProvider: provider)));

        var after = await repository.LoadAsync();
        var unchangedProvider = Assert.Single(after.Providers);
        Assert.Equal("Multi", unchangedProvider.Name);
        Assert.Equal(ProviderCredentialStrategy.LegacySingle, unchangedProvider.CredentialStrategy);
        Assert.Equal(legacy.Id, Assert.Single(after.ProviderCredentials!).Id);
    }

    [Fact]
    public async Task Unified_save_rejects_blank_and_duplicate_aliases_without_writing_any_configuration()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new StoredProvider(
            "aliases", "Aliases", "https://aliases.example/v1", "dpapi:v1:bGVnYWN5", true, 0));
        var snapshot = await repository.LoadAsync();
        var provider = Assert.Single(snapshot.Providers);
        var legacy = Assert.Single(snapshot.ProviderCredentials!);
        var second = new StoredProviderCredential(
            "second", provider.Id, "Duplicate", "dpapi:v1:c2Vjb25k", provider.BaseUrl,
            UpstreamProtocol.ChatCompletions, true, 10);
        var blank = new StoredProviderCredential(
            "blank", provider.Id, "  ", "dpapi:v1:Ymxhbms=", provider.BaseUrl,
            UpstreamProtocol.ChatCompletions, true, 10);

        await Assert.ThrowsAsync<ArgumentException>(() => repository.SaveProviderConfigurationAsync(
            new ProviderConfigurationSaveRequest(
                provider with { Name = "Must Not Persist", CredentialStrategy = ProviderCredentialStrategy.PrimaryBackup },
                ProviderId: null,
                ExpectedCredentialRevision: provider.CredentialRevision,
                CredentialStrategy: ProviderCredentialStrategy.PrimaryBackup,
                Credentials: [legacy, second with { Alias = legacy.Alias }],
                PrimaryCredentialId: legacy.Id,
                LegacyKeyIsUnconfigured: false,
                ExpectedProvider: provider)));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.SaveProviderCredentialsAsync(
            provider.Id, provider.CredentialRevision, ProviderCredentialStrategy.PrimaryBackup,
            [legacy, blank], legacy.Id, legacyKeyIsUnconfigured: false));

        var after = await repository.LoadAsync();
        Assert.Equal("Aliases", Assert.Single(after.Providers).Name);
        Assert.Single(after.ProviderCredentials!);
    }

    [Fact]
    public async Task Test_result_update_changes_only_the_target_credential_and_is_idempotent_for_later_reads()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new StoredProvider(
            "tests", "Tests", "https://tests.example/v1", "dpapi:v1:bGVnYWN5", true, 0));
        var snapshot = await repository.LoadAsync();
        var provider = Assert.Single(snapshot.Providers);
        var legacy = Assert.Single(snapshot.ProviderCredentials!);
        var second = new StoredProviderCredential(
            "second", provider.Id, "Second", "dpapi:v1:c2Vjb25k", provider.BaseUrl,
            UpstreamProtocol.ChatCompletions, true, 10);
        await repository.SaveProviderCredentialsAsync(
            provider.Id, provider.CredentialRevision, ProviderCredentialStrategy.PrimaryBackup,
            [legacy, second], legacy.Id, legacyKeyIsUnconfigured: false);

        var testedAt = DateTime.UtcNow;
        await repository.UpdateProviderCredentialTestResultAsync(provider.Id, second.Id, true, "connection_test_passed", testedAt);
        var after = await repository.LoadAsync();
        var target = after.ProviderCredentials!.Single(credential => credential.Id == second.Id);
        var untouched = after.ProviderCredentials!.Single(credential => credential.Id == legacy.Id);
        Assert.Equal(testedAt, target.LastTestedAtUtc);
        Assert.True(target.LastTestSucceeded);
        Assert.Equal("connection_test_passed", target.LastTestCode);
        Assert.Null(untouched.LastTestedAtUtc);
        Assert.Equal(legacy.ProtectedApiKey, untouched.ProtectedApiKey);
    }

    [Fact]
    public async Task Multi_key_save_rejects_wrong_endpoint_and_credentials_from_another_provider()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new StoredProvider(
            "multi", "Multi", "https://multi.example/v1", "dpapi:v1:bGVnYWN5", true, 0));
        var snapshot = await repository.LoadAsync();
        var provider = Assert.Single(snapshot.Providers);
        var legacy = Assert.Single(snapshot.ProviderCredentials!);
        var credential = new StoredProviderCredential(
            "cred", provider.Id, "Second", "dpapi:v1:a2V5", "https://other.example/v1",
            UpstreamProtocol.ChatCompletions, false, 10);

        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.SaveProviderCredentialsAsync(
            provider.Id, provider.CredentialRevision, ProviderCredentialStrategy.PrimaryBackup,
            [legacy, credential], legacy.Id, legacyKeyIsUnconfigured: false));
        Assert.Equal(ProviderCredentialStrategy.LegacySingle, Assert.Single((await repository.LoadAsync()).Providers).CredentialStrategy);

        var another = new StoredProvider("another", "Another", "https://other.example/v1", "dpapi:v1:b3RoZXI=", true, 1);
        await repository.UpsertProviderAsync(another);
        var foreign = new StoredProviderCredential(
            "foreign", another.Id, "Foreign", "dpapi:v1:Zm9yZWlnbg==", another.BaseUrl,
            UpstreamProtocol.ChatCompletions, true, 0);
        await Assert.ThrowsAsync<ArgumentException>(() => repository.SaveProviderCredentialsAsync(
            provider.Id, provider.CredentialRevision, ProviderCredentialStrategy.PrimaryBackup,
            [legacy, foreign], legacy.Id, legacyKeyIsUnconfigured: false));
    }

    [Fact]
    public async Task Migration_persists_sorted_configuration_without_plaintext_provider_keys()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();

        await repository.UpsertProviderAsync(new StoredProvider("slow", "Slow Provider", "https://slow.example/v1", "dpapi:v1:slow", true, 20));
        await repository.UpsertProviderAsync(new StoredProvider("fast", "Fast Provider", "https://fast.example/v1", "dpapi:v1:fast", true, 10));
        await repository.UpsertProviderModelAsync(new StoredProviderModel(
            "fast-model", "fast", "upstream-fast", "Fast model",
            GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromSupported(Capability.TextGeneration, Capability.Streaming)), true, 0,
            UseFastMode: true,
            ContextWindowTokens: 512_000));

        var race = new RaceModelConfig(new RaceModelMember("fast-model", priority: 0));
        await repository.UpsertExposedModelAsync(new StoredExposedModel(
            "race", "auto-fast", "Auto Fast", ExposedModelKind.Race.ToString(), null,
            GatewayConfigurationJson.SerializeRace(race), true, 0));
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "key-1", "Desktop", LocalApiKey.ComputeSecretHash("sk-local-test"), true,
            DateTime.UtcNow.AddMinutes(-1), null, "dpapi:v1:c2stbG9jYWwtdGVzdA=="));

        var snapshot = await repository.LoadAsync();

        Assert.Collection(snapshot.Providers,
            provider => Assert.Equal("fast", provider.Id),
            provider => Assert.Equal("slow", provider.Id));
        Assert.All(snapshot.Providers, provider => Assert.Equal(UpstreamProtocol.ChatCompletions, provider.Protocol));
        Assert.Equal("dpapi:v1:fast", snapshot.Providers[0].ProtectedApiKey);
        Assert.Equal("dpapi:v1:c2stbG9jYWwtdGVzdA==", snapshot.LocalApiKeys.Single().ProtectedRawKey);
        Assert.Equal(CapabilityState.Supported,
            GatewayConfigurationJson.DeserializeCapabilities(snapshot.ProviderModels.Single().CapabilitiesJson).GetState(Capability.Streaming));
        Assert.True(snapshot.ProviderModels.Single().UseFastMode);
        Assert.Equal(512_000, snapshot.ProviderModels.Single().ContextWindowTokens);
        Assert.Equal("fast-model", Assert.Single(GatewayConfigurationJson.DeserializeRace(snapshot.ExposedModels.Single().RaceConfigJson!).Members).ProviderModelId);

        Assert.True(await repository.RecordLocalApiKeyUseAsync("key-1", DateTime.UtcNow));
        Assert.False(await repository.RecordLocalApiKeyUseAsync("deleted-key", DateTime.UtcNow));
        Assert.NotNull((await repository.LoadAsync()).LocalApiKeys.Single().LastUsedAtUtc);
    }

    [Theory]
    [InlineData(CapabilityState.Supported)]
    [InlineData(CapabilityState.Unsupported)]
    public async Task Audio_input_edit_persists_after_reopening(CapabilityState audioState)
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new StoredProvider("p1", "Example", "https://example.test/v1", "dpapi:v1:test", true, 0));
        await repository.UpsertProviderModelAsync(new StoredProviderModel("m1", "p1", "asr", "ASR", "{}", true, 0));

        var model = Assert.Single((await repository.LoadAsync()).ProviderModels);
        var legacyProfile = GatewayConfigurationJson.DeserializeCapabilities(model.CapabilitiesJson);
        Assert.Equal(CapabilityState.Unknown, legacyProfile.GetState(Capability.Audio));

        var editedProfile = ModelCapabilityEditorDefaults.ResolveEditedCapabilities(
            legacyProfile,
            ModelType.SpeechRecognition,
            new Dictionary<Capability, CapabilityState>(),
            visionEnabled: false).With(Capability.Audio, audioState);
        await repository.UpsertProviderModelAsync(model with
        {
            CapabilitiesJson = GatewayConfigurationJson.SerializeCapabilities(editedProfile),
            PrimaryModelType = ModelType.SpeechRecognition
        });

        var reopened = new SqliteGatewayConfigurationRepository(directories);
        await reopened.InitializeAsync();
        var saved = Assert.Single((await reopened.LoadAsync()).ProviderModels);
        var savedProfile = GatewayConfigurationJson.DeserializeCapabilities(saved.CapabilitiesJson);
        Assert.Equal(audioState, savedProfile.GetState(Capability.Audio));
        Assert.Equal(ModelType.SpeechRecognition, saved.PrimaryModelType);
    }

    [Fact]
    public async Task Provider_rejects_unprotected_api_key()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => repository.UpsertProviderAsync(
            new StoredProvider("provider", "Provider", "https://example.invalid", "plaintext-key", true, 0)));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.UpsertProviderAsync(
            new StoredProvider("provider", "Provider", "https://example.invalid", "dpapi:v1:not-base64!", true, 0)));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.UpsertProviderAsync(
            new StoredProvider("provider", "Provider", "https://example.invalid", string.Empty, true, 0)));
    }

    [Fact]
    public async Task Provider_and_network_setting_are_saved_in_one_operation_and_isolated_by_provider()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();
        var first = new StoredProvider("first", "First", "https://first.example/v1", "dpapi:v1:Zmlyc3Q=", true, 0, Kind: ProviderKind.CommandCodeApiKey);
        var second = new StoredProvider("second", "Second", "https://second.example/v1", "dpapi:v1:c2Vjb25k", true, 1, Kind: ProviderKind.CommandCodeApiKey);
        var firstNetwork = ProviderNetworkSettings.Serialize(new ProviderNetworkOptions(ProviderProxyMode.Explicit, "http://127.0.0.1:7890"));

        await repository.SaveProviderAndAppSettingAsync(first, ProviderNetworkSettings.Key(first.Id), firstNetwork);
        await repository.SaveProviderAndAppSettingAsync(second, ProviderNetworkSettings.Key(second.Id), ProviderNetworkSettings.Serialize(ProviderNetworkOptions.Direct));

        var snapshot = await repository.LoadAsync();
        Assert.Contains(snapshot.Providers, provider => provider.Id == first.Id && provider.Name == "First");
        Assert.Contains(snapshot.Providers, provider => provider.Id == second.Id && provider.Name == "Second");
        Assert.Equal(firstNetwork, await repository.GetAppSettingAsync(ProviderNetworkSettings.Key(first.Id)));
        Assert.Equal(ProviderNetworkSettings.Serialize(ProviderNetworkOptions.Direct), await repository.GetAppSettingAsync(ProviderNetworkSettings.Key(second.Id)));
    }

    [Fact]
    public async Task Test_result_merge_updates_only_test_fields_and_preserves_concurrent_model_configuration()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new StoredProvider("provider", "Provider", "https://example.invalid/v1", "dpapi:v1:a2V5", true, 0));
        await repository.UpsertProviderModelAsync(new StoredProviderModel(
            "model", "provider", "upstream", "Original", "{}", true, 0,
            GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.Empty)));

        await repository.UpsertProviderModelAsync(new StoredProviderModel(
            "model", "provider", "upstream", "Renamed while testing", "{}", false, 10,
            "{\"inputPerMillionTokens\":1}"));
        var mergedCapabilities = CapabilityProfile.Empty.With(Capability.ToolCalling, CapabilityState.Supported);
        var mergedTests = GatewayConfigurationJson.SerializeTestResults(new Dictionary<string, ModelTestResult>
        {
            [TestCapabilityKeys.ToolCalling] = ModelTestResult.Passed(TestCapabilityKeys.ToolCalling, "ok", TestSource.AutoTest)
        }) ?? throw new InvalidOperationException("Test results must serialize.");
        await repository.MergeProviderModelTestResultsAsync("model", mergedCapabilities, mergedTests);

        var model = (await repository.LoadAsync()).ProviderModels.Single();
        Assert.Equal("Renamed while testing", model.DisplayName);
        Assert.False(model.Enabled);
        Assert.Equal(10, model.SortOrder);
        Assert.Equal(mergedCapabilities, GatewayConfigurationJson.DeserializeCapabilities(model.CapabilitiesJson));
        Assert.NotNull(model.TestResultsJson);
    }

    [Fact]
    public void OpenCode_provider_defaults_use_the_current_public_inference_route()
    {
        Assert.Equal("https://opencode.ai/zen/v1", OpenCodeProviderEndpoints.ZenBaseUrl);
        Assert.Equal("https://opencode.ai/inference/go/openai/v1", OpenCodeProviderEndpoints.GoBaseUrl);
        Assert.Equal("https://opencode.ai/zen/go/v1", OpenCodeProviderEndpoints.LegacyGoBaseUrl);
    }

    [Fact]
    public async Task Initialize_migrates_only_the_built_in_opencode_go_legacy_endpoint()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new StoredProvider(
            "provider-builtin-opencode-go", "OpenCode Go", OpenCodeProviderEndpoints.LegacyGoBaseUrl,
            "dpapi:v1:a2V5", true, 0, Kind: ProviderKind.OpenCodeGoApiKey));
        await repository.UpsertProviderAsync(new StoredProvider(
            "provider-custom-opencode-go", "Custom Go", OpenCodeProviderEndpoints.LegacyGoBaseUrl,
            "dpapi:v1:a2V5", true, 1, Kind: ProviderKind.OpenCodeGoApiKey));

        await repository.InitializeAsync();

        var providers = await repository.LoadAsync();
        Assert.Equal(OpenCodeProviderEndpoints.GoBaseUrl, providers.Providers.Single(provider => provider.Id == "provider-builtin-opencode-go").BaseUrl);
        Assert.Equal(OpenCodeProviderEndpoints.LegacyGoBaseUrl, providers.Providers.Single(provider => provider.Id == "provider-custom-opencode-go").BaseUrl);
    }

    [Fact]
    public async Task Initialize_does_not_overwrite_a_customized_built_in_opencode_go_endpoint()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new StoredProvider(
            "provider-builtin-opencode-go", "OpenCode Go", "https://gateway.example/v1",
            "dpapi:v1:a2V5", true, 0, Kind: ProviderKind.OpenCodeGoApiKey));

        await repository.InitializeAsync();

        Assert.Equal("https://gateway.example/v1", (await repository.LoadAsync()).Providers
            .Single(provider => provider.Id == "provider-builtin-opencode-go").BaseUrl);
    }

    [Fact]
    public async Task Codex_oauth_provider_can_persist_without_api_key_endpoint()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();

        await repository.UpsertProviderAsync(new StoredProvider(
            "codex",
            "OpenAI account",
            string.Empty,
            string.Empty,
            true,
            0,
            Kind: ProviderKind.CodexOAuth));

        var provider = Assert.Single((await repository.LoadAsync()).Providers);
        Assert.Equal(ProviderKind.CodexOAuth, provider.Kind);
        Assert.Equal(UpstreamProtocol.Responses, provider.Protocol);
        Assert.Equal(string.Empty, provider.BaseUrl);
        Assert.Equal(string.Empty, provider.ProtectedApiKey);
    }

    [Fact]
    public async Task SenseNova_responses_provider_cannot_be_saved_with_chat_protocol()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();

        await repository.UpsertProviderAsync(new StoredProvider(
            "sensenova-responses", "商汤日日新", "https://token.sensenova.cn/v1",
            "dpapi:v1:a2V5", true, 0,
            Kind: ProviderKind.SenseNovaResponsesApiKey,
            Protocol: UpstreamProtocol.ChatCompletions));

        var provider = Assert.Single((await repository.LoadAsync()).Providers);
        Assert.Equal(UpstreamProtocol.Responses, provider.Protocol);
    }

    [Fact]
    public async Task Race_pool_persists_with_members_across_instances()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new StoredProvider("p1", "P1", "https://p1.example/v1", "dpapi:v1:a2V5", true, 0));
        await repository.UpsertProviderModelAsync(new StoredProviderModel("m1", "p1", "model-a", "Model A", GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.Empty), true, 0));
        await repository.UpsertProviderModelAsync(new StoredProviderModel("m2", "p1", "model-b", "Model B", GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.Empty), true, 10));
        await repository.UpsertRacePoolAsync(new StoredRacePool(
            "pool-1",
            "Fast Pool",
            AllowUnknownCapabilities: true,
            new[]
            {
                new StoredRacePoolMember("rm1", "pool-1", "m1", 0, true),
                new StoredRacePoolMember("rm2", "pool-1", "m2", 1, false)
            }));
        await repository.UpsertExposedModelAsync(new StoredExposedModel("e1", "auto-fast", "Auto Fast", ExposedModelKind.Race.ToString(), null, null, true, 0, "pool-1"));

        var fresh = new SqliteGatewayConfigurationRepository(directories);
        var snapshot = await fresh.LoadAsync();
        var pool = Assert.Single(snapshot.RacePools);
        Assert.Equal("Fast Pool", pool.Name);
        Assert.Equal(2, pool.Members.Count);
        Assert.True(pool.AllowUnknownCapabilities);
        Assert.False(pool.Members.First(member => member.ProviderModelId == "m2").IsEnabled);
        Assert.False(snapshot.ProviderModels.Single(model => model.Id == "m2").UseFastMode);
        Assert.Equal("pool-1", Assert.Single(snapshot.ExposedModels).RacePoolId);
    }

    [Fact]
    public async Task App_settings_persist_across_instances()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();

        Assert.Null(await repository.GetAppSettingAsync("DetailedRequestLogging"));
        await repository.SetAppSettingAsync("DetailedRequestLogging", "true");
        await repository.SetAppSettingAsync("DetailedRequestLogging", "false");
        await repository.SetAppSettingAsync("OtherKey", "value");

        var fresh = new SqliteGatewayConfigurationRepository(directories);
        Assert.Equal("false", await fresh.GetAppSettingAsync("DetailedRequestLogging"));
        Assert.Equal("value", await fresh.GetAppSettingAsync("OtherKey"));
        Assert.Null(await fresh.GetAppSettingAsync("Missing"));
    }

    [Fact]
    public async Task Sidebar_quota_visibility_settings_persist_together_and_remain_device_local()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();

        await repository.SetAppSettingsAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Inspiration.ShowOpenAiOAuthQuota"] = "false",
            ["Inspiration.ShowGoogleOAuthQuota"] = "true"
        });

        var fresh = new SqliteGatewayConfigurationRepository(directories);
        var values = await fresh.GetAppSettingsAsync(
            ["Inspiration.ShowOpenAiOAuthQuota", "Inspiration.ShowGoogleOAuthQuota"]);
        Assert.Equal("false", values["Inspiration.ShowOpenAiOAuthQuota"]);
        Assert.Equal("true", values["Inspiration.ShowGoogleOAuthQuota"]);
        Assert.False(LLMGateway.Core.Sync.SyncScopePolicy.IsAllowedSetting("Inspiration.ShowOpenAiOAuthQuota"));
        Assert.False(LLMGateway.Core.Sync.SyncScopePolicy.IsAllowedSetting("Inspiration.ShowGoogleOAuthQuota"));
    }

    [Fact]
    public async Task Initialize_renames_only_the_built_in_oauth_provider_records()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();

        await repository.UpsertProviderAsync(new StoredProvider(
            "provider-builtin-codex-oauth", "GPT OAuth", string.Empty, string.Empty,
            true, 0, Kind: ProviderKind.CodexOAuth));
        await repository.UpsertProviderAsync(new StoredProvider(
            "provider-custom-codex", "GPT OAuth", string.Empty, string.Empty,
            true, 1, Kind: ProviderKind.CodexOAuth));
        await repository.UpsertProviderAsync(new StoredProvider(
            "provider-builtin-antigravity-oauth", "Gemini OAuth", string.Empty, string.Empty,
            true, 0, Kind: ProviderKind.AntigravityOAuth));
        await repository.UpsertProviderAsync(new StoredProvider(
            "provider-custom-antigravity", "Antigravity OAuth", string.Empty, string.Empty,
            true, 1, Kind: ProviderKind.AntigravityOAuth));

        await repository.InitializeAsync();

        var renamed = await repository.LoadAsync();
        Assert.Equal("OpenAI OAuth", renamed.Providers.Single(provider => provider.Id == "provider-builtin-codex-oauth").Name);
        Assert.Equal("Google OAuth", renamed.Providers.Single(provider => provider.Id == "provider-builtin-antigravity-oauth").Name);
        Assert.Equal("GPT OAuth", renamed.Providers.Single(provider => provider.Id == "provider-custom-codex").Name);
        Assert.Equal("Antigravity OAuth", renamed.Providers.Single(provider => provider.Id == "provider-custom-antigravity").Name);
    }

    [Fact]
    public async Task Initialize_does_not_overwrite_user_renamed_built_in_oauth_providers()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();

        await repository.UpsertProviderAsync(new StoredProvider(
            "provider-builtin-antigravity-oauth", "My Gemini", string.Empty, string.Empty,
            true, 0, Kind: ProviderKind.AntigravityOAuth));
        await repository.UpsertProviderAsync(new StoredProvider(
            "provider-builtin-codex-oauth", "My OpenAI", string.Empty, string.Empty,
            true, 1, Kind: ProviderKind.CodexOAuth));

        await repository.InitializeAsync();
        Assert.Equal("My Gemini", (await repository.LoadAsync()).Providers
            .Single(provider => provider.Id == "provider-builtin-antigravity-oauth").Name);
        Assert.Equal("My OpenAI", (await repository.LoadAsync()).Providers
            .Single(provider => provider.Id == "provider-builtin-codex-oauth").Name);
    }

    [Fact]
    public async Task Local_api_key_rejects_values_that_are_not_sha256_hashes()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => repository.UpsertLocalApiKeyAsync(
            new StoredLocalApiKey("key-1", "Desktop", "plaintext", true, DateTime.UtcNow, null)));
    }

    [Fact]
    public async Task Local_api_key_rejects_unprotected_recovery_values()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => repository.UpsertLocalApiKeyAsync(
            new StoredLocalApiKey(
                "key-1",
                "Desktop",
                LocalApiKey.ComputeSecretHash("sk-local-test"),
                true,
                DateTime.UtcNow,
                null,
                "plaintext-key")));
    }

    [Fact]
    public async Task Deleting_provider_models_cleans_direct_and_empty_shared_race_references()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new StoredProvider("p1", "P1", "https://p1.example/v1", "dpapi:v1:azE=", true, 0));
        await repository.UpsertProviderAsync(new StoredProvider("p2", "P2", "https://p2.example/v1", "dpapi:v1:azI=", true, 1));
        await repository.UpsertProviderModelAsync(new StoredProviderModel("m1", "p1", "model-a", "Model A", "{}", true, 0));
        await repository.UpsertProviderModelAsync(new StoredProviderModel("m2", "p2", "model-b", "Model B", "{}", true, 0));
        await repository.UpsertRacePoolAsync(new StoredRacePool(
            "pool-1", "Shared", false,
            [
                new StoredRacePoolMember("rm1", "pool-1", "m1", 0, true),
                new StoredRacePoolMember("rm2", "pool-1", "m2", 1, true)
            ]));
        await repository.UpsertExposedModelAsync(new StoredExposedModel("direct", "direct", "Direct", "Direct", "m1", null, true, 0));
        await repository.UpsertExposedModelAsync(new StoredExposedModel("race", "race", "Race", "Race", null, null, true, 1, "pool-1"));

        await repository.DeleteProviderModelAsync("m1");
        var sharedSnapshot = await repository.LoadAsync();
        Assert.DoesNotContain(sharedSnapshot.ExposedModels, model => model.DirectProviderModelId == "m1");
        Assert.Equal("pool-1", Assert.Single(sharedSnapshot.ExposedModels, model => model.Id == "race").RacePoolId);
        Assert.Single(Assert.Single(sharedSnapshot.RacePools).Members);

        await repository.DeleteProviderModelAsync("m2");
        var emptySnapshot = await repository.LoadAsync();
        Assert.Empty(emptySnapshot.RacePools);
        Assert.DoesNotContain(emptySnapshot.ExposedModels, model => model.RacePoolId == "pool-1");
    }

    [Fact]
    public async Task Migration_four_rebuilds_non_empty_race_pools_without_losing_members()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var databasePath = directories.GetFilePath("gateway.db");
        var options = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite($"Data Source={databasePath}")
            .Options;

        await using (var legacy = new GatewayDbContext(options))
        {
            await legacy.Database.ExecuteSqlRawAsync("""
                CREATE TABLE providers (
                    Id TEXT NOT NULL CONSTRAINT PK_providers PRIMARY KEY,
                    Name TEXT NOT NULL,
                    BaseUrl TEXT NOT NULL,
                    ProtectedApiKey TEXT NOT NULL,
                    Enabled INTEGER NOT NULL,
                    SortOrder INTEGER NOT NULL,
                    CreatedAtUtc TEXT NOT NULL,
                    UpdatedAtUtc TEXT NOT NULL);
                CREATE TABLE provider_models (
                    Id TEXT NOT NULL CONSTRAINT PK_provider_models PRIMARY KEY,
                    ProviderId TEXT NOT NULL,
                    UpstreamModelId TEXT NOT NULL,
                    DisplayName TEXT NOT NULL,
                    CapabilitiesJson TEXT NOT NULL,
                    PricingJson TEXT NULL,
                    Enabled INTEGER NOT NULL,
                    SortOrder INTEGER NOT NULL,
                    CreatedAtUtc TEXT NOT NULL,
                    UpdatedAtUtc TEXT NOT NULL,
                    CONSTRAINT FK_provider_models_providers_ProviderId FOREIGN KEY (ProviderId) REFERENCES providers (Id) ON DELETE CASCADE);
                CREATE TABLE exposed_models (
                    Id TEXT NOT NULL CONSTRAINT PK_exposed_models PRIMARY KEY,
                    PublicModelId TEXT NOT NULL,
                    DisplayName TEXT NOT NULL,
                    Kind TEXT NOT NULL,
                    DirectProviderModelId TEXT NULL,
                    RaceConfigJson TEXT NULL,
                    Enabled INTEGER NOT NULL,
                    SortOrder INTEGER NOT NULL,
                    CreatedAtUtc TEXT NOT NULL,
                    UpdatedAtUtc TEXT NOT NULL,
                    RacePoolId TEXT NULL);
                CREATE TABLE local_api_keys (
                    Id TEXT NOT NULL CONSTRAINT PK_local_api_keys PRIMARY KEY,
                    Name TEXT NOT NULL,
                    KeyHash TEXT NOT NULL,
                    Enabled INTEGER NOT NULL,
                    CreatedAtUtc TEXT NOT NULL,
                    LastUsedAtUtc TEXT NULL);
                CREATE TABLE logical_requests (
                    Id TEXT NOT NULL CONSTRAINT PK_logical_requests PRIMARY KEY,
                    StartedAtUtc TEXT NOT NULL,
                    PublicModelId TEXT NOT NULL,
                    IsStreaming INTEGER NOT NULL,
                    FinalStatus TEXT NOT NULL,
                    FinalStatusCode INTEGER NOT NULL,
                    DurationMilliseconds INTEGER NOT NULL,
                    CreatedAtUtc TEXT NOT NULL);
                CREATE TABLE upstream_attempts (
                    Id TEXT NOT NULL CONSTRAINT PK_upstream_attempts PRIMARY KEY,
                    LogicalRequestId TEXT NOT NULL,
                    ProviderId TEXT NOT NULL,
                    ProviderModelId TEXT NOT NULL,
                    UpstreamModelId TEXT NOT NULL,
                    Status TEXT NOT NULL,
                    AttemptNumber INTEGER NOT NULL,
                    StatusCode INTEGER NOT NULL,
                    IsWinner INTEGER NOT NULL,
                    WasCancelled INTEGER NOT NULL,
                    InputTokens INTEGER NULL,
                    CachedReadTokens INTEGER NULL,
                    CacheWriteTokens INTEGER NULL,
                    OutputTokens INTEGER NULL,
                    ReasoningTokens INTEGER NULL,
                    TotalTokens INTEGER NULL,
                    TimeToFirstMeaningfulOutputMilliseconds INTEGER NULL,
                    DurationMilliseconds INTEGER NOT NULL,
                    InputPricePerMillionTokens TEXT NULL,
                    CachedReadPricePerMillionTokens TEXT NULL,
                    CacheWritePricePerMillionTokens TEXT NULL,
                    OutputPricePerMillionTokens TEXT NULL,
                    Currency TEXT NULL,
                    CalculatedCost TEXT NULL,
                    CostSource TEXT NULL,
                    CONSTRAINT FK_upstream_attempts_logical_requests_LogicalRequestId FOREIGN KEY (LogicalRequestId) REFERENCES logical_requests (Id) ON DELETE CASCADE);
                CREATE TABLE race_pools (
                    Id TEXT NOT NULL CONSTRAINT PK_race_pools PRIMARY KEY,
                    Name TEXT NOT NULL,
                    AllowUnknownCapabilities INTEGER NOT NULL,
                    MaxParallelAttempts INTEGER NULL,
                    CreatedAtUtc TEXT NOT NULL,
                    UpdatedAtUtc TEXT NOT NULL);
                CREATE TABLE race_pool_members (
                    Id TEXT NOT NULL CONSTRAINT PK_race_pool_members PRIMARY KEY,
                    PoolId TEXT NOT NULL,
                    ProviderModelId TEXT NOT NULL,
                    Priority INTEGER NOT NULL,
                    IsEnabled INTEGER NOT NULL,
                    Weight INTEGER NOT NULL,
                    UpstreamModelId TEXT NULL,
                    TimeoutMilliseconds INTEGER NULL,
                    CreatedAtUtc TEXT NOT NULL,
                    UpdatedAtUtc TEXT NOT NULL,
                    CONSTRAINT FK_race_pool_members_race_pools_PoolId FOREIGN KEY (PoolId) REFERENCES race_pools (Id) ON DELETE CASCADE);
                CREATE TABLE __EFMigrationsHistory (
                    MigrationId TEXT NOT NULL CONSTRAINT PK___EFMigrationsHistory PRIMARY KEY,
                    ProductVersion TEXT NOT NULL);
                INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES
                    ('202608100001_InitialGatewaySchema', '10.0.0'),
                    ('202608100002_UsageLedgerSchema', '10.0.0'),
                    ('202608100003_RacePools', '10.0.0');
                INSERT INTO race_pools (Id, Name, AllowUnknownCapabilities, MaxParallelAttempts, CreatedAtUtc, UpdatedAtUtc)
                VALUES ('pool-1', 'Legacy pool', 1, 2, '2026-08-10 00:00:00', '2026-08-10 00:00:00');
                INSERT INTO race_pool_members (Id, PoolId, ProviderModelId, Priority, IsEnabled, Weight, UpstreamModelId, TimeoutMilliseconds, CreatedAtUtc, UpdatedAtUtc)
                VALUES ('member-1', 'pool-1', 'model-1', 0, 1, 1, 'upstream-1', 1000, '2026-08-10 00:00:00', '2026-08-10 00:00:00');
                """);
        }

        await using (var upgraded = new GatewayDbContext(options))
        {
            await upgraded.Database.MigrateAsync();
            var pool = await upgraded.RacePools.SingleAsync();
            var member = await upgraded.RacePoolMembers.SingleAsync();
            Assert.Equal("Legacy pool", pool.Name);
            Assert.Equal("pool-1", member.PoolId);
            Assert.Equal("model-1", member.ProviderModelId);
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temporaryRoot))
        {
            Directory.Delete(_temporaryRoot, recursive: true);
        }
    }
}
