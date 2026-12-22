using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LLMGateway.Tests;

public sealed class ProjectMemoryLocalTests
{
    const string P="11111111111111111111111111111111", Q="22222222222222222222222222222222", Id="aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Space="fixture";
    sealed class Device : IAsyncDisposable
    {
        internal readonly SqliteConnection Conn=new("Data Source=:memory:");
        internal GatewayDbContext Db()=>new(new DbContextOptionsBuilder<GatewayDbContext>().UseSqlite(Conn).Options);
        internal async Task Start(string parent=P)
        {
            await Conn.OpenAsync(); await using var db=Db(); await db.Database.MigrateAsync();
            db.InspirationProjects.Add(new(){Id=parent,Name="same",NormalizedFolderPath=parent});
            db.ProjectContextProjects.Add(new(){Id=parent,Name="same"});
            db.InspirationProjectContextLinks.Add(new(){InspirationProjectId=parent,ContextProjectId=parent});
            await db.SaveChangesAsync();
        }
        internal async Task<ProjectMemoryLocal.Capture> Capture(string parent=P,string space=Space)
        { await using var db=Db();return await ProjectMemoryLocal.CaptureAsync(db,space,parent,Id); }
        internal async Task<bool> Apply(ProjectMemoryWire.Entry e,long clock)
        { await using var db=Db();return await ProjectMemoryLocal.ApplyAsync(db,Space,e,clock); }
        internal async Task Set(string sql) { await using var db=Db(); await db.Database.ExecuteSqlRawAsync(sql); }
        public ValueTask DisposeAsync()=>Conn.DisposeAsync();
    }
    [Fact] public async Task TwoDevicesPreserveIdentityAndArchiveOnlyAPreviouslyAcknowledgedRecord()
    {
        await using var a=new Device(); await using var b=new Device(); await a.Start();await b.Start();
        await using(var db=a.Db()){db.ProjectContextMemories.Add(new(){Id=Id,ProjectId=P,Content="fixture",TagsJson="[]",EmbeddingJson="[123]",EmbeddingDimensions=1}); await db.SaveChangesAsync();}
        var before=await a.Capture();
        Assert.True(await b.Apply(before.Value!,(await b.Capture()).Clock));
        Assert.True(await b.Apply(before.Value!,(await b.Capture()).Clock));
        await using(var db=b.Db()){var row=Assert.Single(await db.ProjectContextMemories.ToListAsync()); Assert.Equal(Id,row.Id);Assert.Equal("[]",row.EmbeddingJson);}
        await using(var db=a.Db()) await ProjectMemoryLocal.AcknowledgeAsync(db,Space,before.Value!,before.Clock);
        await a.Set("UPDATE project_context_memories SET IsArchived=1");
        var after=await a.Capture(); Assert.True(after.Value!.IsTombstone);Assert.True(after.Revision>before.Revision);
        Assert.Null((await a.Capture(space:"other")).Value);
        Assert.True(await b.Apply(after.Value,(await b.Capture()).Clock));
        Assert.False(await b.Apply(before.Value!,(await b.Capture()).Clock));
    }

    [Fact] public async Task SameNameWrongParentScopeProtectedAndABARejectWithoutMutation()
    {
        await using var a=new Device();await using var b=new Device();await a.Start();await b.Start(Q);
        var e=new ProjectMemoryWire.Entry(Id,P,"x",[]);
        Assert.False(await b.Apply(e,(await b.Capture()).Clock));
        Assert.True(await a.Apply(e,(await a.Capture()).Clock));
        var stale=await a.Capture();
        await a.Set("UPDATE project_context_memories SET Content='y'; UPDATE project_context_memories SET Content='x';");
        await Assert.ThrowsAsync<InvalidOperationException>(()=>a.Apply(e,stale.Clock));
        Assert.False(await a.Apply(e with {Content="new"},(await a.Capture()).Clock));
        await a.Set("UPDATE project_context_memories SET TagsJson='[\"  DeVELopment-Standard \"]'");
        Assert.Null((await a.Capture()).Value);
        Assert.False(await a.Apply(e,(await a.Capture()).Clock));
        await a.Set("UPDATE project_context_memories SET TagsJson='[]', WorkspaceId='private'");
        Assert.False(await a.Apply(e,(await a.Capture()).Clock));
        await a.Set("UPDATE project_context_memories SET WorkspaceId=NULL, WorkstreamId='private'");
        Assert.False(await a.Apply(e,(await a.Capture()).Clock));
        await a.Set("UPDATE project_context_memories SET WorkstreamId=NULL, ProjectId='22222222222222222222222222222222'");
        Assert.False(await a.Apply(e,(await a.Capture()).Clock));
        await a.Set("DELETE FROM project_context_memories");Assert.Null((await a.Capture()).Value);
        Assert.False(await a.Apply(e,(await a.Capture()).Clock));
    }
}
