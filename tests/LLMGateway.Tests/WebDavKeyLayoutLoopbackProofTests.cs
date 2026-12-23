using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using LLMGateway.Infrastructure.Sync;

namespace LLMGateway.Tests;

public sealed partial class WebDavKeyLayoutLoopbackProofTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private sealed class Selection(int denyAt):WebDavKeyLayoutLoopbackProof.IContext
    {
        internal readonly Guid Generation=Guid.NewGuid();
        private int calls;
        public T Checked<T>(Guid expected,Func<T> start)=>(++calls!=denyAt && Generation==expected)?start():
            throw new InvalidOperationException("Synthetic selection revoked.");
    }
    // OpenSSL through Python's standard library avoids registering a server private key with
    // Windows Schannel or the user certificate store. No Python packages or Internet access.
    private const string Server="""
        import sys, ssl, threading
        from pathlib import Path
        from http.server import HTTPServer, BaseHTTPRequestHandler
        scenario=sys.argv[1]
        class Handler(BaseHTTPRequestHandler):
            def log_message(self,*_): pass
            def parse_request(self):
                ok=super().parse_request()
                if ok: self.server.requests_seen+=1
                return ok
            def do_PUT(self):
                if not scenario.startswith("pub") or not self.path.endswith("/download-authority-v1.bin") or self.headers.get("Authorization")!="Basic b3duZXI6Zml4ZWQ=": self.send_error(403);return
                data=self.rfile.read(int(self.headers["Content-Length"]))
                path=Path("published.bin");seq=int(Path("seq").read_text()) if Path("seq").exists() else 0
                match=self.headers.get("If-Match");absent=self.headers.get("If-None-Match");tag='"rev-'+str(seq)+'"'
                with open("pub-writes","a") as log: print(match or "-",absent or "-",file=log)
                if (not path.exists() and absent!="*") or (path.exists() and match!=tag): self.send_response(412);self.end_headers();return
                seq+=1;path.write_bytes(data);Path("seq").write_text(str(seq))
                if scenario=="pubReconcileFail": Path("fail-reconcile").write_text("1")
                if Path("drop-ack").exists(): Path("drop-ack").unlink();self.close_connection=True;return
                self.send_response(201);self.send_header("ETag",'"rev-'+str(seq)+'"');self.end_headers()
            def do_GET(self):
                auth=self.headers.get("Authorization","")
                with open("requests","a",encoding="utf8") as rows: print(self.path,int(bool(auth)),file=rows)
                if ((scenario=="pubCancel" and not auth) or (scenario=="pubCancelAtVault" and auth and self.path.endswith("/vault.json"))) and Path("arm-pause").exists():
                    import time;Path("at-writer-challenge").write_text("1");n=0
                    while not Path("resume-writer").exists() and n<400: time.sleep(.02);n+=1
                if (((scenario.startswith("inboxChallenge") or scenario=="inboxManualUnaffected") and not auth) or (scenario.startswith("inboxVault") and auth and self.path.endswith("/vault.json"))) and not Path("released").exists():
                    import time;Path("paused").write_text("1");n=0
                    while not Path("released").exists() and n<400: time.sleep(.02);n+=1
                if scenario=="inboxTlsError": self.send_response(503)
                elif scenario=="redirect" or (scenario=="authRedirect" and auth):
                    self.send_response(302)
                    self.send_header("Location","https://127.0.0.1:1/not-allowed")
                elif not auth:
                    self.send_response({"public":200,"multi":207,"proxy":407}.get(scenario,401))
                    self.send_header("WWW-Authenticate",'Digest realm="fixture"' if scenario=="digest" else 'Basic realm="fixture"')
                elif auth!="Basic b3duZXI6Zml4ZWQ=": self.send_response(401)
                elif scenario.startswith("pub") and self.path.endswith("/download-authority-v1.bin"):
                    if not Path("published.bin").exists():self.send_response(404);self.end_headers();return
                    if Path("fail-reconcile").exists():self.send_response(503);self.end_headers();return
                    self.send_response(200);self.send_header("ETag",'"rev-'+Path("seq").read_text()+'"');self.end_headers()
                    self.wfile.write(Path("published.bin").read_bytes());return
                elif self.path.endswith("/download-authority-v1.bin"):
                    if scenario=="inboxRace":
                        import time;Path("entered").write_text("1");n=0
                        while not Path("release").exists() and n<200: time.sleep(.02);n+=1
                    self.send_response(200);self.send_header("ETag",'"head-1"');self.end_headers()
                    self.wfile.write(Path("head.bin").read_bytes());return
                else:
                    self.send_response(200); self.end_headers(); self.wfile.write(Path("vault.json").read_bytes()); return
                self.end_headers()
        s=HTTPServer(("127.0.0.1",0),Handler); ctx=ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        ctx.load_cert_chain("server.pem","key.pem"); s.socket=ctx.wrap_socket(s.socket,server_side=True)
        s.requests_seen=0
        def stop(): sys.stdin.readline(); s.shutdown()
        threading.Thread(target=stop,daemon=True).start()
        print(s.server_port,flush=True); s.serve_forever(poll_interval=0.05); s.server_close()
        print(s.requests_seen,flush=True)
        """;
    private sealed class Fake:LLMGateway.Infrastructure.IReversibleSecretProtector {
        public string Protect(string v)=>Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(v));
        public string Unprotect(string s)=>System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
    [Theory][InlineData("inboxWorkflow",9,true)][InlineData("inboxQuarantine",6,true)][InlineData("inboxRace",3,true)][InlineData("inboxLocalCrash",0,true)][InlineData("inboxTlsError",1,true)][InlineData("inboxCommitFault",3,true)][InlineData("inboxRollback",6,true)][InlineData("inboxProcessDeath",3,true)][InlineData("inboxApprovalChanged",6,true)]
    [InlineData("inboxChallengeDisable",4,true)][InlineData("inboxChallengeRegrant",4,true)]
    [InlineData("inboxVaultDisable",5,true)][InlineData("inboxVaultRevoke",2,true)][InlineData("inboxManualUnaffected",3,true)]
    [InlineData("pubDelivery",20,true)][InlineData("pubLost",12,true)][InlineData("pubCAS",19,true)][InlineData("pubReconcileFail",10,true)]
    [InlineData("pubRollback",19,true)][InlineData("pubCancel",4,true)][InlineData("pubCancelAtVault",5,true)][InlineData("pubTombstone",23,true)][InlineData("pubForeign",13,true)]
    [InlineData("combinedHead",3,true)][InlineData("combinedRevoked",3,false)]
    [InlineData("accept",2,true)][InlineData("public",1,false)][InlineData("multi",1,false)]
    [InlineData("redirect",1,false)][InlineData("authRedirect",2,false)][InlineData("proxy",1,false)]
    [InlineData("badRoot",0,false)][InlineData("badSan",0,false)]
    [InlineData("digest",1,false)][InlineData("wrongCredential",2,false)][InlineData("otherVault",2,false)]
    [InlineData("wrongPassphrase",2,false)][InlineData("revokedBeforeCredentials",1,false)][InlineData("revokedAfterRead",2,false)]
    public async Task ExactChallengeScopeAndTLS(string scenario,int expectedRequests,bool accepted)
    {
        using var rsa=RSA.Create(2048);
        var req=new CertificateRequest("CN=Layout synthetic TLS root",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
        using var ca=req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(1));
        using var leafKey=RSA.Create(2048);
        var lr=new CertificateRequest("CN=127.0.0.1",leafKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var san=new SubjectAlternativeNameBuilder();san.AddIpAddress(scenario=="badSan"?IPAddress.Parse("127.0.0.2"):IPAddress.Loopback);lr.CertificateExtensions.Add(san.Build());
        using var cert=lr.Create(ca,DateTimeOffset.UtcNow.AddHours(-1),DateTimeOffset.UtcNow.AddHours(1),RandomNumberGenerator.GetBytes(16));
        var body=JsonSerializer.SerializeToUtf8Bytes(SyncVaultCrypto.CreateVault("fixture","fixture passphrase"));
        var fingerprint=Convert.ToHexStringLower(SHA256.HashData(body));
        var selection=new Selection(scenario switch{"revokedBeforeCredentials"=>2,"revokedAfterRead"=>3,_=>-1});
        var dir=Directory.CreateTempSubdirectory("gw-layout-loopback-").FullName;
        using var process=new Process();
        var stage="fixture-setup";var started=false;var clientError="none";var count=-1;
        var certificates=new System.Collections.Concurrent.ConcurrentQueue<WebDavKeyLayoutLoopbackProof.CertificateDecision>();
        Exception? failure=null;var cleanup=new List<Exception>();
        try
        {
            File.WriteAllText(Path.Combine(dir,"server.py"),Server);
            File.WriteAllText(Path.Combine(dir,"server.pem"),cert.ExportCertificatePem());
            File.WriteAllText(Path.Combine(dir,"key.pem"),leafKey.ExportPkcs8PrivateKeyPem());
            File.WriteAllBytes(Path.Combine(dir,"vault.json"),body);
            process.StartInfo=new ProcessStartInfo(OperatingSystem.IsWindows()?"python.exe":"python3")
                {UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=dir,RedirectStandardOutput=true,RedirectStandardInput=true,
                ArgumentList={"-I","-B","-u","server.py",scenario}};
            stage="start-server";process.Start();started=true;
            var port=int.Parse((await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)))!);
            var uri=new Uri($"https://127.0.0.1:{port}/root/");
            using var otherRsa=RSA.Create(2048);
            var otherReq=new CertificateRequest("CN=Unrelated test CA",otherRsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            otherReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
            using var other=otherReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(1));
            if(scenario!="public"&&scenario.StartsWith("pub",StringComparison.Ordinal)){await ExercisePublisher(scenario,dir,uri,ca,body,fingerprint);
            }else if(scenario.StartsWith("inbox",StringComparison.Ordinal)){
                await ExerciseInbox(scenario,dir,uri,ca,body,fingerprint);
            }else if(scenario.StartsWith("combined",StringComparison.Ordinal)){
                var g=new WebDavKeyLayoutFixedGrant(new KeyLayoutWitness(Path.Combine(dir,"fixture-authority"),Path.Combine(dir,"business"),Guid.NewGuid(),new Fake()));
                var l=g.Enroll(uri.AbsoluteUri,"owner","fixed","fixture",fingerprint,"fixture passphrase");
                var vault=JsonSerializer.Deserialize<VaultHeader>(body)!;
                var revision=Guid.NewGuid();
                var pair=g.AllocateLocalPair(l);
                var head=new WebDavKeyLayoutFixedGrant.Head(1,l.Scope,"fixture",revision,null,
                    [new(l.Device,l.Generation,scenario=="combinedRevoked")],[new(pair.Provider,pair.Slot,1)],[]);
                var key=SyncVaultCrypto.UnlockDataKey(vault,"fixture passphrase");
                File.WriteAllBytes(Path.Combine(dir,"head.bin"),SyncVaultCrypto.EncryptBytes(JsonSerializer.SerializeToUtf8Bytes(head),key,
                    System.Text.Encoding.UTF8.GetBytes("key-layout-fixed-download/v1/"+l.Scope+"/fixture/head")));
                var shown=false;var read=g.PresentManualLoopback(l,p=>{Assert.True(p.UnverifiedHistory);Assert.Single(p.Suggestions.ToArray());shown=true;},ca,CancellationToken.None);
                if(accepted){Assert.True(await read);Assert.True(shown);}
                else await Assert.ThrowsAsync<InvalidDataException>(()=>read);
                Assert.Equal(new[]{"/root/LLMGateway/fixture/vault.json 0","/root/LLMGateway/fixture/vault.json 1",
                        "/root/LLMGateway/fixture/extensions/provider-key-layout-v1/download-authority-v1.bin 1"},
                    File.ReadAllLines(Path.Combine(dir,"requests")));
            }else{
            var op=WebDavKeyLayoutLoopbackProof.Verify(uri,"owner",scenario=="wrongCredential"?"wrong":"fixed","fixture",
                scenario=="wrongPassphrase"?"wrong":"fixture passphrase",scenario=="otherVault"?new string('f',64):fingerprint,
                selection.Generation,selection,scenario=="badRoot"?other:ca,CancellationToken.None,certificates.Enqueue,value=>stage=value);
            if(scenario is "badRoot" or "badSan")
            {
                var exception=await Record.ExceptionAsync(()=>op);
                clientError=string.Join(" -> ",Chain(exception).Select(e=>e.GetType().Name));
                var error=Assert.IsType<HttpRequestException>(exception);Assert.Equal(HttpRequestError.SecureConnectionError,error.HttpRequestError);
                Assert.Contains(Chain(error),e=>e is System.Security.Authentication.AuthenticationException);
                Assert.NotEmpty(certificates);
                Assert.All(certificates,c=>{
                    Assert.False(c.Accepted);
                    if(scenario=="badRoot")Assert.True(c.Policy.HasFlag(System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors));
                    else Assert.False(c.MatchedSan);
                });
                Assert.Equal("anonymous-get",stage);
            }
            else
            {
            if(scenario.StartsWith("revoked",StringComparison.Ordinal))await Assert.ThrowsAsync<InvalidOperationException>(()=>op);
            else Assert.Equal(accepted,(await op)!=null);
                var records=File.ReadAllLines(Path.Combine(dir,"requests"));
                Assert.Equal(expectedRequests,records.Length);Assert.Equal("/root/LLMGateway/fixture/vault.json 0",records[0]);
                if(records.Length==2)Assert.Equal("/root/LLMGateway/fixture/vault.json 1",records[1]);
            }
        }
        }
        catch(Exception e){failure=e;}
        finally
        {
            if(started)try
            {
                await process.StandardInput.WriteLineAsync("stop");
                count=int.Parse((await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));Assert.Equal(0,process.ExitCode);
            }
            catch(Exception e){cleanup.Add(e);}
            if(started)try
            {if(!process.HasExited){process.Kill(true);await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));}}
            catch(Exception e){cleanup.Add(e);}
            try{Directory.Delete(dir,true);}catch(Exception e){cleanup.Add(e);}
        }
        output.WriteLine($"scenario={scenario}; stage={stage}; callbacks={certificates.Count}; decisions=[{string.Join(";",certificates)}]; client={clientError}; server_http={count}; cleanupErrors={string.Join(",",cleanup.Select(e=>e.GetType().Name))}");
        if(failure!=null)cleanup.Insert(0,failure);
        if(count!=expectedRequests)cleanup.Add(new InvalidOperationException($"Expected {expectedRequests} application HTTP requests; terminal server count {count}."));
        if(cleanup.Count!=0)throw new AggregateException(cleanup);
        static IEnumerable<Exception> Chain(Exception? error){for(var e=error;e!=null;e=e.InnerException)yield return e;}
    }
}
