using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Sync;
using Microsoft.Data.Sqlite;
using G = LLMGateway.Infrastructure.Sync.WebDavKeyLayoutFixedGrant;

namespace LLMGateway.Tests;

// Dual-instance end-to-end verification exercising BOTH public session facades
// (WebDavKeyLayoutPublisherSession and WebDavKeyLayoutInboxSession) against a real
// HTTPS TLS WebDAV server with conditional PUT/GET semantics.
// The server fixture never constructs or forges publisher heads.
public sealed class WebDavKeyLayoutSessionsTests
{
    private sealed class FakeProtector : IReversibleSecretProtector
    {
        public string Protect(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        public string Unprotect(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));
    }

    private sealed class LoopbackSessionTransport(X509Certificate2 root) : IWebDavKeyLayoutTransport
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
                with open("puts.log","a") as f: print(match or "-", absent or "-", file=f)
                if (not path.exists() and absent!="*") or (path.exists() and match!=tag):
                    self.send_response(412); self.end_headers(); return
                seq+=1; path.write_bytes(data); Path("seq").write_text(str(seq))
                if Path("drop-ack").exists(): Path("drop-ack").unlink(); self.close_connection=True; return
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
    public async Task DualInstance_FullLifecycle_PublishReceiveApproveUpdateConflictReconcileRevoke()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=Sessions test root", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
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
        var dir = Directory.CreateTempSubdirectory("gw-layout-sessions-").FullName;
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
            var uri = new Uri($"https://127.0.0.1:{port}/root/");
            var transport = new LoopbackSessionTransport(ca);

            var senderId = Guid.NewGuid();
            var receiverId = Guid.NewGuid();
            var businessDir = Path.Combine(dir, "never-business");
            G Open(Guid id) => new(new KeyLayoutWitness(Path.Combine(dir, id.ToString("N")), businessDir, id, new FakeProtector()));

            var sender = Open(senderId);
            var receiver = Open(receiverId);
            var srcLease = sender.Enroll(uri.AbsoluteUri, "owner", "fixed", "fixture", fp, "fixture passphrase");
            var dstLease = receiver.Enroll(uri.AbsoluteUri, "owner", "fixed", "fixture", fp, "fixture passphrase");

            var pairOffer = sender.CreateExplicitPairingOffer(srcLease, vault);
            receiver.AcceptExplicitPairingOffer(dstLease, vault, pairOffer.Packet);
            var inboxGrant = receiver.EnableInboxForExplicitConsent(dstLease);
            var (writerGrant, offer) = sender.EnablePublisherExplicitly(srcLease, vault);
            var ack = receiver.TrustPublisherExplicitly(inboxGrant, vault, offer);
            sender.ConfirmAudienceExplicitly(writerGrant, vault, ack);

            using var pubSession = new WebDavKeyLayoutPublisherSession(sender, srcLease, writerGrant, "测试发布空间", 1, transport);
            using var inboxSession = new WebDavKeyLayoutInboxSession(receiver, dstLease, "测试接收空间", 1, transport);

            // 1. Initial publish (If-None-Match: *)
            Assert.Equal(KeyLayoutPublisherSessionStatus.None, pubSession.InspectStatus());
            var (prepRes, prop1) = await pubSession.PrepareAsync(suggestedOrder: 7, CancellationToken.None);
            Assert.Equal(KeyLayoutPublisherSessionResult.Prepared, prepRes);
            Assert.NotNull(prop1);
            Assert.True(prop1!.IsCreate);
            Assert.True(prop1.UnverifiedHistory);
            Assert.DoesNotContain("fixed", prop1.ToString());
            Assert.DoesNotContain("https://", prop1.ToString());

            // Allow FileSystemWatcher to deliver notifications for our own Prepare write;
            // the pending proposal must survive self-emitted writes.
            var pubInvalidated = 0;
            pubSession.Invalidated += () => Interlocked.Increment(ref pubInvalidated);
            await Task.Delay(250);
            Assert.Equal(0, Volatile.Read(ref pubInvalidated));

            Assert.Equal(KeyLayoutPublisherSessionResult.Confirmed, await pubSession.ConfirmAsync(prop1.ApprovalTicketId, CancellationToken.None));
            Assert.Equal(KeyLayoutPublisherSessionStatus.ReceiptVerified, pubSession.InspectStatus());

