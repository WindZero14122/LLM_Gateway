using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Sync;

namespace LLMGateway.Tests;

public sealed class WebDavKeyLayoutHostServiceTests
{
    private sealed class FakeProtector : IReversibleSecretProtector
    {
        public string Protect(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        public string Unprotect(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));
    }

    private sealed class LoopbackTransport(X509Certificate2 root) : IWebDavKeyLayoutTransport
    {
        public Task<WebDavKeyLayoutStore.Scope?> VerifyAsync(
            Uri address, string account, string password, string space, string passphrase,
            string expectedFingerprint, Guid generation, WebDavKeyLayoutLoopbackProof.IContext context,
            CancellationToken ct, Func<HttpClient, AuthenticationHeaderValue, VaultHeader, Task>? verifiedOperation = null)
            => WebDavKeyLayoutLoopbackProof.Verify(
                address, account, password, space, passphrase, expectedFingerprint,
                generation, context, root, ct, verifiedLoopbackRead: verifiedOperation);
    }

    private const string DavServer = """
        import sys, ssl, threading
        from pathlib import Path
        from http.server import HTTPServer, BaseHTTPRequestHandler
        class Handler(BaseHTTPRequestHandler):
            def log_message(self,*_): pass
            def do_PUT(self):
                if not self.path.endswith("/download-authority-v1.bin") or self.headers.get("Authorization")!="Basic b3duZXI6Zml4ZWQ=":
                    self.send_error(403); return
                data=self.rfile.read(int(self.headers["Content-Length"]))
                path=Path("head.bin"); seq=int(Path("seq").read_text()) if Path("seq").exists() else 0
                match=self.headers.get("If-Match"); absent=self.headers.get("If-None-Match"); tag='"etag-'+str(seq)+'"'
                if (not path.exists() and absent!="*") or (path.exists() and match!=tag):
                    self.send_response(412); self.end_headers(); return
                seq+=1; path.write_bytes(data); Path("seq").write_text(str(seq))
                self.send_response(201); self.send_header("ETag",'"etag-'+str(seq)+'"'); self.end_headers()
            def do_GET(self):
                auth=self.headers.get("Authorization","")
                if not auth:
                    self.send_response(401); self.send_header("WWW-Authenticate",'Basic realm="dav"'); self.end_headers(); return
                if auth!="Basic b3duZXI6Zml4ZWQ=":
                    self.send_response(401); self.end_headers(); return
                if self.path.endswith("/download-authority-v1.bin"):
                    if not Path("head.bin").exists(): self.send_response(404); self.end_headers(); return
                    self.send_response(200); self.send_header("ETag",'"etag-'+Path("seq").read_text()+'"'); self.end_headers()
                    self.wfile.write(Path("head.bin").read_bytes()); return
                self.send_response(200); self.end_headers(); self.wfile.write(Path("vault.json").read_bytes())
        s=HTTPServer(("127.0.0.1",0),Handler)
        ctx=ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        ctx.load_cert_chain("server.pem","key.pem")
        s.socket=ctx.wrap_socket(s.socket,server_side=True)
        def stop(): sys.stdin.readline(); s.shutdown()
        threading.Thread(target=stop,daemon=True).start()
        print(s.server_port,flush=True); s.serve_forever(poll_interval=0.05); s.server_close()
        """;

