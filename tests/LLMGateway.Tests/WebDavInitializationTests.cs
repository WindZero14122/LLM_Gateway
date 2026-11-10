using System.Net;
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
                response.Headers.ETag = new("\"version-1\"");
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
                Assert.Equal("\"version-1\"", Assert.Single(request.Headers.IfMatch).Tag);
            }
            Files[path] = await request.Content!.ReadAsByteArrayAsync(token);
            if (path.EndsWith("/vault.json")) VaultWrites++;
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
            var coordinator = new WebDavSyncCoordinator(new SqliteSyncRepository(directories), directories, new Protector());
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
            result = await coordinator.ExecuteSyncAsync(transport, "llm_gateway", "test-passphrase", new SyncScopeOptions());
            Assert.True(result.Succeeded, result.ErrorMessage);
            Assert.Equal(1, server.VaultWrites);
            Assert.Equal(vault, server.Files["/dav/LLMGateway/llm_gateway/vault.json"]);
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
