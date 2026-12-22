using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LLMGateway.Tests;

public sealed class ProjectMemoryLocalTests
{
    const string P="11111111111111111111111111111111", Q="22222222222222222222222222222222", Id="aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    static readonly string Space=SqliteSyncRepository.GetLocalSpaceKey("https://fixture.invalid/dav\nuser","fixture");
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
        internal async Task<ProjectMemoryLocal.Capture> Capture(string parent=P,string? space=null)
        { await using var db=Db();return await ProjectMemoryLocal.CaptureAsync(db,space??Space,parent,Id); }
        internal string? Base;
        internal async Task<bool> Apply(ProjectMemoryWire.Entry e,long clock)
                {
            await using var db=Db();
            var head=Guid.NewGuid().ToString("N");
            var b=new ProjectMemoryLocal.Batch(Base,head,head,clock,[e]);
            if((await ProjectMemoryLocal.PrepareAsync(db,Space,b)).Status!=ProjectMemoryLocal.PrepareResult.Ready) return false;
            if(!await ProjectMemoryLocal.FinalizeAsync(db,Space,b,head)) return false;
            Base=head;return true;
        }
        internal async Task Set(string sql) { await using var db=Db(); await db.Database.ExecuteSqlRawAsync(sql); }
        public ValueTask DisposeAsync()=>Conn.DisposeAsync();
    }
    [Fact] public async Task TwoDevicesPreserveIdentityAndArchiveOnlyAPreviouslyAcknowledgedRecord()
    {
        await using var a=new Device(); await using var b=new Device(); await a.Start();await b.Start();
        await using(var db=a.Db()){db.ProjectContextMemories.Add(new(){Id=Id,ProjectId=P,CreatedAtUtc=DateTime.UnixEpoch,Content="fixture",TagsJson="[]",EmbeddingJson="[123]",EmbeddingDimensions=1}); await db.SaveChangesAsync();}
        var before=await a.Capture();
        Assert.True(await b.Apply(before.Value!,(await b.Capture()).Clock));
        Assert.True(await b.Apply(before.Value!,(await b.Capture()).Clock));
        await using(var db=b.Db()){var row=Assert.Single(await db.ProjectContextMemories.ToListAsync()); Assert.Equal(Id,row.Id);Assert.Equal(DateTime.UnixEpoch.Ticks,row.CreatedAtUtc.Ticks);Assert.Equal("[]",row.EmbeddingJson);}
        Assert.True(await a.Apply(before.Value!, before.Clock));
        await a.Set("UPDATE project_context_memories SET EmbeddingJson='[456]', UpdatedAtUtc=CURRENT_TIMESTAMP");
        Assert.Equal(before.Revision,(await a.Capture()).Revision);
        await a.Set("UPDATE project_context_memories SET IsArchived=1");
        var archivedRevision=(await a.Capture()).Revision;
        await a.Set("UPDATE project_context_memories SET EmbeddingJson='[]', EmbeddingDimensions=0, UpdatedAtUtc=CURRENT_TIMESTAMP");
        Assert.Equal(archivedRevision,(await a.Capture()).Revision);
        var after=await a.Capture(); Assert.True(after.Value!.IsTombstone);Assert.True(after.Revision>before.Revision);
        Assert.Null((await a.Capture(space:SqliteSyncRepository.GetLocalSpaceKey("https://fixture.invalid/dav\nuser2","fixture"))).Value);
        Assert.True(await b.Apply(after.Value,(await b.Capture()).Clock));
        Assert.False(await b.Apply(before.Value!,(await b.Capture()).Clock));
    }

    [Fact] public async Task SameNameWrongParentScopeProtectedAndABARejectWithoutMutation()
    {
        await using var a=new Device();await using var b=new Device();await a.Start();await b.Start(Q);
        var e=new ProjectMemoryWire.Entry(Id,P,"x",[],DateTime.UnixEpoch.Ticks);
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
    [Fact] public async Task BatchDecisionIsExactAcrossRestartAndFailureNeverPartiallyChangesRows()
    {
        await using var a=new Device();await a.Start();
        const string second="bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var old=new ProjectMemoryWire.Entry(Id,P,"base",[],DateTime.UnixEpoch.Ticks);
        Assert.True(await a.Apply(old,(await a.Capture()).Clock));
        await a.Set("UPDATE project_context_memories SET Content='local edit'");
        var observed=Guid.NewGuid().ToString("N");
        var remote=old with {Content="cloud edit"};
        var first=old with {Id=second,Content="second"};
        var b=new ProjectMemoryLocal.Batch(a.Base,observed,observed,(await a.Capture()).Clock,[first,remote]);
        ProjectMemoryLocal.Choice choice;
        await using(var db=a.Db())
        {
            var preparation=await ProjectMemoryLocal.PrepareAsync(db,Space,b);
            Assert.Equal(ProjectMemoryLocal.PrepareResult.Conflict,preparation.Status);choice=Assert.Single(preparation.Conflicts);
            Assert.Single(await db.ProjectContextMemories.AsNoTracking().ToListAsync());
            Assert.False(await ProjectMemoryLocal.ChooseRemoteAsync(db,choice with {Head=Guid.NewGuid().ToString("N")}));
            Assert.True(await ProjectMemoryLocal.ChooseRemoteAsync(db,choice));
        }
        await using(var db=a.Db())
        {
            var differentHead=Guid.NewGuid().ToString("N");
            var stale=await ProjectMemoryLocal.PrepareAsync(db,Space,b with {ObservedHead=differentHead,Target=differentHead});
            Assert.Equal(ProjectMemoryLocal.PrepareResult.Conflict,stale.Status);
            Assert.Equal(ProjectMemoryLocal.PrepareResult.Ready,(await ProjectMemoryLocal.PrepareAsync(db,Space,b)).Status);
        }
        await using(var db=a.Db())
        {
            Assert.False(await ProjectMemoryLocal.FinalizeAsync(db,Space,b,Guid.NewGuid().ToString("N")));
            Assert.Single(await db.ProjectContextMemories.AsNoTracking().ToListAsync());
            Assert.True(await ProjectMemoryLocal.FinalizeAsync(db,Space,b,observed));
            Assert.Equal(2,await db.ProjectContextMemories.CountAsync());
            Assert.Equal("cloud edit",(await db.ProjectContextMemories.AsNoTracking().SingleAsync(x=>x.Id==Id)).Content);
        }
    }

    [Fact] public async Task LocalABABetweenPrepareAndFinalizationLeavesAllRowsAndReceiptUntouched()
    {
        await using var d=new Device();await d.Start();
        var e=new ProjectMemoryWire.Entry(Id,P,"base",[],DateTime.UnixEpoch.Ticks);
        var head=Guid.NewGuid().ToString("N");var clock=(await d.Capture()).Clock;
        var b=new ProjectMemoryLocal.Batch(null,head,head,clock,[e]);
        await using(var db=d.Db())Assert.Equal(ProjectMemoryLocal.PrepareResult.Ready,(await ProjectMemoryLocal.PrepareAsync(db,Space,b)).Status);
        await d.Set("UPDATE project_context_projects SET IsArchived=1;UPDATE project_context_projects SET IsArchived=0");
        await using(var db=d.Db())
        {
            Assert.False(await ProjectMemoryLocal.FinalizeAsync(db,Space,b,head));
            Assert.Empty(await db.ProjectContextMemories.AsNoTracking().ToListAsync());
            Assert.Equal(0,await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM memory_sync_baseline").SingleAsync());
            Assert.Equal(1,await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM memory_sync_pending").SingleAsync());
        }
    }
}