    [Fact]
    public async Task HostService_PassiveLookupCreatesNoFiles_AndProductionRejectsLoopback()
    {
        var dir = Directory.CreateTempSubdirectory("gw-layout-host-passive-").FullName;
        try
        {
            var localAppData = Path.Combine(dir, "local");
            var installDir = Path.Combine(dir, "install");
            var dbDir = Path.Combine(dir, "db");
            Directory.CreateDirectory(installDir);
            Directory.CreateDirectory(dbDir);
            var inst = new WebDavKeyLayoutInstallation(localAppData, installDir, dbDir, new FakeProtector(), new FakeProtector());
            var host = new WebDavKeyLayoutHostService(inst.OpenExisting, inst.ProvisionForExplicitConsent);

            var status = host.InspectStatus();
            Assert.False(status.Enrolled);
            Assert.False(Directory.Exists(inst.DirectoryPath));
            Assert.Null(host.OpenInboxSession("空间 A", 1));
            Assert.Null(host.OpenPublisherSession("空间 A", 1));

            // Production transport must reject loopback & HTTP enrollment before provisioning any files.
            Assert.Equal(KeyLayoutHostResult.InvalidInput, host.EnrollExplicitly("https://127.0.0.1:443/root/", "owner", "pw", "fixture", new string('a', 64), "pass"));
            Assert.Equal(KeyLayoutHostResult.InvalidInput, host.EnrollExplicitly("http://dav.example.com/root/", "owner", "pw", "fixture", new string('a', 64), "pass"));
            Assert.False(Directory.Exists(inst.DirectoryPath));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
        await Task.CompletedTask;
    }

    [Fact]
    public async Task HostService_FullMutualHandshake_AutoSchedulerRunsAndHaltsOnRevoke()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=Host test root", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var ca = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var leafKey = RSA.Create(2048);
        var lr = new CertificateRequest("CN=127.0.0.1", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        lr.CertificateExtensions.Add(san.Build());
        using var cert = lr.Create(ca, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1), RandomNumberGenerator.GetBytes(16));

        var vault = SyncVaultCrypto.CreateVault("fixture", "fixture passphrase");
        var vaultBytes = JsonSerializer.SerializeToUtf8Bytes(vault);
        var fp = Convert.ToHexStringLower(SHA256.HashData(vaultBytes));
        var dir = Directory.CreateTempSubdirectory("gw-layout-host-e2e-").FullName;
        using var proc = new Process();
        try
        {
            File.WriteAllText(Path.Combine(dir, "server.py"), DavServer);
            File.WriteAllText(Path.Combine(dir, "server.pem"), cert.ExportCertificatePem());
            File.WriteAllText(Path.Combine(dir, "key.pem"), leafKey.ExportPkcs8PrivateKeyPem());
            File.WriteAllBytes(Path.Combine(dir, "vault.json"), vaultBytes);
            proc.StartInfo = new ProcessStartInfo(OperatingSystem.IsWindows() ? "python.exe" : "python3")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = dir,
                RedirectStandardOutput = true,
                RedirectStandardInput = true,
                ArgumentList = { "-I", "-B", "-u", "server.py" }
            };
            proc.Start();
            var port = int.Parse((await proc.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)))!);
            var uri = $"https://127.0.0.1:{port}/root/";
            var transport = new LoopbackTransport(ca);

            WebDavKeyLayoutHostService MakeHost(string name)
            {
                var local = Path.Combine(dir, name, "local");
                var install = Path.Combine(dir, name, "install");
                var db = Path.Combine(dir, "never-business");
                Directory.CreateDirectory(install);
                var inst = new WebDavKeyLayoutInstallation(local, install, db, new FakeProtector(), new FakeProtector());
                return new WebDavKeyLayoutHostService(inst.OpenExisting, inst.ProvisionForExplicitConsent, transport);
            }

            var senderHost = MakeHost("sender");
            var receiverHost = MakeHost("receiver");
            Assert.Equal(KeyLayoutHostResult.Ok, senderHost.EnrollExplicitly(uri, "owner", "fixed", "fixture", fp, "fixture passphrase"));
            Assert.Equal(KeyLayoutHostResult.Ok, receiverHost.EnrollExplicitly(uri, "owner", "fixed", "fixture", fp, "fixture passphrase"));

            // Slot pairing packet exchange
            var (expRes, slotPacket) = await senderHost.ExportSlotPairingOfferAsync(CancellationToken.None);
            Assert.Equal(KeyLayoutHostResult.Ok, expRes);
            Assert.Equal(KeyLayoutHostResult.Ok, await receiverHost.ImportSlotPairingOfferAsync(slotPacket!, CancellationToken.None));

            // Receiver explicitly enables auto-receive before accepting publisher offer
            using var inbox = receiverHost.OpenInboxSession("接收端空间", 1)!;
            Assert.Equal(KeyLayoutInboxSessionResult.Success, inbox.Edit(KeyLayoutInboxSessionEdit.AllowAutomatic));

            // Mutual v2 publisher handshake
            var (offerRes, pubOffer) = await senderHost.EnablePublisherOfferAsync(CancellationToken.None);
            Assert.Equal(KeyLayoutHostResult.Ok, offerRes);
            var (ackRes, ackPacket) = await receiverHost.TrustPublisherOfferAsync(pubOffer!, CancellationToken.None);
            Assert.Equal(KeyLayoutHostResult.Ok, ackRes);
            Assert.Equal(KeyLayoutHostResult.Ok, await senderHost.ConfirmAudienceAckAsync(ackPacket!, CancellationToken.None));
            Assert.True(senderHost.InspectStatus().PublisherReady);

            // Publish suggestion #9
            using var publisher = senderHost.OpenPublisherSession("发布端空间", 1)!;
            var (prepRes, prop) = await publisher.PrepareAsync(9, CancellationToken.None);
            Assert.Equal(KeyLayoutPublisherSessionResult.Prepared, prepRes);
            Assert.Equal(KeyLayoutPublisherSessionResult.Confirmed, await publisher.ConfirmAsync(prop!.ApprovalTicketId, CancellationToken.None));

            // Public scheduler constructor enforces >= 1 minute interval.
            Assert.Throws<ArgumentOutOfRangeException>(() => new WebDavKeyLayoutAutoScheduler(inbox, TimeSpan.FromSeconds(10)));

            // Internal short-interval test verifies automatic delivery and clean halt upon revoke.
            await using var scheduler = new WebDavKeyLayoutAutoScheduler(inbox, TimeSpan.FromMilliseconds(120), allowShortTestInterval: true);
            Assert.True(scheduler.Start());
            var delivered = false;
            var lastDiag = "none";
            for (var i = 0; i < 40 && !delivered; i++)
            {
                await Task.Delay(50);
                inbox.BindCurrent(null, (state, ticket, rows) =>
                {
                    lastDiag = $"i={i},running={scheduler.IsRunning},state={state},ticket={ticket},rows={rows.Length},order={(rows.Length>0?rows[0].SuggestedOrder:null)}";
                    if (state == KeyLayoutInboxSessionState.Automatic && ticket is { Kind: KeyLayoutInboxTicketKind.PendingSuggestion } && rows.Length == 1 && rows[0].SuggestedOrder == 9)
                        delivered = true;
                });
            }
            Assert.True(delivered, lastDiag);

            // Revoke receiver consent -> scheduler stops itself cleanly without zombie polling.
            receiverHost.RevokeAll();
            for (var i = 0; i < 40 && scheduler.IsRunning; i++)
                await Task.Delay(50);
            Assert.False(scheduler.IsRunning);
            Assert.False(receiverHost.InspectStatus().Enrolled);
        }
        finally
        {
            try
            {
                await proc.StandardInput.WriteLineAsync("stop");
                await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch { }
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
