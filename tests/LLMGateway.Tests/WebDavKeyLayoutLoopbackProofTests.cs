using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using LLMGateway.Infrastructure.Sync;

namespace LLMGateway.Tests;

public sealed class WebDavKeyLayoutLoopbackProofTests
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
        import sys, ssl
        from pathlib import Path
        from http.server import HTTPServer, BaseHTTPRequestHandler
        scenario=sys.argv[1]
        class Handler(BaseHTTPRequestHandler):
            def log_message(self,*_): pass
            def do_GET(self):
                auth=self.headers.get("Authorization","")
                with open("requests","a",encoding="utf8") as rows: print(self.path,int(bool(auth)),file=rows)
                if scenario=="redirect" or (scenario=="authRedirect" and auth):
                    self.send_response(302)
                    self.send_header("Location","https://127.0.0.1:1/not-allowed")
                elif not auth:
                    self.send_response({"public":200,"multi":207,"proxy":407}.get(scenario,401))
                    self.send_header("WWW-Authenticate",'Digest realm="fixture"' if scenario=="digest" else 'Basic realm="fixture"')
                elif auth!="Basic b3duZXI6Zml4ZWQ=": self.send_response(401)
                else:
                    self.send_response(200); self.end_headers(); self.wfile.write(Path("vault.json").read_bytes()); return
                self.end_headers()
        s=HTTPServer(("127.0.0.1",0),Handler); ctx=ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        ctx.load_cert_chain("server.pem","key.pem"); s.socket=ctx.wrap_socket(s.socket,server_side=True)
        print(s.server_port,flush=True); s.serve_forever()
        """;
    [Theory]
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
        try
        {
            File.WriteAllText(Path.Combine(dir,"server.py"),Server);
            File.WriteAllText(Path.Combine(dir,"server.pem"),cert.ExportCertificatePem());
            File.WriteAllText(Path.Combine(dir,"key.pem"),leafKey.ExportPkcs8PrivateKeyPem());
            File.WriteAllBytes(Path.Combine(dir,"vault.json"),body);
            process.StartInfo=new ProcessStartInfo(OperatingSystem.IsWindows()?"python.exe":"python3")
                {UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=dir,RedirectStandardOutput=true,
                ArgumentList={"-I","-B","-u","server.py",scenario}};
            process.Start();
            var port=int.Parse((await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)))!);
            var uri=new Uri($"https://127.0.0.1:{port}/root/");
            using var otherRsa=RSA.Create(2048);
            var otherReq=new CertificateRequest("CN=Unrelated test CA",otherRsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            otherReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
            using var other=otherReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(1));
            var op=WebDavKeyLayoutLoopbackProof.Verify(uri,"owner",scenario=="wrongCredential"?"wrong":"fixed","fixture",
                scenario=="wrongPassphrase"?"wrong":"fixture passphrase",scenario=="otherVault"?new string('f',64):fingerprint,
                selection.Generation,selection,scenario=="badRoot"?other:ca,CancellationToken.None);
            if(scenario is "badRoot" or "badSan")
            {
                await Assert.ThrowsAsync<HttpRequestException>(()=>op);
                Assert.False(File.Exists(Path.Combine(dir,"requests")));return;
            }
            if(scenario.StartsWith("revoked",StringComparison.Ordinal))await Assert.ThrowsAsync<InvalidOperationException>(()=>op);
            else Assert.Equal(accepted,(await op)!=null);
            var records=File.ReadAllLines(Path.Combine(dir,"requests"));
            Assert.Equal(expectedRequests,records.Length);Assert.Equal("/root/LLMGateway/fixture/vault.json 0",records[0]);
            if(records.Length==2)Assert.Equal("/root/LLMGateway/fixture/vault.json 1",records[1]);
        }
        finally
        {
            if(process.StartInfo.FileName!="" && !process.HasExited){process.Kill(true);await process.WaitForExitAsync();}
            Directory.Delete(dir,true);
        }
    }
}
