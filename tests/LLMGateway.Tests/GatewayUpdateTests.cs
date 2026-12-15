using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class GatewayUpdateTests : IDisposable
{
    private const string Releases = "https://github.com/WindZero14122/LLM_Gateway/releases";
    private const string Asset = "LLMGateway-Setup-1.7.10-x64.exe";
    private const string Cdn = "https://release-assets.githubusercontent.com/github-production-release-asset/1387560606/1234?sig=mock";
    private static readonly byte[] Package = "not an executable"u8.ToArray();
    private readonly string _folder = Directory.CreateTempSubdirectory("GatewayUpdateTests-").FullName;
    private readonly List<string> _urls = [];
    private readonly HttpClient _http;
    private Func<string, HttpResponseMessage> _respond = _ => throw new InvalidOperationException();

    public GatewayUpdateTests()
    {
        _http = new HttpClient(new Handler(request =>
        {
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.StartsWith("LLMGateway/", request.Headers.UserAgent.ToString());
            var url = request.RequestUri!.AbsoluteUri;
            _urls.Add(url);
            return _respond(url);
        }));
    }

    private GatewayUpdateClient Client(Architecture architecture = Architecture.X64) =>
        new(_http, new Version(1, 7, 9, 0), architecture, _folder);

    private static string Metadata(string version = "1.7.10", string name = Asset, bool draft = false,
        bool prerelease = false, int? size = null, string? digest = null, string? url = null, string state = "uploaded")
    {
        return JsonSerializer.Serialize(new
        {
            tag_name = "v" + version, draft, prerelease, html_url = $"{Releases}/tag/v{version}",
            assets = new[]
            {
                new
                {
                    name, state, size = size ?? Package.Length,
                    digest = digest ?? "sha256:" + Convert.ToHexString(SHA256.HashData(Package)),
                    browser_download_url = url ?? $"{Releases}/download/v{version}/{name}"
                }
            }
        });
    }

    private static HttpResponseMessage Json(string data) => new(HttpStatusCode.OK) { Content = new StringContent(data) };
    private static HttpResponseMessage Redirect(string url) => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(url) } };

    [Fact]
    public void Installer_requires_the_exact_registered_copy_and_never_defaults_to_a_new_folder()
    {
        var path = Path.Combine(_folder, "LLMGateway.exe");
        var current = new Version(1, 7, 9, 0);
        Assert.Equal(_folder, GatewayUpdateClient.ResolveInstallDirectory(_folder, "1.7.9", current, path));
        Assert.Null(GatewayUpdateClient.ResolveInstallDirectory(null, "1.7.9", current, path));
        Assert.Null(GatewayUpdateClient.ResolveInstallDirectory(_folder, "1.7.8", current, path));
        Assert.Null(GatewayUpdateClient.ResolveInstallDirectory(_folder, "1.7.9", current, Path.Combine(_folder, "portable", "LLMGateway.exe")));
        Assert.Null(GatewayUpdateClient.ResolveInstallDirectory(@"\\server\share", "1.7.9", current, @"\\server\share\LLMGateway.exe"));
        Assert.Null(GatewayUpdateClient.ResolveInstallDirectory("relative", "1.7.9", current, path));
    }

    [Theory]
    [InlineData("1.7.9", false, false)]
    [InlineData("1.7.8", false, false)]
    [InlineData("2.0.0", true, false)]
    [InlineData("2.0.0", false, true)]
    public async Task No_upgrade_for_old_duplicate_or_unpublished_versions(string version, bool draft, bool prerelease)
    {
        _respond = _ => Json(Metadata(version, draft: draft, prerelease: prerelease));
        Assert.Null(await Client().CheckAsync(default));
        Assert.Equal([GatewayUpdateClient.Latest], _urls);
    }

    [Fact]
    public async Task Requires_exact_release_identity_architecture_size_and_digest()
    {
        foreach (var body in new[]
        {
            Metadata("1.8.0-beta"), Metadata("01.7.10"), Metadata("1.7.10.0"),
            Metadata(name: "LLMGateway-Setup-1.7.10-arm64.exe"), Metadata(name: "LLMGateway-Setup-1.7.11-x64.exe"),
            Metadata(size: 0), Metadata(size: 512 * 1024 * 1024 + 1), Metadata(digest: ""),
            Metadata(digest: "sha256:" + new string('X', 64)), Metadata(state: "open"),
            Metadata(url: "https://github.com/other/LLM_Gateway/releases/download/v1.7.10/" + Asset),
            Metadata().Replace("WindZero14122", "other"), Metadata().Replace("\"draft\":false", "\"draft\":true,\"draft\":false")
        })
        {
            _respond = _ => Json(body);
            await Assert.ThrowsAnyAsync<Exception>(() => Client().CheckAsync(default));
        }
        _respond = _ => Json(Metadata(name: "LLMGateway-Setup-1.7.10-arm64.exe"));
        Assert.NotNull(await Client(Architecture.Arm64).CheckAsync(default));
        Assert.Throws<PlatformNotSupportedException>(() => Client(Architecture.X86));
        Assert.All(_urls, u => Assert.Equal(GatewayUpdateClient.Latest, u));
    }

    [Fact]
    public async Task Rechecks_release_and_locks_verified_file_until_explicit_install_or_cancel()
    {
        _respond = url => url switch
        {
            GatewayUpdateClient.Latest => Json(Metadata()),
            Releases + "/download/v1.7.10/" + Asset => Redirect(Cdn),
            Cdn => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Package) },
            _ => throw new InvalidOperationException()
        };
        var client = Client();
        var release = await client.CheckAsync(default);
        Assert.Equal(new Version(1, 7, 10), release!.Version);
        Assert.Single(_urls);
        var progress = new Observer();
        using (var verified = await client.DownloadAsync(release, progress, default))
        {
            Assert.Equal(100, progress.Value);
            Assert.Equal(4, _urls.Count);
            var info = verified.StartInfo(@"D:\LLM Gateway\LLMGateway");
            Assert.Equal(Package, File.ReadAllBytes(info.FileName));
            if (OperatingSystem.IsWindows())
                Assert.Throws<IOException>(() => File.WriteAllText(info.FileName, "changed"));
            Assert.False(info.UseShellExecute);
            Assert.Contains(@"/DIR=D:\LLM Gateway\LLMGateway", info.ArgumentList);
            Assert.Contains("/NOCLOSEAPPLICATIONS", info.ArgumentList);
            Assert.Contains("/NORESTARTAPPLICATIONS", info.ArgumentList);
            Assert.Contains("/SILENT", info.ArgumentList);
            Assert.Contains("/NORESTART", info.ArgumentList);
            Assert.Contains($"/UPDATEPID={Environment.ProcessId}", info.ArgumentList);
            using var current = System.Diagnostics.Process.GetCurrentProcess();
            Assert.Contains($"/UPDATESTART={current.StartTime.ToFileTimeUtc()}", info.ArgumentList);
        }
        Assert.Empty(Directory.EnumerateFiles(_folder));
    }

    [Theory]
    [InlineData("https://release-assets.githubusercontent.com.evil.invalid/github-production-release-asset/1387560606/foo")]
    [InlineData("https://release-assets.githubusercontent.com:81/github-production-release-asset/1387560606/foo")]
    [InlineData("http://release-assets.githubusercontent.com/github-production-release-asset/1387560606/foo")]
    [InlineData("https://name@release-assets.githubusercontent.com/github-production-release-asset/1387560606/foo")]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/999/foo")]
    [InlineData("https://github.com/other/asset.exe")]
    public async Task Rejects_arbitrary_download_redirects_before_following(string target)
    {
        _respond = url => url == GatewayUpdateClient.Latest ? Json(Metadata()) : Redirect(target);
        var client = Client();
        var release = (await client.CheckAsync(default))!;
        await Assert.ThrowsAsync<HttpRequestException>(() => client.DownloadAsync(release, new Observer(), default));
        Assert.DoesNotContain(target, _urls);
    }

    [Fact]
    public async Task No_metadata_redirect_no_stale_release_no_content_tampering_no_partial_file()
    {
        var client = Client();
        _respond = _ => Redirect(Cdn);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.CheckAsync(default));
        Assert.Single(_urls);
        _respond = _ => Json(Metadata());
        var release = (await client.CheckAsync(default))!;
        _respond = _ => Json(Metadata(digest: "sha256:" + new string('0', 64)));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(release, new Observer(), default));
        Assert.All(_urls, u => Assert.Equal(GatewayUpdateClient.Latest, u));
        foreach (var bytes in new[] { new byte[Package.Length], Package[..^1], new byte[Package.Length + 1] })
        {
            _respond = url => url == GatewayUpdateClient.Latest ? Json(Metadata()) :
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(release, new Observer(), default));
            Assert.Empty(Directory.EnumerateFileSystemEntries(_folder));
        }
    }

    [Fact]
    public async Task Cancelling_download_cleans_up_and_allows_retry()
    {
        _respond = url => url == GatewayUpdateClient.Latest ? Json(Metadata()) :
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Package) };
        var client = Client();
        var release = (await client.CheckAsync(default))!;
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DownloadAsync(release, new Observer(cancel), cancel.Token));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder));
        using var retry = await client.DownloadAsync(release, new Observer(), default);
        Assert.Single(Directory.EnumerateFileSystemEntries(_folder));
    }

    [Fact]
    public async Task Final_check_refuses_withdrawn_replaced_newer_or_unreachable_release_while_file_stays_locked()
    {
        _respond = url => url == GatewayUpdateClient.Latest ? Json(Metadata()) :
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Package) };
        var client = Client();
        var release = (await client.CheckAsync(default))!;
        using var installer = await client.DownloadAsync(release, new Observer(), default);
        var path = installer.StartInfo(_folder).FileName;
        Assert.True(await installer.IsStillCurrentAsync(client, default));
        _respond = _ => Json(Metadata(prerelease: true));
        Assert.False(await installer.IsStillCurrentAsync(client, default));
        _respond = _ => Json(Metadata(digest: "sha256:" + new string('0', 64)));
        Assert.False(await installer.IsStillCurrentAsync(client, default));
        _respond = _ => Json(Metadata(size: Package.Length + 1));
        Assert.False(await installer.IsStillCurrentAsync(client, default));
        _respond = _ => Json(Metadata("1.7.11", name: "LLMGateway-Setup-1.7.11-x64.exe"));
        Assert.False(await installer.IsStillCurrentAsync(client, default));
        _respond = _ => Json(Metadata(name: "LLMGateway-Setup-1.7.10-arm64.exe"));
        Assert.False(await installer.IsStillCurrentAsync(Client(Architecture.Arm64), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => installer.IsStillCurrentAsync(client, default));
        _respond = _ => throw new HttpRequestException("offline");
        await Assert.ThrowsAsync<HttpRequestException>(() => installer.IsStillCurrentAsync(client, default));
        using var canceled = new CancellationTokenSource();
        _respond = _ =>
        {
            canceled.Cancel();
            return Json(Metadata());
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => installer.IsStillCurrentAsync(client, canceled.Token));
        if (OperatingSystem.IsWindows())
            Assert.Throws<IOException>(() => File.WriteAllText(path, "changed"));
        Assert.Equal(Package, File.ReadAllBytes(path));
        Assert.Equal(1, _urls.Count(url => url.EndsWith(".exe", StringComparison.Ordinal)));
        _respond = _ => Json(Metadata());
        Assert.True(await installer.IsStillCurrentAsync(client, default));
    }

    [Fact]
    public void Installation_lease_allows_multiple_gateway_instances_but_excludes_the_installer()
    {
        if (!OperatingSystem.IsWindows()) return;
        var lockFile = Path.Combine(_folder, ".llmgateway-update.lock");
        Assert.True(GatewayUpdateClient.TryAcquireInstallLease(_folder, out var first));
        using (first)
        {
            Assert.NotNull(first);
            Assert.True(GatewayUpdateClient.TryAcquireInstallLease(_folder, out var second));
            using (second)
            {
                Assert.NotNull(second);
                Assert.Throws<IOException>(() => File.Open(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
            }
        }
        using (File.Open(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(GatewayUpdateClient.TryAcquireInstallLease(_folder, out var blocked));
            Assert.Null(blocked);
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(reply(request));
    }

    private sealed class Observer(CancellationTokenSource? cancellation = null) : IProgress<int>
    {
        public int Value { get; private set; }
        public void Report(int value) { Value = value; cancellation?.Cancel(); }
    }

    public void Dispose()
    {
        _http.Dispose();
        Directory.Delete(_folder, true);
    }
}
