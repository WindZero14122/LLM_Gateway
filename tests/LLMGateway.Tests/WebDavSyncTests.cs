using System.Net;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Inspirations;
using LLMGateway.Core.Sync;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.ProjectContext;
using LLMGateway.Infrastructure.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LLMGateway.Tests;

public sealed class WebDavSyncTests
{
    private sealed class ResponseHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responseFactory(request));
    }

    private sealed class DeclaredLengthContent(long contentLength) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => throw new InvalidOperationException("The oversized response body must not be read.");

        protected override bool TryComputeLength(out long length)
        {
            length = contentLength;
            return true;
        }
    }

    private sealed class NonSeekableMemoryStream(byte[] content) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var bytesRead = Math.Min(count, content.Length - _position);
            Array.Copy(content, _position, buffer, offset, bytesRead);
            _position += bytesRead;
            return bytesRead;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytesRead = Math.Min(buffer.Length, content.Length - _position);
            content.AsMemory(_position, bytesRead).CopyTo(buffer);
            _position += bytesRead;
            return ValueTask.FromResult(bytesRead);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class SlowReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FakeSecretProtector : IReversibleSecretProtector
    {
        public string Protect(string plaintext) => "ENC:" + plaintext;
        public string Unprotect(string protectedValue) => protectedValue.StartsWith("ENC:") ? protectedValue[4..] : protectedValue;
    }

    private static DbContextOptions<GatewayDbContext> CreateInMemoryOptions(SqliteConnection connection)
    {
        return new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite(connection)
            .Options;
    }

    [Fact]
    public void LocalSyncSpaceKey_PreservesAccountAndPathCase()
    {
        var accountA = SqliteSyncRepository.GetLocalSpaceKey("https://dav.example/Dav/\nAlice", "default");
        var accountB = SqliteSyncRepository.GetLocalSpaceKey("https://dav.example/Dav/\nalice", "default");
        var pathCase = SqliteSyncRepository.GetLocalSpaceKey("https://dav.example/dav/\nAlice", "default");

        Assert.NotEqual(accountA, accountB);
        Assert.NotEqual(accountA, pathCase);
    }

    [Theory]
    [InlineData("https://search.example/api?x-api-key=embedded")]
    [InlineData("https://search.example/api")]
    public void SyncDocumentValidator_RejectsEmbeddedSearchProviderCredentials(string endpoint)
    {
        var customConfig = endpoint.Contains("?", StringComparison.Ordinal)
            ? null
            : "{\"method\":\"GET\",\"headers\":{\"X-Key\":\"embedded\"}}";
        var provider = new PortableSearchProvider("search1", "Search", "CustomHttp", endpoint, 1, 1,
            null, null, null, null, null, customConfig, true, 0);
        var graph = new PortableConfigurationGraph([], [], [], [], [provider], null);

        Assert.Throws<ArgumentException>(() => SyncDocumentValidator.ValidateConfiguration(graph));
    }

    [Fact]
    public async Task Multi_key_credentials_are_omitted_from_sync_and_remote_endpoint_changes_conflict()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = CreateInMemoryOptions(connection);
        await using var db = new GatewayDbContext(options);
        await db.Database.EnsureCreatedAsync();
        db.Providers.Add(new ProviderRow
        {
            Id = "provider-multi",
            Name = "Local multi-key",
            BaseUrl = "https://local.example/v1",
            ProtectedApiKey = string.Empty,
            Kind = ProviderKind.OpenAiCompatibleApiKey,
            CredentialStrategy = ProviderCredentialStrategy.PrimaryBackup,
            PrimaryCredentialId = "credential-local",
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        });
        db.ProviderCredentials.Add(new ProviderCredentialRow
        {
            Id = "credential-local",
            ProviderId = "provider-multi",
            Alias = "Private key",
            ProtectedApiKey = "ENC:must-not-sync",
            BaseUrlBinding = "https://local.example/v1",
            Enabled = true,
            SortOrder = 0
        });
        await db.SaveChangesAsync();

        var scope = new SyncScopeOptions(SyncConfiguration: true, SyncSettings: false, SyncProjects: false,
            SyncInspirations: false, SyncApiKeys: true);
        var local = await SyncSnapshotReader.ReadSnapshotAsync(db, scope, new FakeSecretProtector());
        Assert.Equal("provider-multi", Assert.Single(local.LocalOnlyProviderCredentialIds));
        Assert.Equal(SyncSecretDisposition.Omitted, Assert.Single(local.Secrets).Disposition);
        var serialized = JsonSerializer.Serialize(local);
        Assert.DoesNotContain("must-not-sync", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("credential-local", serialized, StringComparison.Ordinal);

        var remoteProvider = Assert.Single(local.ConfigurationGraph!.Providers) with
        {
            BaseUrl = "https://remote.example/v1"
        };
        var remote = new LocalSyncSnapshot(1,
            new PortableConfigurationGraph([remoteProvider], [], [], [], [], null),
            [], [], [], [], scope);
        var conflicts = new List<SyncConflictRecord>();
        _ = SyncSnapshotMerger.Merge(null, local, remote, scope, conflicts.Add);

        Assert.Contains(conflicts, conflict => conflict.UnitKey == "config/provider/provider-multi" &&
            conflict.Reason.Contains("端点或协议", StringComparison.Ordinal));

        var remoteTypeChange = Assert.Single(local.ConfigurationGraph.Providers) with
        {
            Kind = ProviderKind.SenseNovaApiKey
        };
        var typeChangedSnapshot = new LocalSyncSnapshot(1,
            new PortableConfigurationGraph([remoteTypeChange], [], [], [], [], null),
            [], [], [], [], scope);
        conflicts.Clear();
        _ = SyncSnapshotMerger.Merge(null, local, typeChangedSnapshot, scope, conflicts.Add);
        Assert.Contains(conflicts, conflict => conflict.UnitKey == "config/provider/provider-multi" &&
            conflict.Reason.Contains("供应商类型", StringComparison.Ordinal));
        Assert.False(await SyncImportWriter.TryApplySnapshotAsync(db, typeChangedSnapshot,
            new FakeSecretProtector(), expectedDataRevision: 1));
        Assert.Equal(ProviderKind.OpenAiCompatibleApiKey,
            (await db.Providers.AsNoTracking().SingleAsync(provider => provider.Id == "provider-multi")).Kind);
    }

    [Fact]
    public void SyncDocumentValidator_AllowsSearchCredentialPlaceholderInAuthorizationHeader()
    {
        var provider = new PortableSearchProvider("search1", "Search", "CustomHttp", "https://search.example/api", 1, 1,
            null, null, null, null, null, "{\"headers\":{\"Authorization\":\"Bearer {apiKey}\"}}", true, 0);
        var graph = new PortableConfigurationGraph([], [], [], [], [provider], null);

        SyncDocumentValidator.ValidateConfiguration(graph);
    }

    [Fact]
    public async Task SyncSnapshotReader_FiltersScope_And_ProtectsSecrets()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = CreateInMemoryOptions(connection);
        await using (var db = new GatewayDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.SyncDatabaseStates.Add(new SyncDatabaseStateRow { Id = 1, DataRevision = 42 });
            db.InspirationProjects.Add(new InspirationProjectRow
            {
                Id = "p1",
                Name = "Project Alpha",
                FolderPath = "D:\\Code\\Alpha",
                NormalizedFolderPath = "d:/code/alpha",
                CreatedAtUtc = DateTime.UtcNow,
                SortOrder = 0
            });
            db.InspirationItems.Add(new InspirationItemRow
            {
                Id = "item1",
                WorkspaceId = "ws1",
                Title = "Idea 1",
                Body = "Body 1",
                Priority = InspirationPriority.P1,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            });
            db.AppSettings.Add(new AppSettingRow
            {
                Key = "Search.Strategy",
                Value = "Aggressive",
                UpdatedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var protector = new FakeSecretProtector();
        await using (var db = new GatewayDbContext(options))
        {
            // SyncApiKeys = false by default
            var scope = new SyncScopeOptions(
                SyncConfiguration: false,
                SyncSettings: true,
                SyncProjects: true,
                SyncInspirations: true,
                SyncApiKeys: false);

            var snapshot = await SyncSnapshotReader.ReadSnapshotAsync(db, scope, protector);

            Assert.Equal(42L, snapshot.DataRevision);
            Assert.Null(snapshot.ConfigurationGraph);
            Assert.Single(snapshot.Projects);
            Assert.Equal("Project Alpha", snapshot.Projects[0].Name);
            Assert.Single(snapshot.Inspirations);
            Assert.Equal("Idea 1", snapshot.Inspirations[0].Title);
            Assert.Single(snapshot.Settings);
            Assert.Equal("Aggressive", snapshot.Settings[0].Value);
            Assert.Empty(snapshot.Secrets);
        }
    }

    [Fact]
    public async Task SyncSnapshotReader_RemovesDeviceProtectedPriorityDecisionKeysFromPortableSettings()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = CreateInMemoryOptions(connection);
        var prioritySettings = new InspirationPriorityDecisionSettings(
            InspirationPriorityDecisionEngine.OpenAiDecisions, "ENC:device-a-key", "model-a", "ENC:device-a-other", "model-b", false, 0.9);
        await using (var db = new GatewayDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.SyncDatabaseStates.Add(new SyncDatabaseStateRow { Id = 1, DataRevision = 3 });
            db.AppSettings.Add(new AppSettingRow
            {
                Key = InspirationPriorityDecisionSettings.SettingKey,
                Value = JsonSerializer.Serialize(prioritySettings),
                UpdatedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        await using (var db = new GatewayDbContext(options))
        {
            var snapshot = await SyncSnapshotReader.ReadSnapshotAsync(db,
                new SyncScopeOptions(false, true, false, false, false), new FakeSecretProtector());
            var portable = Assert.Single(snapshot.Settings);
            var serialized = JsonSerializer.Deserialize<InspirationPriorityDecisionSettings>(portable.Value)!;
            Assert.Null(serialized.OpenAiApiKeyProtected);
            Assert.Null(serialized.TypeSafeApiKeyProtected);
            Assert.Empty(snapshot.Secrets);
        }

        var unsafeJson = JsonSerializer.Serialize(prioritySettings);
        Assert.Throws<ArgumentException>(() => SyncDocumentValidator.ValidateSnapshot(
            null, [], [], [new PortableSetting(InspirationPriorityDecisionSettings.SettingKey, unsafeJson)], []));
    }

    [Fact]
    public async Task Sync_snapshot_roundtrip_preserves_decision_model_type_and_protocol()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = CreateInMemoryOptions(connection);
        await using (var db = new GatewayDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.Providers.Add(new ProviderRow
            {
                Id = "decision-provider",
                Name = "Decisions",
                BaseUrl = "https://decisions.example.test/v1",
                ProtectedApiKey = "ENC:local",
                Kind = ProviderKind.OpenAiCompatibleApiKey,
                Enabled = true,
                SortOrder = 0,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            });
            db.ProviderModels.Add(new ProviderModelRow
            {
                Id = "decision-model",
                ProviderId = "decision-provider",
                UpstreamModelId = "gpt-decision",
                DisplayName = "Decision",
                CapabilitiesJson = "{}",
                Enabled = true,
                SortOrder = 0,
                Protocol = UpstreamProtocol.OpenAiDecisions,
                ModelTypesJson = GatewayConfigurationJson.SerializeModelTypes([ModelType.Decision]),
                PrimaryModelType = ModelType.Decision,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var scope = new SyncScopeOptions(SyncConfiguration: true, SyncSettings: false, SyncProjects: false,
            SyncInspirations: false, SyncApiKeys: false);
        await using (var db = new GatewayDbContext(options))
        {
            var snapshot = await SyncSnapshotReader.ReadSnapshotAsync(db, scope, new FakeSecretProtector());
            var model = Assert.Single(snapshot.ConfigurationGraph!.ProviderModels);
            Assert.Equal(UpstreamProtocol.OpenAiDecisions, model.Protocol);
            Assert.Equal(ModelType.Decision, model.PrimaryModelType);
            Assert.Contains("Decision", model.ModelTypesJson, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SyncImportWriter_PreservesLocalPriorityDecisionKeysUnlessOptedIn()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = CreateInMemoryOptions(connection);
        var local = new InspirationPriorityDecisionSettings(
            InspirationPriorityDecisionEngine.OpenAiDecisions, "ENC:local-openai", "local-model", "ENC:local-typesafe", "local-other", false, 0.9);
        var incoming = local with
        {
            OpenAiApiKeyProtected = null,
            TypeSafeApiKeyProtected = null,
            OpenAiModel = "remote-model"
        };
        var protector = new FakeSecretProtector();
        await using var db = new GatewayDbContext(options);
        await db.Database.EnsureCreatedAsync();
        db.SyncDatabaseStates.Add(new SyncDatabaseStateRow { Id = 1, DataRevision = 1 });
        db.AppSettings.Add(new AppSettingRow
        {
            Key = InspirationPriorityDecisionSettings.SettingKey,
            Value = JsonSerializer.Serialize(local),
            UpdatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var settingsScope = new SyncScopeOptions(false, true, false, false, false);
        var settingsOnlySnapshot = new LocalSyncSnapshot(1, null, [], [],
            [new PortableSetting(InspirationPriorityDecisionSettings.SettingKey, JsonSerializer.Serialize(incoming))], [], settingsScope);
        Assert.True(await SyncImportWriter.TryApplySnapshotAsync(db, settingsOnlySnapshot, protector, 1));
        var settingsAfterImport = JsonSerializer.Deserialize<InspirationPriorityDecisionSettings>(
            (await db.AppSettings.SingleAsync()).Value)!;
        Assert.Equal("remote-model", settingsAfterImport.OpenAiModel);
        Assert.Equal("ENC:local-openai", settingsAfterImport.OpenAiApiKeyProtected);
        Assert.Equal("ENC:local-typesafe", settingsAfterImport.TypeSafeApiKeyProtected);

        var keyScope = new SyncScopeOptions(false, true, false, false, true);
        var secrets = new[]
        {
            new PortableSecret(SyncScopePolicy.InspirationPriorityOpenAiSecretKey, SyncSecretDisposition.Set, "remote-openai"),
            new PortableSecret(SyncScopePolicy.InspirationPriorityTypeSafeSecretKey, SyncSecretDisposition.Clear, null)
        };
        var keySnapshot = settingsOnlySnapshot with { Scope = keyScope, Secrets = secrets };
        Assert.True(await SyncImportWriter.TryApplySnapshotAsync(db, keySnapshot, protector, 1));
        var settingsWithKeys = JsonSerializer.Deserialize<InspirationPriorityDecisionSettings>(
            (await db.AppSettings.SingleAsync()).Value)!;
        Assert.Equal("ENC:remote-openai", settingsWithKeys.OpenAiApiKeyProtected);
        Assert.Null(settingsWithKeys.TypeSafeApiKeyProtected);
    }

    [Fact]
    public async Task SyncImportWriter_PreservesProviderKeyWhenKeySyncIsDisabled()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = CreateInMemoryOptions(connection);
        const string localProtectedKey = "dpapi:v1:c29tZQ==";
        await using var db = new GatewayDbContext(options);
        await db.Database.EnsureCreatedAsync();
        db.SyncDatabaseStates.Add(new SyncDatabaseStateRow { Id = 1, DataRevision = 1 });
        db.Providers.Add(new ProviderRow
        {
            Id = "provider1",
            Name = "Local provider",
            BaseUrl = "https://provider.example/v1",
            ProtectedApiKey = localProtectedKey,
            Kind = ProviderKind.OpenAiCompatibleApiKey,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var portableProvider = new PortableProvider("provider1", "Cloud provider", "https://provider.example/v1",
            ProviderKind.OpenAiCompatibleApiKey, true, 0, 4, null, null, null);
        var graph = new PortableConfigurationGraph([portableProvider], [], [], [], [], null);
        var secret = new PortableSecret("secret/provider/provider1/apiKey", SyncSecretDisposition.Set, "cloud-key");
        var scope = new SyncScopeOptions(true, false, false, false, false);
        var snapshot = new LocalSyncSnapshot(1, graph, [], [], [], [secret], scope);

        Assert.True(await SyncImportWriter.TryApplySnapshotAsync(db, snapshot, new FakeSecretProtector(), 1));

        Assert.Equal(localProtectedKey, (await db.Providers.SingleAsync()).ProtectedApiKey);
    }

    [Fact]
    public async Task SyncImportWriter_AppliesSnapshot_IncrementsRevision_And_HandlesUnboundProjects()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = CreateInMemoryOptions(connection);
        await using (var db = new GatewayDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.SyncDatabaseStates.Add(new SyncDatabaseStateRow { Id = 1, DataRevision = 10 });
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync(SyncChangeTrackingSql.BuildCreateTriggersSql());
        }

        var protector = new FakeSecretProtector();
        var remoteProjects = new[]
        {
            new PortableProject("proj_remote_1", "Cloud Project 1", 0, DateTime.UtcNow, false),
            new PortableProject("proj_remote_2", "Cloud Project 2", 1, DateTime.UtcNow, false)
        };
        var remoteInspirations = new[]
        {
            new PortableInspiration("insp_1", InspirationWorkspace.Local, "Synced Card", "Card Body", InspirationPriority.P0, false, "web", DateTime.UtcNow, DateTime.UtcNow, null, false, null, Array.Empty<PortableInspirationAttachment>())
        };

        var snapshot = new LocalSyncSnapshot(
            10,
            null,
            remoteProjects,
            remoteInspirations,
            Array.Empty<PortableSetting>(),
            Array.Empty<PortableSecret>());

        await using (var db = new GatewayDbContext(options))
        {
            var applied = await SyncImportWriter.TryApplySnapshotAsync(db, snapshot, protector, expectedDataRevision: 10);
            Assert.True(applied);

            var state = await db.SyncDatabaseStates.SingleAsync();
            await db.Entry(state).ReloadAsync();
            Assert.True(state.DataRevision > 10);

            var projects = await db.InspirationProjects.OrderBy(p => p.SortOrder).ToListAsync();
            Assert.Equal(2, projects.Count);
            // Verify unbound normalized path uniqueness
            Assert.NotEqual(projects[0].NormalizedFolderPath, projects[1].NormalizedFolderPath);
            Assert.StartsWith("unbound://", projects[0].NormalizedFolderPath);
            Assert.StartsWith("unbound://", projects[1].NormalizedFolderPath);

            var items = await db.InspirationItems.ToListAsync();
            Assert.Single(items);
            Assert.Equal("Synced Card", items[0].Title);
        }
    }

    [Fact]
    public async Task SyncImportWriter_RejectsMismatchedRevision_WhenConcurrentEditOccurred()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = CreateInMemoryOptions(connection);
        await using (var db = new GatewayDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.SyncDatabaseStates.Add(new SyncDatabaseStateRow { Id = 1, DataRevision = 15 });
            await db.SaveChangesAsync();
        }

        var protector = new FakeSecretProtector();
        var snapshot = new LocalSyncSnapshot(
            10,
            null,
            Array.Empty<PortableProject>(),
            Array.Empty<PortableInspiration>(),
            Array.Empty<PortableSetting>(),
            Array.Empty<PortableSecret>());

        await using (var db = new GatewayDbContext(options))
        {
            // Expected revision 10 but database is currently at 15
            var applied = await SyncImportWriter.TryApplySnapshotAsync(db, snapshot, protector, expectedDataRevision: 10);
            Assert.False(applied);

            var state = await db.SyncDatabaseStates.SingleAsync();
            Assert.Equal(15L, state.DataRevision);
        }
    }

    [Fact]
    public async Task SyncTriggers_TrackOrdinaryLocalWritesAndDeletes()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-sync-triggers-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
            var initializer = new SqliteGatewayConfigurationRepository(directories);
            await initializer.InitializeAsync();
            var syncRepository = new SqliteSyncRepository(directories);
            var before = await syncRepository.GetDataRevisionAsync();
            var options = new DbContextOptionsBuilder<GatewayDbContext>()
                .UseSqlite($"Data Source={directories.GetFilePath("gateway.db")}")
                .Options;

            await using (var db = new GatewayDbContext(options))
            {
                db.AppSettings.Add(new AppSettingRow { Key = "Search.Strategy", Value = "Fast", UpdatedAtUtc = DateTime.UtcNow });
                await db.SaveChangesAsync();
            }
            var afterInsert = await syncRepository.GetDataRevisionAsync();

            await using (var db = new GatewayDbContext(options))
            {
                var row = await db.AppSettings.SingleAsync(s => s.Key == "Search.Strategy");
                row.Value = "Balanced";
                await db.SaveChangesAsync();
            }
            var afterUpdate = await syncRepository.GetDataRevisionAsync();

            await using (var db = new GatewayDbContext(options))
            {
                var row = await db.AppSettings.SingleAsync(s => s.Key == "Search.Strategy");
                db.AppSettings.Remove(row);
                await db.SaveChangesAsync();
                var tombstone = await db.SyncUnits.SingleAsync(s => s.UnitKey == "setting/Search.Strategy");
                Assert.True(tombstone.IsDeleted);
                Assert.Equal(3, await db.SyncChanges.CountAsync(c => c.UnitKey == "setting/Search.Strategy"));
            }
            var afterDelete = await syncRepository.GetDataRevisionAsync();

            Assert.True(afterInsert > before);
            Assert.True(afterUpdate > afterInsert);
            Assert.True(afterDelete > afterUpdate);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SyncSnapshotMerger_UsesThreeWayBaselineAndPreservesDeletions()
    {
        var baseSnapshot = new LocalSyncSnapshot(1, null, [], [], [new PortableSetting("Search.Strategy", "Old")], []);
        var local = new LocalSyncSnapshot(2, null, [], [], [], []);
        var remote = new LocalSyncSnapshot(3, null, [], [], [new PortableSetting("Search.Strategy", "Old")], []);
        var conflicts = new List<SyncConflictRecord>();

        var merged = SyncSnapshotMerger.Merge(baseSnapshot, local, remote, new SyncScopeOptions(SyncConfiguration: false, SyncSettings: true), conflicts.Add);

        Assert.Empty(conflicts);
        var tombstone = Assert.Single(merged.Settings);
        Assert.Equal("Search.Strategy", tombstone.Key);
        Assert.True(tombstone.IsDeleted);
    }

    [Fact]
    public void SyncSnapshotMerger_FirstDeviceAdoptsRemoteValuesWithoutConflict()
    {
        var local = new LocalSyncSnapshot(1, null, [], [], [], []);
        var remote = new LocalSyncSnapshot(4, null, [], [], [new PortableSetting("Search.Strategy", "Cloud")], []);
        var conflicts = new List<SyncConflictRecord>();

        var merged = SyncSnapshotMerger.Merge(null, local, remote, new SyncScopeOptions(SyncConfiguration: false, SyncSettings: true), conflicts.Add);

        Assert.Empty(conflicts);
        Assert.Equal("Cloud", Assert.Single(merged.Settings).Value);
    }

    [Fact]
    public void SyncSnapshotMerger_DoesNotRepublishRemoteSecretsWhenKeySyncIsDisabled()
    {
        var secret = new PortableSecret("secret/provider/provider1/apiKey", SyncSecretDisposition.Set, "cloud-key");
        var local = new LocalSyncSnapshot(1, null, [], [], [], []);
        var remote = new LocalSyncSnapshot(2, null, [], [], [], [secret]);

        var merged = SyncSnapshotMerger.Merge(null, local, remote, new SyncScopeOptions(SyncApiKeys: false));

        Assert.Empty(merged.Secrets);
    }

    [Fact]
    public void SyncSnapshotMerger_KeepBothCopiesConflictingInspiration()
    {
        var now = DateTime.UtcNow;
        var baseItem = new PortableInspiration("inspiration_1", InspirationWorkspace.Local, "Base", "Body", null, false, "user", now, now, null, false, null, []);
        var localItem = baseItem with { Title = "Local" };
        var remoteItem = baseItem with { Title = "Remote" };
        var conflict = SyncMergeEngine.MergeInspiration(baseItem, localItem, remoteItem).Conflict!;
        var decision = conflict with { ConflictId = "keep-both", Resolution = SyncConflictResolution.KeepBoth };
        var baseSnapshot = new LocalSyncSnapshot(1, null, [], [baseItem], [], []);
        var localSnapshot = new LocalSyncSnapshot(2, null, [], [localItem], [], []);
        var remoteSnapshot = new LocalSyncSnapshot(3, null, [], [remoteItem], [], []);
        var applied = new HashSet<string>(StringComparer.Ordinal);

        var merged = SyncSnapshotMerger.Merge(baseSnapshot, localSnapshot, remoteSnapshot,
            new SyncScopeOptions(false, false, false, true, false), pendingDecisions: [decision], appliedDecisionIds: applied);

        Assert.Equal(2, merged.Inspirations.Count);
        Assert.Contains(merged.Inspirations, item => item.Id == localItem.Id && item.Title == "Local");
        var copy = Assert.Single(merged.Inspirations, item => item.Id != localItem.Id);
        Assert.Equal("Remote", copy.Title);
        Assert.StartsWith("sync_copy_", copy.Id, StringComparison.Ordinal);
        Assert.Contains("keep-both", applied);

        var retried = SyncSnapshotMerger.Merge(baseSnapshot, localSnapshot, remoteSnapshot,
            new SyncScopeOptions(false, false, false, true, false), pendingDecisions: [decision]);
        Assert.Equal(copy.Id, Assert.Single(retried.Inspirations, item => item.Id != localItem.Id).Id);
    }

    [Fact]
    public async Task SyncConflictRepository_PersistsDecisionAndAvoidsDuplicateRows()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-sync-conflicts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
            await new SqliteGatewayConfigurationRepository(directories).InitializeAsync();
            var repository = new SqliteSyncRepository(directories);
            var conflict = new SyncConflictRecord("conflict-1", SyncUnitKind.Setting, "setting/Search.Strategy", "conflict",
                "local", "remote", "base-hash", "local-hash", "remote-hash", DateTime.UtcNow);

            await repository.AddConflictAsync(conflict);
            await repository.AddConflictAsync(conflict with { ConflictId = "conflict-duplicate" });
            Assert.Single(await repository.ListConflictsAsync());

            await repository.ResolveConflictAsync(conflict.ConflictId, SyncConflictResolution.UseRemote);
            var pending = Assert.Single(await repository.ListPendingConflictDecisionsAsync());
            Assert.Equal(SyncConflictResolution.UseRemote, pending.Resolution);

            await repository.MarkScopedConflictsHandledAsync(new SyncScopeOptions(false, true, false, false, false));
            Assert.Empty(await repository.ListConflictsAsync());
            Assert.Empty(await repository.ListPendingConflictDecisionsAsync());
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("W/\"weak\"", false)]
    [InlineData("\"strong\"", true)]
    public async Task WebDavTransport_RejectsUnconditionalOrWeakConditionalPut(string? etag, bool ifNoneMatch)
    {
        using var transport = new WebDavSyncTransport("https://example.invalid/dav/", "user", "password");

        var result = await transport.PutFileAsync("LLMGateway/test/head.bin", [1, 2, 3], ifMatchETag: etag, ifNoneMatch: ifNoneMatch);

        Assert.False(result.Success);
        Assert.Equal(System.Net.HttpStatusCode.PreconditionFailed, result.StatusCode);
        Assert.Contains("conditional PUT", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WebDavTransport_HasFiniteObjectSpecificDownloadCeilings()
    {
        Assert.Equal(16 * 1024, WebDavSyncTransport.GetMaximumBytes(WebDavObjectKind.Vault));
        Assert.Equal(1024, WebDavSyncTransport.GetMaximumBytes(WebDavObjectKind.Head));
        Assert.Equal(64 * 1024 * 1024, WebDavSyncTransport.GetMaximumBytes(WebDavObjectKind.Commit));
        Assert.Equal(checked((int)SqliteInspirationRepository.MaximumAttachmentBytes + SyncVaultCrypto.EncryptedPayloadOverheadBytes),
            WebDavSyncTransport.GetMaximumBytes(WebDavObjectKind.Attachment));
        Assert.Equal(WebDavSyncTransport.MaximumCommitObjectBytes,
            WebDavSyncTransport.MaximumCommitPlaintextBytes + SyncVaultCrypto.EncryptedPayloadOverheadBytes);
    }

    [Fact]
    public void WebDavSync_BoundsSerializedCommitBeforeWritingPastConfiguredLimit()
    {
        using var stream = new WebDavSyncCoordinator.BoundedCommitStream(32);

        Assert.Throws<WebDavSyncCoordinator.CommitPayloadTooLargeException>(() =>
            JsonSerializer.Serialize(stream, new string('x', 128)));
        Assert.InRange(stream.Length, 0, 32);
    }

    [Fact]
    public async Task WebDavTransport_RejectsOversizedUnknownLengthBodyWhileStreaming()
    {
        var maximum = WebDavSyncTransport.GetMaximumBytes(WebDavObjectKind.Head);
        var responseContent = new StreamContent(new NonSeekableMemoryStream(new byte[maximum + 1]));
        Assert.Null(responseContent.Headers.ContentLength);
        var handler = new ResponseHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = responseContent });
        using var transport = new WebDavSyncTransport("https://example.invalid/dav/", "user", "password", handler);

        var result = await transport.GetFileAsync("LLMGateway/test/head.bin", WebDavObjectKind.Head);

        Assert.False(result.Success);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, result.StatusCode);
        Assert.Null(result.Content);
    }

    [Theory]
    [InlineData((int)WebDavObjectKind.Vault)]
    [InlineData((int)WebDavObjectKind.Head)]
    [InlineData((int)WebDavObjectKind.Commit)]
    [InlineData((int)WebDavObjectKind.Attachment)]
    public async Task WebDavTransport_RejectsDeclaredLengthOverEachObjectCeiling(int kind)
    {
        var objectKind = (WebDavObjectKind)kind;
        var maximum = WebDavSyncTransport.GetMaximumBytes(objectKind);
        var handler = new ResponseHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new DeclaredLengthContent((long)maximum + 1)
        });
        using var transport = new WebDavSyncTransport("https://example.invalid/dav/", "user", "password", handler);

        var result = await transport.GetFileAsync("LLMGateway/test/object.bin", objectKind);

        Assert.False(result.Success);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, result.StatusCode);
        Assert.Null(result.Content);
    }

    [Fact]
    public async Task WebDavTransport_GetDeadlineCoversResponseBodyAfterHeaders()
    {
        var handler = new ResponseHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new SlowReadStream())
        });
        using var transport = new WebDavSyncTransport("https://example.invalid/dav/", "user", "password", handler,
            requestTimeout: TimeSpan.FromMilliseconds(50));

        var result = await transport.GetFileAsync("LLMGateway/test/object.bin", WebDavObjectKind.Head);

        Assert.False(result.Success);
        Assert.Equal(HttpStatusCode.RequestTimeout, result.StatusCode);
        Assert.Null(result.Content);
    }

    [Fact]
    public async Task SyncImportWriter_MaterializesEncryptedAttachmentObjectAndReaderHashesIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-sync-attachments-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
            var options = new DbContextOptionsBuilder<GatewayDbContext>()
                .UseSqlite($"Data Source={directories.GetFilePath("gateway.db")}")
                .Options;
            var content = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 };
            var hash = SyncMergeEngine.ComputeSha256(content);
            var attachment = new PortableInspirationAttachment("att_sync_1", "synced.png", "image/png", content.Length, hash, DateTime.UtcNow);
            var item = new PortableInspiration("item_sync_1", InspirationWorkspace.Local, "Attached", "Body", InspirationPriority.P1, false,
                "user", DateTime.UtcNow, DateTime.UtcNow, null, false, null, [attachment]);

            await using (var db = new GatewayDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
                db.SyncDatabaseStates.Add(new SyncDatabaseStateRow { Id = 1, DataRevision = 1 });
                await db.SaveChangesAsync();
                var snapshot = new LocalSyncSnapshot(1, null, [], [item], [], [], new SyncScopeOptions(false, false, false, true, false))
                {
                    AttachmentObjects = new Dictionary<string, byte[]> { [hash] = content }
                };
                var applied = await SyncImportWriter.TryApplySnapshotAsync(db, snapshot, new FakeSecretProtector(), 1,
                    dataDirectories: directories);
                Assert.True(applied);
            }

            await using (var db = new GatewayDbContext(options))
            {
                var stored = await db.InspirationAttachments.SingleAsync();
                var filePath = directories.GetFilePath(stored.RelativePath);
                Assert.Equal(content, await File.ReadAllBytesAsync(filePath));
                var snapshot = await SyncSnapshotReader.ReadSnapshotAsync(db,
                    new SyncScopeOptions(false, false, false, true, false), new FakeSecretProtector(), dataDirectories: directories);
                Assert.Equal(hash, Assert.Single(Assert.Single(snapshot.Inspirations).Attachments).ObjectRefSha256);
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SyncImportWriter_CleansEarlierStagingWhenLaterAttachmentFailsValidation()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-sync-staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
            var options = new DbContextOptionsBuilder<GatewayDbContext>()
                .UseSqlite($"Data Source={directories.GetFilePath("gateway.db")}")
                .Options;
            Directory.CreateDirectory(directories.DirectoryPath);
            var existing = directories.GetFilePath("existing.txt");
            await File.WriteAllTextAsync(existing, "untouched");
            var content = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 };
            var hash = SyncMergeEngine.ComputeSha256(content);
            var valid = new PortableInspirationAttachment("att_first", "first.png", "image/png", content.Length, hash, DateTime.UtcNow);
            var missingHash = SyncMergeEngine.ComputeSha256(new byte[] { 0 });
            var missing = new PortableInspirationAttachment("att_second", "second.png", "image/png", 1, missingHash, DateTime.UtcNow);
            var item = new PortableInspiration("item_bad_attachment", InspirationWorkspace.Local, "Attached", "Body", InspirationPriority.P1,
                false, "user", DateTime.UtcNow, DateTime.UtcNow, null, false, null, [valid, missing]);
            var snapshot = new LocalSyncSnapshot(1, null, [], [item], [], [], new SyncScopeOptions(false, false, false, true, false))
            {
                AttachmentObjects = new Dictionary<string, byte[]> { [hash] = content }
            };

            await using (var db = new GatewayDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
                db.SyncDatabaseStates.Add(new SyncDatabaseStateRow { Id = 1, DataRevision = 1 });
                await db.SaveChangesAsync();
                var error = await Assert.ThrowsAsync<InvalidDataException>(() => SyncImportWriter.TryApplySnapshotAsync(
                    db, snapshot, new FakeSecretProtector(), 1, dataDirectories: directories));
                Assert.Contains(missingHash, error.Message);
            }

            Assert.Empty(Directory.EnumerateFiles(root, ".sync-*.tmp", SearchOption.AllDirectories));
            Assert.Empty(Directory.EnumerateFiles(root, "*.png", SearchOption.AllDirectories));
            Assert.Equal("untouched", await File.ReadAllTextAsync(existing));
            await using var verify = new GatewayDbContext(options);
            Assert.Empty(await verify.InspirationAttachments.ToListAsync());
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SyncImportWriter_RestoresExistingFileWhenLaterPublishFails()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-sync-file-rollback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
            var options = new DbContextOptionsBuilder<GatewayDbContext>()
                .UseSqlite($"Data Source={directories.GetFilePath("gateway.db")}")
                .Options;
            const string itemId = "item_file_rollback";
            var content = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 };
            var hash = SyncMergeEngine.ComputeSha256(content);
            var first = new PortableInspirationAttachment("att_first", "first.png", "image/png", content.Length, hash, DateTime.UtcNow);
            var second = new PortableInspirationAttachment("att_second", "second.png", "image/png", content.Length, hash, DateTime.UtcNow);
            var item = new PortableInspiration(itemId, InspirationWorkspace.Local, "Attached", "Body", InspirationPriority.P1,
                false, "user", DateTime.UtcNow, DateTime.UtcNow, null, false, null, [first, second]);
            var snapshot = new LocalSyncSnapshot(1, null, [], [item], [], [], new SyncScopeOptions(false, false, false, true, false))
            {
                AttachmentObjects = new Dictionary<string, byte[]> { [hash] = content }
            };
            var firstPath = directories.GetFilePath($"inspirations/{itemId}/att_first-{hash[..16]}.png");
            var secondPath = directories.GetFilePath($"inspirations/{itemId}/att_second-{hash[..16]}.png");
            // The second destination is a directory so staging succeeds but its final move cannot.
            Directory.CreateDirectory(secondPath);
            await File.WriteAllTextAsync(firstPath, "pre-existing attachment");

            await using (var db = new GatewayDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
                db.SyncDatabaseStates.Add(new SyncDatabaseStateRow { Id = 1, DataRevision = 1 });
                await db.SaveChangesAsync();
                var error = await Record.ExceptionAsync(() => SyncImportWriter.TryApplySnapshotAsync(
                    db, snapshot, new FakeSecretProtector(), 1, dataDirectories: directories));
                Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
            }

            Assert.Equal("pre-existing attachment", await File.ReadAllTextAsync(firstPath));
            Assert.True(Directory.Exists(secondPath));
            Assert.Empty(Directory.EnumerateFiles(root, ".sync-*", SearchOption.AllDirectories));
            await using var verify = new GatewayDbContext(options);
            Assert.Empty(await verify.InspirationAttachments.ToListAsync());
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ImportedProject_BindsToLocalFolderWithoutPuttingPathInPortableProject()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-sync-projects-" + Guid.NewGuid().ToString("N"));
        var localFolder = Path.Combine(root, "local-project");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(localFolder);
        try
        {
            var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
            await new SqliteGatewayConfigurationRepository(directories).InitializeAsync();
            await using (var db = new GatewayDbContext(new DbContextOptionsBuilder<GatewayDbContext>()
                .UseSqlite($"Data Source={directories.GetFilePath("gateway.db")}").Options))
            {
                db.InspirationProjects.Add(new InspirationProjectRow
                {
                    Id = "project_sync_1",
                    Name = "Synced project",
                    FolderPath = "",
                    NormalizedFolderPath = "unbound://project_sync_1",
                    CreatedAtUtc = DateTime.UtcNow,
                    SortOrder = 0
                });
                await db.SaveChangesAsync();
            }

            var projectRepository = new SqliteInspirationProjectRepository(directories);
            var beforeBind = Assert.Single(await projectRepository.ListAsync());
            Assert.True(string.IsNullOrWhiteSpace(beforeBind.FolderPath) || beforeBind.FolderPath.StartsWith("unbound://", StringComparison.OrdinalIgnoreCase));
            var bound = await projectRepository.BindFolderAsync(beforeBind.Id, localFolder);
            Assert.Equal(Path.GetFullPath(localFolder), bound.FolderPath);

            var scope = new SyncScopeOptions(false, false, true, false, false);
            await using (var db = new GatewayDbContext(new DbContextOptionsBuilder<GatewayDbContext>()
                .UseSqlite($"Data Source={directories.GetFilePath("gateway.db")}").Options))
            {
                var snapshot = await SyncSnapshotReader.ReadSnapshotAsync(db, scope, new FakeSecretProtector(), dataDirectories: directories);
                Assert.Equal("Synced project", Assert.Single(snapshot.Projects).Name);
                Assert.False(JsonSerializer.Serialize(snapshot.Projects).Contains(localFolder, StringComparison.OrdinalIgnoreCase));
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
    [Fact]
    public async Task Portable_project_updates_keep_all_local_folders_and_tombstones_archive_without_removing_files()
    {
        using var temp = new TemporarySyncFolder();
        var directories = new LocalAppDataDirectoryProvider("GatewayData", temp.Path);
        var first = Directory.CreateDirectory(Path.Combine(temp.Path, "local-only-primary")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(temp.Path, "local-only-secondary")).FullName;
        var marker = Path.Combine(second, "preserve.txt");
        await File.WriteAllTextAsync(marker, "User's local file");
        var configuration = new SqliteGatewayConfigurationRepository(directories);
        var synchronizer = new ProjectCatalogSynchronizer(directories, configuration);
        var created = await synchronizer.CreateProjectAsync("Portable name", [first, second], "sync-fixture");
        var sidebar = new SqliteInspirationProjectRepository(directories);
        var before = Assert.Single(await sidebar.ListAsync());
        var scope = new SyncScopeOptions(false, false, true, false, false);
        var protector = new FakeSecretProtector();

        await using (var db = new GatewayDbContext(configuration.DatabaseOptions))
        {
            var snapshot = await SyncSnapshotReader.ReadSnapshotAsync(db, scope, protector, dataDirectories: directories);
            var project = Assert.Single(snapshot.Projects);
            var portableJson = JsonSerializer.Serialize(snapshot.Projects);
            Assert.DoesNotContain("local-only-primary", portableJson);
            Assert.DoesNotContain("local-only-secondary", portableJson);
            Assert.All(before.Folders, folder => Assert.DoesNotContain(folder.Id, portableJson));
            var renamed = snapshot with { Projects = [project with { Name = "Remote rename" }] };
            Assert.True(await SyncImportWriter.TryApplySnapshotAsync(
                db, renamed, protector, snapshot.DataRevision, dataDirectories: directories));
        }

        var after = Assert.Single(await sidebar.ListAsync());
        Assert.Equal("Remote rename", after.Name);
        Assert.Equal(before.CatalogRevision + 1, after.CatalogRevision);
        Assert.Equal(before.Folders, after.Folders);
        await using (var db = new GatewayDbContext(configuration.DatabaseOptions))
        {
            var snapshot = await SyncSnapshotReader.ReadSnapshotAsync(db, scope, protector, dataDirectories: directories);
            Assert.True(await SyncImportWriter.TryApplySnapshotAsync(
                db, snapshot, protector, snapshot.DataRevision, dataDirectories: directories));
        }
        Assert.Equal(after.CatalogRevision, Assert.Single(await sidebar.ListAsync()).CatalogRevision);

        await using (var db = new GatewayDbContext(configuration.DatabaseOptions))
        {
            var current = await SyncSnapshotReader.ReadSnapshotAsync(db, scope, protector, dataDirectories: directories);
            var deleted = current with { Projects = [Assert.Single(current.Projects) with { IsDeleted = true }] };
            Assert.True(await SyncImportWriter.TryApplySnapshotAsync(
                db, deleted, protector, current.DataRevision, dataDirectories: directories));
        }

        Assert.Empty(await sidebar.ListAsync());
        await using (var db = new GatewayDbContext(configuration.DatabaseOptions))
        {
            Assert.Empty(await db.InspirationProjectBindings.ToListAsync());
            Assert.True((await db.InspirationProjectContextLinks.FindAsync(created.InspirationProjectId))!.IsSourceDeleted);
            Assert.True((await db.ProjectContextProjects.FindAsync(created.ContextProjectId))!.IsArchived);
            Assert.All(await db.ProjectContextWorkspaces.ToListAsync(), workspace => Assert.False(workspace.IsActive));
        }
        Assert.Equal("User's local file", await File.ReadAllTextAsync(marker));
    }

    [Fact]
    public async Task WebDavTransport_PreservesUnquotedStrongETagAndSendsItVerbatim()
    {
        string? capturedIfMatch = null;
        var requestCount = 0;
        var handler = new ResponseHandler(request =>
        {
            requestCount++;
            if (request.Method == HttpMethod.Get)
            {
                var getResponse = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
                Assert.True(getResponse.Headers.TryAddWithoutValidation("ETag", "cLyPS3KoaSFGi_joRB3OUQ"));
                return getResponse;
            }

            Assert.Equal(HttpMethod.Put, request.Method);
            capturedIfMatch = Assert.Single(request.Headers.GetValues("If-Match"));
            var putResponse = new HttpResponseMessage(HttpStatusCode.OK);
            Assert.True(putResponse.Headers.TryAddWithoutValidation("ETag", "next_rev_42"));
            return putResponse;
        });

        using var transport = new WebDavSyncTransport("https://example.invalid/dav/", "user", "password", handler);

        var fetched = await transport.GetFileAsync("LLMGateway/test/head.bin", WebDavObjectKind.Head);
        Assert.True(fetched.Success);
        Assert.Equal("cLyPS3KoaSFGi_joRB3OUQ", fetched.ETag);
        Assert.True(WebDavSyncTransport.IsStrongETag(fetched.ETag));

        var updated = await transport.PutFileAsync("LLMGateway/test/head.bin", [4, 5, 6], ifMatchETag: fetched.ETag);
        Assert.True(updated.Success);
        Assert.Equal("cLyPS3KoaSFGi_joRB3OUQ", capturedIfMatch);
        Assert.Equal("next_rev_42", updated.ETag);
        Assert.Equal(2, requestCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("*")]
    [InlineData("W/\"weak\"")]
    [InlineData("w/\"weak\"")]
    [InlineData("W/weak")]
    [InlineData("\"unclosed")]
    [InlineData("\"a\"b")]
    [InlineData("a,b")]
    [InlineData("a b")]
    [InlineData(" \"abc\" ")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task WebDavTransport_RejectsInvalidOrWeakRawETag(string? etag)
    {
        var requests = 0;
        var handler = new ResponseHandler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var transport = new WebDavSyncTransport("https://example.invalid/dav/", "user", "password", handler);

        Assert.False(WebDavSyncTransport.IsStrongETag(etag));
        var result = await transport.PutFileAsync("LLMGateway/test/head.bin", [1, 2, 3], ifMatchETag: etag);

        Assert.False(result.Success);
        Assert.Equal(HttpStatusCode.PreconditionFailed, result.StatusCode);
        Assert.Equal(0, requests);
    }

    [Fact]
    public void WebDavTransport_ReadETag_RejectsMultipleRawETagHeaders()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        Assert.True(response.Headers.TryAddWithoutValidation("ETag", "rev1"));
        Assert.True(response.Headers.TryAddWithoutValidation("ETag", "rev2"));

        Assert.Null(WebDavSyncTransport.ReadETag(response.Headers));
    }

    [Fact]
    public async Task WebDavSyncCoordinator_SyncsWithUnquotedStrongETagServer()
    {
        using var folder = new TemporarySyncFolder();
        var data = new LocalAppDataDirectoryProvider("GatewayData", folder.Path);
        var configuration = new SqliteGatewayConfigurationRepository(data);
        await configuration.InitializeAsync();
        await configuration.SetAppSettingAsync("Search.Strategy", "FirstSuccess");

        var objects = new Dictionary<string, (byte[] Bytes, string ETag)>(StringComparer.Ordinal);
        var capturedHeadIfMatch = new List<string>();
        var sequence = 0;
        var handler = new ResponseHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method.Method == "MKCOL")
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);

            if (request.Method == HttpMethod.Get)
            {
                if (!objects.TryGetValue(path, out var entry))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                var getResponse = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(entry.Bytes) };
                Assert.True(getResponse.Headers.TryAddWithoutValidation("ETag", entry.ETag));
                return getResponse;
            }

            Assert.Equal(HttpMethod.Put, request.Method);
            var exists = objects.TryGetValue(path, out var current);
            if (request.Headers.IfNoneMatch.Any())
            {
                if (exists) return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
            }
            else
            {
                var ifMatch = Assert.Single(request.Headers.GetValues("If-Match"));
                if (path.EndsWith("/head.bin", StringComparison.Ordinal))
                    capturedHeadIfMatch.Add(ifMatch);
                if (!exists || !string.Equals(ifMatch, current.ETag, StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
            }

            var bytes = request.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            var nextETag = $"nutstore_rev_{++sequence}";
            objects[path] = (bytes, nextETag);
            var putResponse = new HttpResponseMessage(HttpStatusCode.Created);
            Assert.True(putResponse.Headers.TryAddWithoutValidation("ETag", nextETag));
            return putResponse;
        });

        using var transport = new WebDavSyncTransport("https://example.invalid/dav/", "user", "password", handler);
        var coordinator = new WebDavSyncCoordinator(new SqliteSyncRepository(data), data, new FakeSecretProtector());
        var scope = new SyncScopeOptions(false, true, false, false, false);

        var first = await coordinator.ExecuteSyncAsync(transport, "space1", "test-passphrase", scope);
        Assert.True(first.Succeeded, first.ErrorMessage);
        var headEntryAfterFirst = objects["/dav/LLMGateway/space1/head.bin"];
        Assert.DoesNotContain("\"", headEntryAfterFirst.ETag);

        await configuration.SetAppSettingAsync("Search.Strategy", "Fastest");
        var second = await coordinator.ExecuteSyncAsync(transport, "space1", "test-passphrase", scope);
        Assert.True(second.Succeeded, second.ErrorMessage);
        Assert.Equal([headEntryAfterFirst.ETag], capturedHeadIfMatch);
    }

    private sealed class TemporarySyncFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("llmgw-multiroot-sync-").FullName;

        public void Dispose()
        {
            var data = new LocalAppDataDirectoryProvider("GatewayData", Path);
            using var connection = new SqliteConnection($"Data Source={System.IO.Path.GetFullPath(data.GetFilePath("gateway.db"))}");
            SqliteConnection.ClearPool(connection);
            Directory.Delete(Path, recursive: true);
        }
    }

}
