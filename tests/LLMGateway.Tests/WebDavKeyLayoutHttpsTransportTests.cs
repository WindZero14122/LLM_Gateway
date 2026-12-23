using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using LLMGateway.Infrastructure.Sync;

namespace LLMGateway.Tests;

public sealed class WebDavKeyLayoutHttpsTransportTests
{
    private sealed class AllowAllContext(Guid generation) : WebDavKeyLayoutLoopbackProof.IContext
    {
        public T Checked<T>(Guid expected, Func<T> action)
            => expected == generation ? action() : throw new InvalidOperationException("Generation mismatch.");
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(Uri? Uri, bool HasAuth, string? Scheme)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri, request.Headers.Authorization is not null, request.Headers.Authorization?.Scheme));
            return Task.FromResult(respond(request, Requests.Count));
        }
    }

    [Theory]
    [InlineData("http://dav.example.com/root/", false)]
    [InlineData("https://user:pass@dav.example.com/root/", false)]
    [InlineData("https://dav.example.com/root/?a=1", false)]
    [InlineData("https://dav.example.com/root/#frag", false)]
    [InlineData("https://dav.example.com/root", false)]
    [InlineData("https://dav.example.com/root%20a/", false)]
    [InlineData("https://dav.example.com/root//sub/", false)]
    [InlineData("https://127.0.0.1:8443/root/", false)]
    [InlineData("https://[::1]:8443/root/", false)]
    [InlineData("https://[::ffff:127.0.0.1]:8443/root/", false)]
    [InlineData("https://localhost:8443/root/", false)]
    [InlineData("https://sub.localhost/root/", false)]
    [InlineData("https://dav.example.com/root/", true)]
    public void ProductionAddressPolicy_RejectsUnsafeOrLoopbackTargets(string raw, bool expected)
    {
        var ok = WebDavKeyLayoutHttpsTransport.IsValidProductionAddress(new Uri(raw), out _);
        Assert.Equal(expected, ok);
    }

    [Fact]
    public void ProductionHandler_UsesStrictSystemTlsWithoutRedirectsOrCookies()
    {
        using var handler = WebDavKeyLayoutHttpsTransport.CreateProductionHandler();
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseProxy);
        Assert.False(handler.PreAuthenticate);
        Assert.Null(handler.Credentials);
        Assert.Equal(TimeSpan.Zero, handler.PooledConnectionLifetime);
        Assert.Equal(X509RevocationMode.Online, handler.SslOptions.CertificateRevocationCheckMode);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "Basic")]
    [InlineData(HttpStatusCode.MultiStatus, "Basic")]
    [InlineData(HttpStatusCode.Found, "Basic")]
    [InlineData(HttpStatusCode.ProxyAuthenticationRequired, "Basic")]
    [InlineData(HttpStatusCode.Unauthorized, "Digest")]
    public async Task ChallengeGate_NeverSendsCredentialsWithoutBasic401(HttpStatusCode firstStatus, string scheme)
    {
        var vault = SyncVaultCrypto.CreateVault("fixture", "fixture passphrase");
        var body = JsonSerializer.SerializeToUtf8Bytes(vault);
        var fp = Convert.ToHexStringLower(SHA256.HashData(body));
        var handler = new RecordingHandler((_, _) =>
        {
            var r = new HttpResponseMessage(firstStatus);
            r.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue(scheme, "realm=\"dav\""));
            if (firstStatus == HttpStatusCode.Found)
                r.Headers.Location = new Uri("https://evil.example.com/");
            return r;
        });

        var transport = new WebDavKeyLayoutHttpsTransport(() => handler);
        var gen = Guid.NewGuid();
        var scope = await transport.VerifyAsync(
            new Uri("https://dav.example.com/root/"),
            "owner", "secret", "fixture", "fixture passphrase", fp, gen,
            new AllowAllContext(gen), CancellationToken.None);

        Assert.Null(scope);
        Assert.Single(handler.Requests);
        Assert.False(handler.Requests[0].HasAuth);
    }

    [Fact]
    public async Task VaultVerification_AcceptsMatchingVaultAndRejectsOversizedOrWrongFingerprint()
    {
        var vault = SyncVaultCrypto.CreateVault("fixture", "fixture passphrase");
        var body = JsonSerializer.SerializeToUtf8Bytes(vault);
        var fp = Convert.ToHexStringLower(SHA256.HashData(body));
        var gen = Guid.NewGuid();

        RecordingHandler MakeHandler(byte[] vaultBytes, long? contentLength = null) => new((_, n) =>
        {
            if (n == 1)
            {
                var c = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                c.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Basic", "realm=\"dav\""));
                return c;
            }
            var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(vaultBytes) };
            if (contentLength.HasValue)
                ok.Content.Headers.ContentLength = contentLength.Value;
            return ok;
        });

        var goodHandler = MakeHandler(body);
        var goodTransport = new WebDavKeyLayoutHttpsTransport(() => goodHandler);
        var opCalled = false;
        var scope = await goodTransport.VerifyAsync(
            new Uri("https://dav.example.com/root/"),
            "owner", "secret", "fixture", "fixture passphrase", fp, gen,
            new AllowAllContext(gen), CancellationToken.None,
            (_, auth, header) =>
            {
                opCalled = true;
                Assert.Equal("Basic", auth.Scheme);
                Assert.Equal("fixture", header.SpaceId);
                return Task.CompletedTask;
            });
        Assert.NotNull(scope);
        Assert.True(opCalled);
        Assert.Equal(2, goodHandler.Requests.Count);
        Assert.False(goodHandler.Requests[0].HasAuth);
        Assert.True(goodHandler.Requests[1].HasAuth);

        var wrongFpTransport = new WebDavKeyLayoutHttpsTransport(() => MakeHandler(body));
        var wrongFp = await wrongFpTransport.VerifyAsync(
            new Uri("https://dav.example.com/root/"),
            "owner", "secret", "fixture", "fixture passphrase", new string('0', 64), gen,
            new AllowAllContext(gen), CancellationToken.None);
        Assert.Null(wrongFp);

        var oversizedTransport = new WebDavKeyLayoutHttpsTransport(() => MakeHandler(body, 16 * 1024 + 1));
        var oversized = await oversizedTransport.VerifyAsync(
            new Uri("https://dav.example.com/root/"),
            "owner", "secret", "fixture", "fixture passphrase", fp, gen,
            new AllowAllContext(gen), CancellationToken.None);
        Assert.Null(oversized);
    }

    [Fact]
    public async Task ProductionTransport_RejectsLoopbackBeforeSendingAnyRequest()
    {
        var gen = Guid.NewGuid();
        var scope = await WebDavKeyLayoutHttpsTransport.SystemDefault.VerifyAsync(
            new Uri("https://127.0.0.1:443/root/"),
            "owner", "secret", "fixture", "fixture passphrase", new string('a', 64), gen,
            new AllowAllContext(gen), CancellationToken.None);
        Assert.Null(scope);
    }
}
