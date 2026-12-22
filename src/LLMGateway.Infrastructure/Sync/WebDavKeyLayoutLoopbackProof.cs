using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using LLMGateway.Core.Sync;
using Store=LLMGateway.Infrastructure.Sync.WebDavKeyLayoutStore;

namespace LLMGateway.Infrastructure.Sync;

// Protocol fixture only: numeric loopback, explicit ephemeral test root and no production entry.
internal static class WebDavKeyLayoutLoopbackProof
{
    internal interface IContext
    {
        // Must validate expected local credential generation/intent under the same lock while starting the request.
        T Checked<T>(Guid generation,Func<T> action);
        // Final scope verification only; this callback is never used to start I/O.
        T Finish<T>(Guid generation,Func<T> action)=>Checked(generation,action);
    }

    internal sealed record CertificateDecision(SslPolicyErrors Policy,bool MatchedSan,bool Accepted);
    internal static async Task<Store.Scope?> Verify(Uri address,string account,string password, string space,
        string passphrase,string expectedFingerprint,Guid generation,IContext context,X509Certificate2 testRoot,CancellationToken ct,
        Action<CertificateDecision>? observedCertificate=null,Action<string>? observedStage=null,
        Func<HttpClient,AuthenticationHeaderValue,VaultHeader,Task>? verifiedLoopbackRead=null)
    {
        if(address.Scheme!="https" || !IPAddress.TryParse(address.IdnHost,out var ip) || !IPAddress.IsLoopback(ip)
            || address.UserInfo!="" || address.Query!="" || address.Fragment!="" || !address.AbsolutePath.EndsWith('/')
            || account.Length==0 || account!=account.Trim() || account.Contains(':') || account.Any(char.IsControl)
            || password.Length==0 || generation==Guid.Empty || SyncScopePolicy.ValidateSpaceId(space)!=space) return null;
        var path=new Uri(address,$"LLMGateway/{space}/vault.json");
        using var handler=new SocketsHttpHandler{AllowAutoRedirect=false,UseCookies=false,UseProxy=false,PreAuthenticate=false,
            Credentials=null,PooledConnectionLifetime=TimeSpan.Zero,MaxResponseHeadersLength=16,
            SslOptions=new SslClientAuthenticationOptions{
                RemoteCertificateValidationCallback=(_,cert,_,errors)=>{
                    var san=cert is X509Certificate2 leaf && leaf.MatchesHostname(address.IdnHost,allowWildcards:false,allowCommonName:false);
                    var accepted=errors==SslPolicyErrors.None && san;
                    observedCertificate?.Invoke(new(errors,san,accepted));return accepted;
                },
                CertificateChainPolicy=new X509ChainPolicy{
                TrustMode=X509ChainTrustMode.CustomRootTrust,CustomTrustStore={testRoot},RevocationMode=X509RevocationMode.NoCheck,
                DisableCertificateDownloads=true}}};
        using var http=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(12),MaxResponseContentBufferSize=16*1024};
        using var anon=new HttpRequestMessage(HttpMethod.Get,path){Version=HttpVersion.Version11,VersionPolicy=HttpVersionPolicy.RequestVersionExact};
        observedStage?.Invoke("anonymous-get");
        using var challenge=await context.Checked(generation,()=>http.SendAsync(anon,HttpCompletionOption.ResponseHeadersRead,ct));
        if(challenge.StatusCode!=HttpStatusCode.Unauthorized ||
           !challenge.Headers.WwwAuthenticate.Any(x=>x.Scheme.Equals("Basic",StringComparison.OrdinalIgnoreCase))) return null;
        using var request=new HttpRequestMessage(HttpMethod.Get,path){Version=HttpVersion.Version11,VersionPolicy=HttpVersionPolicy.RequestVersionExact};
        var bytes=Encoding.UTF8.GetBytes(account+":"+password);
        try{request.Headers.Authorization=new AuthenticationHeaderValue("Basic",Convert.ToBase64String(bytes));}
        finally{CryptographicOperations.ZeroMemory(bytes);}
        observedStage?.Invoke("authenticated-get");
        using var response=await context.Checked(generation,()=>http.SendAsync(request,ct));
        if(response.StatusCode!=HttpStatusCode.OK)return null;
        observedStage?.Invoke("verify-vault");
        await response.Content.LoadIntoBufferAsync(16*1024,ct);
        var header=JsonSerializer.Deserialize<VaultHeader>(await response.Content.ReadAsByteArrayAsync(ct));
        if(header==null || header.SpaceId!=space)return null;
        var fingerprint=Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(header)));
        if(fingerprint!=expectedFingerprint)return null;
        try{var key=SyncVaultCrypto.UnlockDataKey(header,passphrase);CryptographicOperations.ZeroMemory(key);}
        catch(Exception ex) when(ex is CryptographicException or FormatException or ArgumentException){return null;}
        if(verifiedLoopbackRead!=null) await verifiedLoopbackRead(http,request.Headers.Authorization!,header);
        observedStage?.Invoke("final-admission");
        return context.Finish(generation,()=>Store.Scope.FromVerifiedIdentity(address.AbsoluteUri,account,fingerprint));
    }
}
