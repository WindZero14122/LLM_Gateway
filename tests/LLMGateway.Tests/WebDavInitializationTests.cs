using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Sync;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;

namespace LLMGateway.Tests;

public sealed class WebDavInitializationTests
{
    private sealed class Protector : IReversibleSecretProtector
    {
        public string Protect(string value) => value;
        public string Unprotect(string value) => value;
    }

    // Models a DAV server that returns 409 when an ancestor collection is absent.
    private sealed class DavServer : HttpMessageHandler
    {
        public HashSet<string> Directories { get; } = ["/dav"];
        public Dictionary<string, byte[]> Files { get; } = [];
        public List<string> Requests { get; } = [];
        public HttpStatusCode? DirectoryFailure { get; init; }
        public bool VaultConflict { get; init; }
        public int VaultWrites { get; private set; }
        public int CommitWrites { get; private set; }
        public int HeadWrites { get; private set; }
        private int _headVersion;

        public void AdvanceHead(string commitId, byte[] encryptedCommit, byte[] dataKey)
        {
            Files[$"/dav/LLMGateway/llm_gateway/commits/{commitId}.bin"] = encryptedCommit;
            Files["/dav/LLMGateway/llm_gateway/head.bin"] = SyncVaultCrypto.EncryptBytes(Encoding.UTF8.GetBytes(commitId), dataKey);
            _headVersion++;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath.TrimEnd('/');
            Requests.Add($"{request.Method} {path}");
            var parent = path[..path.LastIndexOf('/')];
            if (!Directories.Contains(parent)) return new(HttpStatusCode.Conflict);
            if (request.Method.Method == "MKCOL")
            {
                if (DirectoryFailure is { } failure) return new(failure);
                return new(Directories.Add(path) ? HttpStatusCode.Created : HttpStatusCode.MethodNotAllowed);
            }
            if (request.Method == HttpMethod.Get)
            {
                if (VaultConflict && path.EndsWith("/vault.json")) return new(HttpStatusCode.Conflict);
                if (!Files.TryGetValue(path, out var bytes)) return new(HttpStatusCode.NotFound);
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
                response.Headers.ETag = new(path.EndsWith("/head.bin")
                    ? $"\"head-version-{_headVersion}\""
                    : "\"version-1\"");
                return response;
            }
            Assert.Equal(HttpMethod.Put, request.Method);
            if (request.Headers.IfNoneMatch.Any())
            {
                Assert.Equal("*", Assert.Single(request.Headers.IfNoneMatch).Tag);
                if (Files.ContainsKey(path)) return new(HttpStatusCode.PreconditionFailed);
            }
            else
            {
                var expectedETag = path.EndsWith("/head.bin")
                    ? $"\"head-version-{_headVersion}\""
                    : "\"version-1\"";
                Assert.Equal(expectedETag, Assert.Single(request.Headers.IfMatch).Tag);
            }
            Files[path] = await request.Content!.ReadAsByteArrayAsync(token);
            if (path.EndsWith("/vault.json")) VaultWrites++;
            if (path.Contains("/commits/", StringComparison.Ordinal)) CommitWrites++;
            if (path.EndsWith("/head.bin")) _headVersion++;
            if (path.EndsWith("/head.bin")) HeadWrites++;
            return new(HttpStatusCode.Created);
        }
    }