            // 2. Receive via automatic cycle, bind UI, approve independent template v1
            Assert.True(await inboxSession.RunAutomaticCycleAsync(CancellationToken.None));
            KeyLayoutInboxTicket? pending1 = null;
            KeyLayoutInboxDiff[] rows1 = [];
            inboxSession.BindCurrent(null, (state, ticket, rows) =>
            {
                Assert.Equal(KeyLayoutInboxSessionState.Automatic, state);
                pending1 = ticket;
                rows1 = rows.ToArray();
            });
            Assert.NotNull(pending1);
            Assert.Equal(KeyLayoutInboxTicketKind.PendingSuggestion, pending1!.Value.Kind);
            Assert.Equal([new KeyLayoutInboxDiff(1, null, 7)], rows1);
            Assert.Equal(KeyLayoutInboxSessionResult.Success, inboxSession.Edit(KeyLayoutInboxSessionEdit.ApproveIndependentTemplate, pending1));

            // 3. Publish update with dropped PUT ack -> UnknownReceipt -> restart -> read-only ReconcileAsync
            File.WriteAllText(Path.Combine(dir, "drop-ack"), "1");
            var (prep2, prop2) = await pubSession.PrepareAsync(suggestedOrder: 12, CancellationToken.None);
            Assert.Equal(KeyLayoutPublisherSessionResult.Prepared, prep2);
            Assert.False(prop2!.IsCreate);
            Assert.Equal("\"etag-1\"", prop2.BaseTag);
            Assert.Equal(KeyLayoutPublisherSessionResult.UnknownReceipt, await pubSession.ConfirmAsync(prop2.ApprovalTicketId, CancellationToken.None));
            Assert.Equal(KeyLayoutPublisherSessionStatus.MayHaveBeenSent, pubSession.InspectStatus());

            // Restart sender and reconcile read-only (must NOT send another PUT).
            var senderRestarted = Open(senderId);
            var recoveredWriter = senderRestarted.RecoverExistingPublicationGrant();
            Assert.NotNull(recoveredWriter);
            using var pubRestarted = new WebDavKeyLayoutPublisherSession(senderRestarted, srcLease, recoveredWriter!, "测试发布空间", 1, transport);
            Assert.Equal(KeyLayoutPublisherSessionResult.Confirmed, await pubRestarted.ReconcileAsync(CancellationToken.None));
            Assert.Equal(new[] { "- *", "\"etag-1\" -" }, File.ReadAllLines(Path.Combine(dir, "puts.log")));

            // 4. Manual fetch preview shows diff (7 -> 12) without applying or enabling approval.
            var (manualRes, manualTicket) = await inboxSession.FetchManualAsync(CancellationToken.None);
            Assert.Equal(KeyLayoutInboxSessionResult.Success, manualRes);
            Assert.Equal(KeyLayoutInboxTicketKind.ManualPreview, manualTicket!.Value.Kind);
            KeyLayoutInboxDiff[] manualRows = [];
            var inboxInvalidated = 0;
            void WatchManual() => Interlocked.Increment(ref inboxInvalidated);
            inboxSession.Invalidated += WatchManual;
            inboxSession.BindCurrent(manualTicket, (_, ticket, rows) =>
            {
                Assert.Equal(manualTicket, ticket);
                manualRows = rows.ToArray();
            });
            await Task.Delay(250);
            inboxSession.Invalidated -= WatchManual;
            Assert.Equal(0, Volatile.Read(ref inboxInvalidated));
            Assert.Equal([new KeyLayoutInboxDiff(1, 7, 12)], manualRows);
            Assert.Equal(KeyLayoutInboxSessionResult.Conflict, inboxSession.Edit(KeyLayoutInboxSessionEdit.ApproveIndependentTemplate, manualTicket));

            // 5. Revoke recipient with tombstone; receiver quarantines and cannot recover auto grant.
            var (revPrep, revProp) = await pubRestarted.PrepareRevokeRecipientAsync(CancellationToken.None);
            Assert.Equal(KeyLayoutPublisherSessionResult.Prepared, revPrep);
            Assert.True(revProp!.IsRevocation);
            Assert.Equal(KeyLayoutPublisherSessionResult.Confirmed, await pubRestarted.ConfirmAsync(revProp.ApprovalTicketId, CancellationToken.None));
            Assert.False(await inboxSession.RunAutomaticCycleAsync(CancellationToken.None));
            Assert.Null(Open(receiverId).RecoverExistingInboxGrant());

            // 6. Verify isolated template DB only, zero business DB created.
            Assert.False(Directory.Exists(businessDir));
            var receiverDb = Path.Combine(dir, receiverId.ToString("N"), "provider-key-layout-v1.witness.sqlite");
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = receiverDb, Pooling = false }.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT version FROM key_layout_suggestion_approved";
            Assert.Equal(1L, cmd.ExecuteScalar());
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
