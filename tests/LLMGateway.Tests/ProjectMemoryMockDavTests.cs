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
        internal bool DropNextHeadReply;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            var path=req.RequestUri!.AbsolutePath;var method=req.Method.Method;Calls.Add((method,path));
            if(Before!=null)await Before(method,path);
            var exists=Files.TryGetValue(path,out var o);string etag=$"\"{o.Revision}\"";
            if(method=="MKCOL")return new(HttpStatusCode.Created);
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
}
