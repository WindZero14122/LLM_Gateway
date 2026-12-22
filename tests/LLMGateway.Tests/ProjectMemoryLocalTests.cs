using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LLMGateway.Tests;

public sealed partial class ProjectMemoryLocalTests
{
    const string P="11111111111111111111111111111111", Q="22222222222222222222222222222222", Id="aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    static readonly string Space=WebDavSyncTransport.GetSelectedMemorySpaceKey("https://fixture.invalid/dav","user","fixture")!;
    static Task<(ProjectMemoryLocal.PrepareResult Status,IReadOnlyList<ProjectMemoryLocal.Choice> Conflicts)> Prep(GatewayDbContext db,ProjectMemoryLocal.Batch b)
    {
        var h=b.ObservedHead==null ? new ProjectMemoryLocal.History(Space,null,[]) : new(Space,b.ObservedHead,[new(b.ObservedHead,b.ObservedHead==b.Base?null:b.Base)]);
        return ProjectMemoryLocal.PrepareAsync(db,Space,b,h);
    }
    sealed class Device(string connection="Data Source=:memory:") : IAsyncDisposable
    {
        internal readonly SqliteConnection Conn=new(connection);
        internal GatewayDbContext Db()=>new(new DbContextOptionsBuilder<GatewayDbContext>().UseSqlite(Conn).Options);
        internal async Task Start(string parent=P,bool enabled=true)
        {
            await Conn.OpenAsync(); await using var db=Db(); await db.Database.MigrateAsync();
            db.InspirationProjects.Add(new(){Id=parent,Name="same",NormalizedFolderPath=parent});
            db.ProjectContextProjects.Add(new(){Id=parent,Name="same"});
            db.InspirationProjectContextLinks.Add(new(){InspirationProjectId=parent,ContextProjectId=parent}); if(enabled) await ProjectMemoryLocal.SetEnabledAsync(db,Space,true);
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
            if((await Prep(db,b)).Status!=ProjectMemoryLocal.PrepareResult.Ready) return false;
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
        Assert.True(await b.Apply(e,(await b.Capture()).Clock));
        await using(var held=b.Db()){Assert.Empty(await held.ProjectContextMemories.ToListAsync());Assert.Equal(1,await held.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM memory_sync_hold").SingleAsync());}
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
            var preparation=await Prep(db,b);
            Assert.Equal(ProjectMemoryLocal.PrepareResult.Conflict,preparation.Status);choice=Assert.Single(preparation.Conflicts);
            Assert.Single(await db.ProjectContextMemories.AsNoTracking().ToListAsync());
            Assert.False(await ProjectMemoryLocal.ChooseRemoteAsync(db,choice with {Head=Guid.NewGuid().ToString("N")}));
            Assert.True(await ProjectMemoryLocal.ChooseRemoteAsync(db,choice));
        }
        await using(var db=a.Db())
        {
            var differentHead=Guid.NewGuid().ToString("N");
            var stale=await Prep(db,b with {ObservedHead=differentHead,Target=differentHead});
            Assert.Equal(ProjectMemoryLocal.PrepareResult.Conflict,stale.Status);
            Assert.Equal(ProjectMemoryLocal.PrepareResult.Ready,(await Prep(db,b)).Status);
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
        await using(var db=d.Db())Assert.Equal(ProjectMemoryLocal.PrepareResult.Ready,(await Prep(db,b)).Status);
        await d.Set("UPDATE project_context_projects SET IsArchived=1;UPDATE project_context_projects SET IsArchived=0");
        await using(var db=d.Db())
        {
            Assert.False(await ProjectMemoryLocal.FinalizeAsync(db,Space,b,head));
            Assert.Empty(await db.ProjectContextMemories.AsNoTracking().ToListAsync());
            Assert.Equal(0,await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM memory_sync_baseline").SingleAsync());
            Assert.Equal(1,await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM memory_sync_pending").SingleAsync());
        }
    }
    [Fact] public async Task AcceptedCASLostResponseThenLocalABARecoversWithoutStaleWriteOrLosingRevision()
    {
        await using var d=new Device();await d.Start(); var e=new ProjectMemoryWire.Entry(Id,P,"v1",[],DateTime.UnixEpoch.Ticks);
        Assert.True(await d.Apply(e,(await d.Capture()).Clock));
        await d.Set("UPDATE project_context_memories SET Content='published'");
        var captured=await d.Capture();var desired=captured.Value!;var head=Guid.NewGuid().ToString("N");
        var b=new ProjectMemoryLocal.Batch(d.Base,d.Base,head,captured.Clock,[desired]);
        await using(var db=d.Db())
        {
            Assert.Equal(ProjectMemoryLocal.PrepareResult.Ready,(await Prep(db,b)).Status);
            var pending=(await ProjectMemoryLocal.InspectIntentAsync(db,Space))!;
            Assert.True(await ProjectMemoryLocal.BeginHeadWriteAsync(db,Space,pending.Digest));
            Assert.False(await ProjectMemoryLocal.BeginHeadWriteAsync(db,Space,pending.Digest));
            Assert.False(await ProjectMemoryLocal.AbandonUnsentAsync(db,Space,pending.Digest));
        }
        // Server accepted the conditional head write and its response was lost; local edit then ABA.
        await d.Set("UPDATE project_context_memories SET Content='subsequent';UPDATE project_context_memories SET Content='published'");
        await using(var recovered=d.Db())
        {
            var history=new ProjectMemoryLocal.History(Space,head,[new(head,d.Base)]);
            Assert.Equal(ProjectMemoryLocal.Recovery.Uncertain,await ProjectMemoryLocal.RecoverAsync(recovered,Space,history,[e]));
            Assert.Equal(ProjectMemoryLocal.Recovery.AppliedWithLocalEdits,await ProjectMemoryLocal.RecoverAsync(recovered,Space,history,[desired]));
            Assert.Null(await ProjectMemoryLocal.InspectIntentAsync(recovered,Space));Assert.Equal("published",(await recovered.ProjectContextMemories.SingleAsync()).Content);
            Assert.Equal(captured.Revision,await recovered.Database.SqlQueryRaw<long>("SELECT rev AS Value FROM memory_sync_receipt").SingleAsync());
            Assert.Equal(ProjectMemoryLocal.DirtyAfterPublish,await recovered.Database.SqlQueryRaw<int>("SELECT reason AS Value FROM memory_sync_hold").SingleAsync());
        }
        Assert.True((await d.Capture()).Revision>captured.Revision);
    }

    [Fact] public async Task RejectedCasOnlyAbandonsWithPositiveFenceAndCanRetry()
    {
        await using var d=new Device();await d.Start();var e=new ProjectMemoryWire.Entry(Id,P,"v1",[],DateTime.UnixEpoch.Ticks);
        Assert.True(await d.Apply(e,(await d.Capture()).Clock));
        var expected=d.Base!;var losing=Guid.NewGuid().ToString("N");var winner=Guid.NewGuid().ToString("N");
        var b=new ProjectMemoryLocal.Batch(expected,expected,losing,(await d.Capture()).Clock,[e]);
        await using(var db=d.Db())
        {
            Assert.Equal(ProjectMemoryLocal.PrepareResult.Ready,(await Prep(db,b)).Status);
            Assert.True(await ProjectMemoryLocal.BeginHeadWriteAsync(db,Space,(await ProjectMemoryLocal.InspectIntentAsync(db,Space))!.Digest));
        }
        await using(var db=d.Db())
        {
            Assert.Equal(ProjectMemoryLocal.Recovery.Uncertain,await ProjectMemoryLocal.RecoverAsync(db,Space,new(Space,expected,[new(expected,null)]),null));
            Assert.Equal(ProjectMemoryLocal.Recovery.Uncertain,await ProjectMemoryLocal.RecoverAsync(db,Space,new(Space,null,[]),null));
            Assert.Equal(ProjectMemoryLocal.Recovery.Abandoned,await ProjectMemoryLocal.RecoverAsync(db,Space,new(Space,winner,[new(winner,expected)]),null));
            Assert.Null(await ProjectMemoryLocal.InspectIntentAsync(db,Space));
            var newPlan=b with {ObservedHead=winner,Target=winner};
            Assert.Equal(ProjectMemoryLocal.PrepareResult.Ready,(await Prep(db,newPlan)).Status);
            Assert.True(await ProjectMemoryLocal.FinalizeAsync(db,Space,newPlan,winner));
        }
    }

    [Fact] public async Task MissingParentAndUnseenTombstoneDoNotBlockOtherEntriesOrCreatePhantoms()
    {
        await using var d=new Device();await d.Start();
        var live=new ProjectMemoryWire.Entry(Id,P,"v1",[],DateTime.UnixEpoch.Ticks);
        var held=live with {Id="bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",ProjectId=Q};var tomb=live with {Id="cccccccccccccccccccccccccccccccc",Content=null,CreatedUtcTicks=null};
        var head=Guid.NewGuid().ToString("N");var b=new ProjectMemoryLocal.Batch(null,head,head,(await d.Capture()).Clock,[live,held,tomb]);
        await using(var db=d.Db())
        {
            Assert.Equal(ProjectMemoryLocal.PrepareResult.Ready,(await Prep(db,b)).Status);
            Assert.True(await ProjectMemoryLocal.FinalizeAsync(db,Space,b,head));
            Assert.Equal(Id,(await db.ProjectContextMemories.SingleAsync()).Id);
            Assert.Equal(2,await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM memory_sync_hold").SingleAsync());
        }
        await d.Set("UPDATE project_context_memories SET Content='unpublished newer text';UPDATE project_context_memories SET IsArchived=1");
        var changed=await d.Capture();Assert.True(changed.Value!.IsTombstone);
    }
    [Fact] public async Task ColdFileReopenPreservesBothIncomingAndLocalChangesAsAnExplicitConflict()
    {
        var file=Path.Combine(AppContext.BaseDirectory,"memory-recovery-"+Guid.NewGuid().ToString("N")+".sqlite");
        var cs=new SqliteConnectionStringBuilder{DataSource=file,Pooling=false}.ToString();
        try
        {
            var original=new ProjectMemoryWire.Entry(Id,P,"base",[],DateTime.UnixEpoch.Ticks);
            var remote=original with {Content="incoming"};
            var head=Guid.NewGuid().ToString("N");
            await using(var first=new Device(cs))
            {
                await first.Start();Assert.True(await first.Apply(original,(await first.Capture()).Clock));
                var b=new ProjectMemoryLocal.Batch(first.Base,head,head,(await first.Capture()).Clock,[remote]);
                await using(var db=first.Db())Assert.Equal(ProjectMemoryLocal.PrepareResult.Ready,(await Prep(db,b)).Status);
                await first.Set("UPDATE project_context_memories SET Content='local after prepare'");
            }
            await using(var reopened=new Device(cs))
            {
                await reopened.Conn.OpenAsync();await using var db=reopened.Db();
                var prior=(await ProjectMemoryLocal.InspectIntentAsync(db,Space))!.Base;
                var h=new ProjectMemoryLocal.History(Space,head,[new(head,prior)]);
                Assert.Equal(ProjectMemoryLocal.Recovery.AppliedWithHeldRecords,await ProjectMemoryLocal.RecoverAsync(db,Space,h,[remote]));
                Assert.Equal("local after prepare",(await db.ProjectContextMemories.AsNoTracking().SingleAsync()).Content);
                var b=new ProjectMemoryLocal.Batch(head,head,head,(await reopened.Capture()).Clock,[remote]);
                var conflict=await Prep(db,b);
                Assert.Equal(ProjectMemoryLocal.PrepareResult.Conflict,conflict.Status);
                Assert.True(await ProjectMemoryLocal.ChooseRemoteAsync(db,Assert.Single(conflict.Conflicts)));
                Assert.Equal(ProjectMemoryLocal.PrepareResult.Ready,(await Prep(db,b)).Status);
                Assert.True(await ProjectMemoryLocal.FinalizeAsync(db,Space,b,head));
                Assert.Equal("incoming",(await db.ProjectContextMemories.AsNoTracking().SingleAsync()).Content);
            }
        }
        finally {File.Delete(file);}
    }
    [Fact] public async Task AncientObservedTargetCannotRollBackwardAcrossKnownBaseline()
    {
        await using var d=new Device();await d.Start();
        var e=new ProjectMemoryWire.Entry(Id,P,"old",[],DateTime.UnixEpoch.Ticks);Assert.True(await d.Apply(e,(await d.Capture()).Clock));
        var a=d.Base!;var newer=e with {Content="newer"};Assert.True(await d.Apply(newer,(await d.Capture()).Clock));var b=d.Base!;var c=Guid.NewGuid().ToString("N");
        await using var db=d.Db();var plan=new ProjectMemoryLocal.Batch(b,a,a,(await d.Capture()).Clock,[e]);
        var history=new ProjectMemoryLocal.History(Space,c,[new(c,b),new(b,a),new(a,null)]);
        await Assert.ThrowsAsync<InvalidDataException>(()=>ProjectMemoryLocal.PrepareAsync(db,Space,plan,history));
        await Assert.ThrowsAsync<InvalidDataException>(()=>ProjectMemoryLocal.PrepareAsync(db,Space,plan,new(Space,a,[new(a,null)])));
        // Simulate an old pre-fix journal that admitted B→A.
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO memory_sync_pending VALUES({Space},{"old"},{a},{b},{a},{plan.Clock},1,0)");
        Assert.Equal(ProjectMemoryLocal.Recovery.Uncertain,await ProjectMemoryLocal.RecoverAsync(db,Space,history,[e]));
        Assert.Equal(b,await db.Database.SqlQueryRaw<string>("SELECT head AS Value FROM memory_sync_baseline").SingleAsync());
        Assert.Equal("newer",(await db.ProjectContextMemories.SingleAsync()).Content);
    }
    [Fact] public async Task NeverMaterializedUnknownParentIsStickyAcrossLaterRemoteRemapping()
    {
        await using var d=new Device();await d.Start(Q);
        var e=new ProjectMemoryWire.Entry(Id,P,"held",[],DateTime.UnixEpoch.Ticks);
        Assert.True(await d.Apply(e,(await d.Capture()).Clock));
        Assert.False(await d.Apply(e with {ProjectId=Q},(await d.Capture(Q)).Clock));
        await using var db=d.Db();Assert.Empty(await db.ProjectContextMemories.ToListAsync());
        Assert.Equal(P,await db.Database.SqlQueryRaw<string>("SELECT parent AS Value FROM memory_sync_hold").SingleAsync());
        Assert.Equal(P,await db.Database.SqlQueryRaw<string>("SELECT parent AS Value FROM memory_sync_owner").SingleAsync());
    }
}