    [Fact]
    public async Task FirstSyncCreatesParentsBeforeReadAndPreservesVaultOnNextSync()
    {
        var root = Path.Combine(Path.GetTempPath(), "gateway-dav-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
            await new SqliteGatewayConfigurationRepository(directories).InitializeAsync();
            var syncRepository = new SqliteSyncRepository(directories);
            var coordinator = new WebDavSyncCoordinator(syncRepository, directories, new Protector());
            var server = new DavServer();
            using var transport = new WebDavSyncTransport("https://example.invalid/dav/", "test", "test", server);
            var result = await coordinator.ExecuteSyncAsync(transport, "llm_gateway", "test-passphrase", new SyncScopeOptions());
            Assert.True(result.Succeeded, result.ErrorMessage);
            Assert.Equal(new[] {
                "MKCOL /dav/LLMGateway", "MKCOL /dav/LLMGateway/llm_gateway",
                "MKCOL /dav/LLMGateway/llm_gateway/commits", "MKCOL /dav/LLMGateway/llm_gateway/objects",
                "GET /dav/LLMGateway/llm_gateway/vault.json"
            }, server.Requests.Take(5));
            var vault = server.Files["/dav/LLMGateway/llm_gateway/vault.json"].ToArray();
            var localSpaceKey = SqliteSyncRepository.GetLocalSpaceKey(transport.ServerIdentity, "llm_gateway");
            var publishedCommitId = result.CommitId!;
            var vaultHeader = JsonSerializer.Deserialize<VaultHeader>(Encoding.UTF8.GetString(vault))!;
            var dataKey = SyncVaultCrypto.UnlockDataKey(vaultHeader, "test-passphrase");
            var publishedCommit = server.Files[$"/dav/LLMGateway/llm_gateway/commits/{publishedCommitId}.bin"];
            var snapshotBytes = SyncVaultCrypto.DecryptBytes(publishedCommit, dataKey, Encoding.UTF8.GetBytes(publishedCommitId));
            var remoteSnapshot = JsonSerializer.Deserialize<LocalSyncSnapshot>(Encoding.UTF8.GetString(snapshotBytes))!;
            var advancedCommitId = Guid.NewGuid().ToString("N");
            var advancedSnapshot = remoteSnapshot with { DataRevision = remoteSnapshot.DataRevision + 10 };
            var advancedCommit = SyncVaultCrypto.EncryptBytes(
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(advancedSnapshot)), dataKey, Encoding.UTF8.GetBytes(advancedCommitId));
            server.AdvanceHead(advancedCommitId, advancedCommit, dataKey);
            var revisionBeforeNoOp = await syncRepository.GetDataRevisionAsync();
            var baselineBeforeNoOp = await syncRepository.GetSyncSpaceAsync(localSpaceKey);
            result = await coordinator.ExecuteSyncAsync(transport, "llm_gateway", "test-passphrase", new SyncScopeOptions());
            Assert.True(result.Succeeded, result.ErrorMessage);
            Assert.Equal(advancedCommitId, result.CommitId);
            Assert.Equal(1, server.VaultWrites);
            Assert.Equal(vault, server.Files["/dav/LLMGateway/llm_gateway/vault.json"]);
            Assert.Equal(1, server.CommitWrites);
            Assert.Equal(1, server.HeadWrites);
            var baselineAfterNoOp = await syncRepository.GetSyncSpaceAsync(localSpaceKey);
            Assert.Equal(advancedCommitId, baselineAfterNoOp!.LastAppliedCommitId);
            Assert.NotEqual(baselineBeforeNoOp!.LastAppliedCommitId, baselineAfterNoOp.LastAppliedCommitId);
            Assert.Equal(revisionBeforeNoOp, await syncRepository.GetDataRevisionAsync());

            var baselineBeforeRepeatedNoOp = baselineAfterNoOp;
            result = await coordinator.ExecuteSyncAsync(transport, "llm_gateway", "test-passphrase", new SyncScopeOptions());
            Assert.True(result.Succeeded, result.ErrorMessage);
            Assert.Equal(1, server.CommitWrites);
            Assert.Equal(1, server.HeadWrites);
            var baselineAfterRepeatedNoOp = await syncRepository.GetSyncSpaceAsync(localSpaceKey);
            Assert.Equal(baselineBeforeRepeatedNoOp.UpdatedAtUtc, baselineAfterRepeatedNoOp!.UpdatedAtUtc);
            Assert.Equal(revisionBeforeNoOp, await syncRepository.GetDataRevisionAsync());

            var changedScope = new SyncScopeOptions(SyncConfiguration: true, SyncSettings: false,
                SyncProjects: true, SyncInspirations: true, SyncApiKeys: false);
            result = await coordinator.ExecuteSyncAsync(transport, "llm_gateway", "test-passphrase", changedScope);
            Assert.True(result.Succeeded, result.ErrorMessage);
            Assert.Equal(2, server.CommitWrites);
            Assert.Equal(2, server.HeadWrites);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task DirectoryFailureStopsBeforeReadingOrWritingVault(HttpStatusCode status)
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", Path.GetTempPath());
        var coordinator = new WebDavSyncCoordinator(new SqliteSyncRepository(directories), directories, new Protector());
        var server = new DavServer { DirectoryFailure = status };
        using var transport = new WebDavSyncTransport("https://example.invalid/dav/", "test", "test", server);
        var result = await coordinator.ExecuteSyncAsync(transport, "llm_gateway", "passphrase", new SyncScopeOptions());
        Assert.False(result.Succeeded);
        Assert.Contains("初始化 WebDAV 同步目录失败", result.ErrorMessage);
        Assert.Equal("MKCOL /dav/LLMGateway", Assert.Single(server.Requests));
        Assert.Empty(server.Files);
    }

    [Fact]
    public async Task RealVaultReadConflictDoesNotInitializeOrOverwriteVault()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", Path.GetTempPath());
        var coordinator = new WebDavSyncCoordinator(new SqliteSyncRepository(directories), directories, new Protector());
        var server = new DavServer { VaultConflict = true };
        server.Files["/dav/LLMGateway/llm_gateway/vault.json"] = [1, 2, 3];
        using var transport = new WebDavSyncTransport("https://example.invalid/dav/", "test", "test", server);
        var result = await coordinator.ExecuteSyncAsync(transport, "llm_gateway", "passphrase", new SyncScopeOptions());
        Assert.False(result.Succeeded);
        Assert.Contains("读取 WebDAV 同步空间失败", result.ErrorMessage);
        Assert.Equal(0, server.VaultWrites);
        Assert.DoesNotContain(server.Requests, request => request.StartsWith("PUT"));
        Assert.Equal(new byte[] { 1, 2, 3 }, server.Files["/dav/LLMGateway/llm_gateway/vault.json"]);
    }
}
