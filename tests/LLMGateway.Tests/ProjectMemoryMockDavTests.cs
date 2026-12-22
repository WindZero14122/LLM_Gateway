using System.Net;
using System.Net.Http.Headers;
using System.Text;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LLMGateway.Tests;

public sealed partial class ProjectMemoryLocalTests
{
    sealed class MockDav : HttpMessageHandler
    {
        internal Dictionary<string,(byte[] Bytes,int Revision)> Files {get;}=[];
        internal List<(string Method,string Path)> Calls {get;}=[];
        internal Func<string,string,Task>? Before;
        internal Func<string,Task>? After;
        internal bool DropNextHeadReply,DelayNextHead,RejectMissingParent,ForceConflict;
        readonly HashSet<string> dirs=new(StringComparer.Ordinal);
        (string Path,byte[] Data,bool Create,string Expected)? delayed;
        internal bool DeliverDelayed()
        {
            if(delayed is not {} item)return false;delayed=null;
            bool exists=Files.TryGetValue(item.Path,out var current);
            if(item.Create?exists:(!exists || item.Expected!=$"\"{current.Revision}\""))return false;
            Files[item.Path]=(item.Data,current.Revision+1);return true;
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            var path=req.RequestUri!.AbsolutePath;var method=req.Method.Method;Calls.Add((method,path));
            if(Before!=null)await Before(method,path);
            var exists=Files.TryGetValue(path,out var o);string etag=$"\"{o.Revision}\"";
            if(method=="MKCOL"){dirs.Add(path.TrimEnd('/'));return new(HttpStatusCode.Created);}
            if(method=="GET" && path.EndsWith("/head.bin") && (ForceConflict || RejectMissingParent&&!dirs.Contains(path[..path.LastIndexOf('/')])))return new(HttpStatusCode.Conflict);
            if(method=="GET")
            {
                if(!exists)return new(HttpStatusCode.NotFound);
                var r=new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(o.Bytes)};
                r.Headers.ETag=EntityTagHeaderValue.Parse(etag);return r;
            }
            Assert.Equal("PUT",method);
            bool create=req.Headers.IfNoneMatch.Any(),replace=req.Headers.IfMatch.Any();
            Assert.NotEqual(create,replace);
            if(create&&exists || replace&&(!exists || req.Headers.IfMatch.Single().Tag!=etag))return new(HttpStatusCode.PreconditionFailed);
            if(DelayNextHead && path.EndsWith("/head.bin")){DelayNextHead=false;delayed=(path,await req.Content!.ReadAsByteArrayAsync(ct),create,etag);return new(HttpStatusCode.RequestTimeout);}
            Files[path]=(await req.Content!.ReadAsByteArrayAsync(ct),o.Revision+1);
            if(After!=null)await After(path);
            if(path.EndsWith("/head.bin") && DropNextHeadReply){DropNextHeadReply=false;throw new HttpRequestException("synthetic response loss");}
            return new(HttpStatusCode.Created);
        }
        internal WebDavSyncTransport Transport()=>new("https://fixture.invalid/dav","user","fixture-only",this);
    }
    static readonly byte[] FakeKey=Enumerable.Range(0,32).Select(x=>(byte)x).ToArray();
    static async Task<ProjectMemoryLocal.Cycle> Cycle(Device d,WebDavSyncTransport dav)
    {await using var db=d.Db();return await ProjectMemoryLocal.RunTransportAsync(db,dav,"fixture",FakeKey);}
    static async Task Add(Device d,string id,string text,string? workspace=null,string[]? tags=null)
    {
        await using var db=d.Db();db.ProjectContextMemories.Add(new(){Id=id,ProjectId=P,Content=text,WorkspaceId=workspace,
            TagsJson=System.Text.Json.JsonSerializer.Serialize(tags??[]),CreatedAtUtc=DateTime.UnixEpoch});
        await db.SaveChangesAsync();
    }
    [Fact] public async Task FreshStrictCollectionsAndUnrelatedHeadConflict()
    {
        await using var d=new Device();await d.Start();await Add(d,Id,"test");
        var mock=new MockDav{RejectMissingParent=true};using var dav=mock.Transport();
        Assert.Equal("applied",(await Cycle(d,dav)).Status);
        var count=mock.Calls.Count;mock.ForceConflict=true;
        await Assert.ThrowsAsync<IOException>(()=>Cycle(d,dav));
        Assert.DoesNotContain(mock.Calls.Skip(count),x=>x.Method=="PUT");
    }
    [Fact] public async Task NoBodyReadAfterManifestResponseRevokesConsent()
    {
        await using var a=new Device();await using var b=new Device();await a.Start();await b.Start();
        await Add(a,Id,"test");var mock=new MockDav();using var dav=mock.Transport();await Cycle(a,dav);
        var count=mock.Calls.Count;
        mock.Before=async (method,path)=>{if(method=="GET"&&path.Contains("/commits/")){await using var db=b.Db();await ProjectMemoryLocal.SetEnabledAsync(db,Space,false);}};
        Assert.Equal("disabled",(await Cycle(b,dav)).Status);
        Assert.DoesNotContain(mock.Calls.Skip(count),x=>x.Path.Contains("/records/"));
    }
    [Fact] public async Task DisabledHasNoRemoteTrafficAndTwoSQLiteDevicesMergeStableIds()
    {
        await using var a=new Device();await using var b=new Device();await a.Start(enabled:false);await b.Start();
        var remote=new MockDav();using var dav=remote.Transport();
        Assert.Equal(Space,ProjectMemoryLocal.SpaceKey(dav,"fixture"));
        await Add(a,Id,"synthetic note A");
        await Add(a,"dddddddddddddddddddddddddddddddd","excluded",tags:["DEVELOPMENT-STANDARD"]);
        await Add(a,"eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee","excluded",workspace:"fixture");
        Assert.Equal("disabled",(await Cycle(a,dav)).Status);Assert.Empty(remote.Calls);
        await using(var db=a.Db())await ProjectMemoryLocal.SetEnabledAsync(db,Space,true);
        Assert.Equal("applied",(await Cycle(a,dav)).Status);Assert.Equal(3,remote.Files.Count);
        await Add(b,"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","synthetic note B");
        Assert.Equal("applied",(await Cycle(b,dav)).Status);
        Assert.Equal("applied",(await Cycle(a,dav)).Status);
        Assert.Equal("applied",(await Cycle(b,dav)).Status);
        await using(var db=b.Db()){Assert.Equal(2,await db.ProjectContextMemories.CountAsync());Assert.Equal("synthetic note A",(await db.ProjectContextMemories.FindAsync(Id))!.Content);}
        Assert.All(remote.Files,item=>{Assert.Contains("/extensions/project-memories-v1/",item.Key);Assert.DoesNotContain("synthetic note",Encoding.UTF8.GetString(item.Value.Bytes));});
        await a.Set("UPDATE project_context_memories SET IsArchived=1 WHERE Id='aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'");
        Assert.Equal("applied",(await Cycle(a,dav)).Status);Assert.Equal("applied",(await Cycle(b,dav)).Status);
        await using(var db=b.Db())Assert.True((await db.ProjectContextMemories.FindAsync(Id))!.IsArchived);
    }

    [Theory] [InlineData(true,true)] [InlineData(true,false)] [InlineData(false,true)] [InlineData(false,false)]
    public async Task DriftOrDisableBeforeFirstContentOrBeforeCASNeverPublishes(bool beforeContent,bool disable)
    {
        await using var d=new Device();await d.Start();await Add(d,Id,"private fixture");
        var remote=new MockDav();using var dav=remote.Transport();
        async Task Change()
        {
            if(disable){await using var db=d.Db();await ProjectMemoryLocal.SetEnabledAsync(db,Space,false);}
            else await d.Set("UPDATE project_context_memories SET WorkspaceId='became-private'");
        }
        if(beforeContent)remote.Before=async (m,p)=>{if(m=="MKCOL"&&p.EndsWith("/commits")) await Change();};
        else remote.After=async p=>{if(p.Contains("/commits/"))await Change();};
        Assert.Equal("write-gate-closed",(await Cycle(d,dav)).Status);
        Assert.DoesNotContain(remote.Calls,x=>x.Method=="PUT"&&x.Path.EndsWith("/head.bin"));
        if(beforeContent)Assert.DoesNotContain(remote.Calls,x=>x.Method=="PUT");
    }
    [Fact] public async Task LostHeadReplyAndConcurrentEditRecoverAtNextMockDavCycle()
    {
        await using var a=new Device();await a.Start();await Add(a,Id,"published");
        var remote=new MockDav{DropNextHeadReply=true};using var dav=remote.Transport();
        Assert.Equal("publication-needs-reconciliation",(await Cycle(a,dav)).Status);
        await a.Set("UPDATE project_context_memories SET Content='newer local'");
        Assert.Equal(nameof(ProjectMemoryLocal.Recovery.AppliedWithLocalEdits),(await Cycle(a,dav)).Status);
        Assert.Equal("applied",(await Cycle(a,dav)).Status);
        await using var b=new Device();await b.Start();Assert.Equal("applied",(await Cycle(b,dav)).Status);
        await using var db=b.Db();Assert.Equal("newer local",(await db.ProjectContextMemories.SingleAsync()).Content);
    }
    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task BothConflictChoicesApplyToExactAuthenticatedVersions(bool localWins)
    {
        await using var a=new Device();await using var b=new Device();await a.Start();await b.Start();var remote=new MockDav();using var dav=remote.Transport();
        await Add(a,Id,"common");Assert.Equal("applied",(await Cycle(a,dav)).Status);Assert.Equal("applied",(await Cycle(b,dav)).Status);
        await a.Set("UPDATE project_context_memories SET Content='alpha'");
        await b.Set("UPDATE project_context_memories SET Content='beta'");
        Assert.Equal("applied",(await Cycle(a,dav)).Status);
        var result=await Cycle(b,dav);Assert.Equal("Conflict",result.Status);var choice=Assert.Single(result.Choices);
        await using(var db=b.Db())Assert.True(localWins?await ProjectMemoryLocal.ChooseLocalAsync(db,choice):await ProjectMemoryLocal.ChooseRemoteAsync(db,choice));
        Assert.Equal("applied",(await Cycle(b,dav)).Status);Assert.Equal("applied",(await Cycle(a,dav)).Status);
        await using var after=a.Db();Assert.Equal(localWins?"beta":"alpha",(await after.ProjectContextMemories.SingleAsync()).Content);
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task OfflineForgetVersusEditCannotResurrectSameId(bool localIsForget)
    {
        await using var a=new Device();await using var b=new Device();await a.Start();await b.Start();var remote=new MockDav();using var dav=remote.Transport();
        await Add(a,Id,"common");Assert.Equal("applied",(await Cycle(a,dav)).Status);Assert.Equal("applied",(await Cycle(b,dav)).Status);
        var forget="UPDATE project_context_memories SET IsArchived=1";
        var edit="UPDATE project_context_memories SET Content='offline edit'";
        await a.Set(localIsForget?edit:forget);await b.Set(localIsForget?forget:edit);
        Assert.Equal("applied",(await Cycle(a,dav)).Status);
        int before=remote.Calls.Count(x=>x.Method=="PUT"&&x.Path.EndsWith("/head.bin"));
        var result=await Cycle(b,dav);Assert.Equal("Conflict",result.Status);var choice=Assert.Single(result.Choices);
        Assert.Equal(localIsForget?ProjectMemoryLocal.AllowedChoice.LocalOnly:ProjectMemoryLocal.AllowedChoice.RemoteOnly,choice.Allowed);
        await using(var db=b.Db())
        {
            Assert.False(localIsForget?await ProjectMemoryLocal.ChooseRemoteAsync(db,choice):await ProjectMemoryLocal.ChooseLocalAsync(db,choice));
            Assert.True(localIsForget?await ProjectMemoryLocal.ChooseLocalAsync(db,choice):await ProjectMemoryLocal.ChooseRemoteAsync(db,choice));
        }
        Assert.Equal("applied",(await Cycle(b,dav)).Status);Assert.Equal("applied",(await Cycle(a,dav)).Status);
        Assert.Equal(before+(localIsForget?1:0),remote.Calls.Count(x=>x.Method=="PUT"&&x.Path.EndsWith("/head.bin")));
        await using(var db=a.Db())Assert.True((await db.ProjectContextMemories.SingleAsync()).IsArchived);
        await using(var db=b.Db())Assert.True((await db.ProjectContextMemories.SingleAsync()).IsArchived);
        await using var c=new Device();await c.Start();Assert.Equal("applied",(await Cycle(c,dav)).Status);
        await using var fresh=c.Db();Assert.Empty(await fresh.ProjectContextMemories.ToListAsync());
    }
    [Theory] [InlineData(true,false)] [InlineData(false,false)] [InlineData(false,true)] [InlineData(true,true)]
    public async Task FenceRacesDelayedOriginalWithoutWritingAnyRecordPayload(bool empty,bool originalWins)
    {
        await using var d=new Device();await d.Start();var remote=new MockDav();using var dav=remote.Transport();
        await Add(d,Id,"original");
        if(!empty){Assert.Equal("applied",(await Cycle(d,dav)).Status);await d.Set("UPDATE project_context_memories SET Content='proposal'");}
        remote.DelayNextHead=true;Assert.Equal("publication-needs-reconciliation",(await Cycle(d,dav)).Status);
        await d.Set("UPDATE project_context_memories SET Content='locally edited'");
        var count=remote.Calls.Count(x=>x.Method=="PUT"&&x.Path.Contains("/records/"));
        if(originalWins)remote.Before=(method,path)=>{if(method=="PUT"&&path.EndsWith("/head.bin")){remote.Before=null;Assert.True(remote.DeliverDelayed());}return Task.CompletedTask;};
        else remote.DropNextHeadReply=true; // Fence committed; its response was lost too.
        Assert.Equal("rechecking-fence",(await Cycle(d,dav)).Status);
        Assert.Equal(count,remote.Calls.Count(x=>x.Method=="PUT"&&x.Path.Contains("/records/")));
        if(!originalWins)Assert.False(remote.DeliverDelayed());
        Assert.Equal(originalWins?"AppliedWithLocalEdits":"Abandoned",(await Cycle(d,dav)).Status);
        await using(var db=d.Db()){Assert.Null(await ProjectMemoryLocal.InspectIntentAsync(db,Space));Assert.Equal("locally edited",(await db.ProjectContextMemories.SingleAsync()).Content);}
        Assert.Equal("applied",(await Cycle(d,dav)).Status);await using var other=new Device();await other.Start();
        Assert.Equal("applied",(await Cycle(other,dav)).Status);await using var x=other.Db();Assert.Equal("locally edited",(await x.ProjectContextMemories.SingleAsync()).Content);
    }
    [Fact] public async Task DisabledDuringRecoveryTargetGetDoesNotAdvanceBaselineOrConsumeIntent()
    {
        await using var d=new Device();await d.Start();var remote=new MockDav{DropNextHeadReply=true};using var dav=remote.Transport();await Add(d,Id,"fixture");
        Assert.Equal("publication-needs-reconciliation",(await Cycle(d,dav)).Status);
        remote.Before=async(m,p)=>{if(m=="GET"&&p.Contains("/records/")){await using var db=d.Db();await ProjectMemoryLocal.SetEnabledAsync(db,Space,false);}};
        Assert.Equal("Uncertain",(await Cycle(d,dav)).Status);
        await using var after=d.Db();Assert.NotNull(await ProjectMemoryLocal.InspectIntentAsync(after,Space));
        Assert.Equal(0,await after.Database.SqlQueryRaw<int>("SELECT count(*) AS Value FROM memory_sync_baseline").SingleAsync());
        var n=remote.Calls.Count;Assert.Equal("disabled",(await Cycle(d,dav)).Status);Assert.Equal(n,remote.Calls.Count);
    }
    [Fact] public async Task StalePurePullNeverInstallsObsoleteValueOrChoice()
    {
        await using var a=new Device();await using var b=new Device();await a.Start();await b.Start();
        var remote=new MockDav();using var dav=remote.Transport();await Add(a,Id,"first");Assert.Equal("applied",(await Cycle(a,dav)).Status);
        var gets=0;
        remote.Before=async(m,p)=>{if(m=="GET"&&p.EndsWith("/head.bin")&&++gets==2){remote.Before=null;await a.Set("UPDATE project_context_memories SET Content='second'");Assert.Equal("applied",(await Cycle(a,dav)).Status);}};
        Assert.Equal("remote-changed-during-pull",(await Cycle(b,dav)).Status);
        await using(var db=b.Db())Assert.Empty(await db.ProjectContextMemories.ToListAsync());
        Assert.Equal("Abandoned",(await Cycle(b,dav)).Status);await using(var db=b.Db())Assert.Empty(await db.ProjectContextMemories.ToListAsync());
        Assert.Equal("applied",(await Cycle(b,dav)).Status);await using var after=b.Db();Assert.Equal("second",(await after.ProjectContextMemories.SingleAsync()).Content);
    }

    [Fact] public async Task LongHistoryStopsInBoundedHttpBatchesAndActuallyResumesThroughKnownBaseline()
    {
        await using var d=new Device();await d.Start();var remote=new MockDav();using var dav=remote.Transport();await Add(d,Id,"old");
        Assert.Equal("applied",(await Cycle(d,dav)).Status);
        const string dir="/dav/LLMGateway/fixture/extensions/project-memories-v1";
        byte[] A(string s)=>Encoding.UTF8.GetBytes("fixture/"+ProjectMemoryLocal.Domain+"/"+s);
        var parent=Encoding.ASCII.GetString(SyncVaultCrypto.DecryptBytes(remote.Files[dir+"/head.bin"].Bytes,FakeKey,A("head")));
        var original=remote.Files[dir+"/records/"+parent+".bin"].Bytes;
        var plain=SyncVaultCrypto.DecryptBytes(original,FakeKey,A("records/"+parent));var hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(plain));
        var dataId=parent;
        for(int n=0;n<520;n++)
        {
            var id=Guid.NewGuid().ToString("N");
            var m=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new{version=1,parent,hash,dataId,fence=true});
            remote.Files[dir+"/commits/"+id+".bin"]=(SyncVaultCrypto.EncryptBytes(m,FakeKey,A("commit/"+id)),1);parent=id;
        }
        remote.Files[dir+"/head.bin"]=(SyncVaultCrypto.EncryptBytes(Encoding.ASCII.GetBytes(parent),FakeKey,A("head")),2);
        int slices=0;for(int k=0;k<8;k++)
        {
            var n=remote.Calls.Count;var result=await Cycle(d,dav);
            Assert.True(remote.Calls.Skip(n).Count(c=>c.Method=="GET"&&c.Path.Contains("/commits/"))<=128);
            if(result.Status=="applied")break;Assert.Equal("verifying-history",result.Status);slices++;
        }
        Assert.Equal(4,slices);await using var after=d.Db();
        Assert.Equal(parent,await after.Database.SqlQueryRaw<string>("SELECT head AS Value FROM memory_sync_baseline").SingleAsync());
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task FirstAcceptedLostReplyThenForgetOnlyBackfillsAContinuousCapturedLiveRevision(bool replaced)
    {
        await using var a=new Device();await using var b=new Device();await a.Start();await b.Start();
        var remote=new MockDav{DropNextHeadReply=true};using var dav=remote.Transport();await Add(a,Id,"source");
        var captured=await a.Capture();
        Assert.Equal("publication-needs-reconciliation",(await Cycle(a,dav)).Status);Assert.Equal("applied",(await Cycle(b,dav)).Status);
        if(replaced){await a.Set("DELETE FROM project_context_memories");await Add(a,Id,"source");}
        await a.Set("UPDATE project_context_memories SET Content='unpublished edit';UPDATE project_context_memories SET IsArchived=1");
        Assert.Equal(replaced?"AppliedWithHeldRecords":"AppliedWithLocalEdits",(await Cycle(a,dav)).Status);
        await using(var db=a.Db())
        {
            var receipts=await db.Database.SqlQueryRaw<long>("SELECT rev AS Value FROM memory_sync_receipt").ToListAsync();
            if(replaced){Assert.Empty(receipts);Assert.Null((await a.Capture()).Value);return;}
            Assert.Equal(captured.Revision,Assert.Single(receipts));
            var after=await a.Capture();Assert.True(after.Value!.IsTombstone);Assert.True(after.Revision>captured.Revision);
            Assert.Equal("unpublished edit",(await db.ProjectContextMemories.SingleAsync()).Content);
        }
        Assert.Equal("applied",(await Cycle(a,dav)).Status);Assert.Equal("applied",(await Cycle(b,dav)).Status);
        await using var peer=b.Db();Assert.True((await peer.ProjectContextMemories.SingleAsync()).IsArchived);
    }
}
