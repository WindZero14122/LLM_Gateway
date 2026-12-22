using System.Text;
using LLMGateway.Core;
using LLMGateway.Core.Sync;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LLMGateway.Tests;

public sealed partial class ProjectMemoryLocalTests
{
    sealed class TestOnlyProtector : IReversibleSecretProtector
    { public string Protect(string input)=>input; public string Unprotect(string input)=>input; }
    sealed class FullDevice : IAsyncDisposable
    {
        readonly string root=Path.Combine(AppContext.BaseDirectory,"memory-integration-tests",Guid.NewGuid().ToString("N"));
        LocalAppDataDirectoryProvider Dirs =>new("Fixture",root);
        internal WebDavSyncCoordinator Service=>new(new SqliteSyncRepository(Dirs),Dirs,new TestOnlyProtector());
        internal GatewayDbContext Open()=>new(new DbContextOptionsBuilder<GatewayDbContext>().UseSqlite(
            new SqliteConnectionStringBuilder{DataSource=Dirs.GetFilePath("gateway.db"),Pooling=false}.ToString()).Options);
        internal async Task Init()
        {
            var repo=new SqliteGatewayConfigurationRepository(Dirs);await repo.InitializeAsync();
            // Existing installations have a pre-extension serialized scope, not an opt-in grant.
            await repo.SetAppSettingAsync("Sync.WebDav.ScopeOptions","{\"SyncConfiguration\":true,\"SyncSettings\":true,\"SyncProjects\":true,\"SyncInspirations\":true,\"SyncApiKeys\":false}");
            await using var db=Open();db.InspirationProjects.Add(new(){Id=P,Name="local project",NormalizedFolderPath=P});
            db.ProjectContextProjects.Add(new(){Id=P,Name="local project"});
            db.InspirationProjectContextLinks.Add(new(){InspirationProjectId=P,ContextProjectId=P});await db.SaveChangesAsync();
        }
        internal Task<SyncCycleResult> Run(WebDavSyncTransport dav)=>Service.ExecuteSyncAsync(dav,"fixture","fixture-only-passphrase",new(SyncConfiguration:false,SyncSettings:false,SyncProjects:false,SyncInspirations:false));
        public ValueTask DisposeAsync(){SqliteConnection.ClearAllPools();if(Directory.Exists(root))Directory.Delete(root,true);return ValueTask.CompletedTask;}
    }
    [Fact] public async Task ProductionCoordinatorRequiresPerAccountOptInPreservesV1AndResolvesExactUiConflictAfterRestart()
    {
        await using var a=new FullDevice();await using var b=new FullDevice();await a.Init();await b.Init();
        var remote=new MockDav();using var dav=remote.Transport();var space=ProjectMemoryLocal.SpaceKey(dav,"fixture");
        var other=WebDavSyncTransport.GetSelectedLocalSpaceKey("https://fixture.invalid/dav","other","fixture")!;
        Assert.False(await a.Service.GetProjectMemoryScopeAsync(space));
        await using(var db=a.Open()){db.ProjectContextMemories.Add(new(){Id=Id,ProjectId=P,Content="private synthetic note",CreatedAtUtc=DateTime.UnixEpoch});await db.SaveChangesAsync();}
        var previous=await a.Run(dav);Assert.True(previous.Succeeded,previous.ErrorMessage);
        Assert.DoesNotContain(remote.Calls,c=>c.Path.Contains(ProjectMemoryLocal.Domain));
        await a.Service.SetProjectMemoryScopeAsync(space,true);Assert.True(await a.Service.GetProjectMemoryScopeAsync(space));
        Assert.False(await a.Service.GetProjectMemoryScopeAsync(other));
        var published=await a.Run(dav);Assert.True(published.Succeeded,published.ErrorMessage);Assert.NotNull(published.ProjectMemoryNotice);
        const string prefix="/dav/LLMGateway/fixture/";var ext=remote.Files[prefix+ProjectMemoryLocal.Domain+"/head.bin"];
        // Legacy peer writes a new v1 commit + head, unaware of the sibling extension.
        var vault=System.Text.Json.JsonSerializer.Deserialize<VaultHeader>(remote.Files[prefix+"vault.json"].Bytes)!;
        var key=SyncVaultCrypto.UnlockDataKey(vault,"fixture-only-passphrase");
        var before=Encoding.UTF8.GetString(SyncVaultCrypto.DecryptBytes(remote.Files[prefix+"head.bin"].Bytes,key));
        var plain=SyncVaultCrypto.DecryptBytes(remote.Files[prefix+"commits/"+before+".bin"].Bytes,key,Encoding.UTF8.GetBytes(before));
        Assert.DoesNotContain("private synthetic note",Encoding.UTF8.GetString(plain));
        var legacy=Guid.NewGuid().ToString("N");remote.Files[prefix+"commits/"+legacy+".bin"]=(SyncVaultCrypto.EncryptBytes(plain,key,Encoding.UTF8.GetBytes(legacy)),1);
        remote.Files[prefix+"head.bin"]=(SyncVaultCrypto.EncryptBytes(Encoding.ASCII.GetBytes(legacy),key),remote.Files[prefix+"head.bin"].Revision+1);
        var start=remote.Calls.Count;Assert.True((await b.Run(dav)).Succeeded);Assert.DoesNotContain(remote.Calls.Skip(start),c=>c.Path.Contains(ProjectMemoryLocal.Domain));
        Assert.Equal(ext,remote.Files[prefix+ProjectMemoryLocal.Domain+"/head.bin"]);
        await b.Service.SetProjectMemoryScopeAsync(space,true);var imported=await b.Run(dav);Assert.True(imported.Succeeded,imported.ErrorMessage);
        await using(var db=b.Open()){var note=Assert.Single(await db.ProjectContextMemories.ToListAsync());Assert.Equal(Id,note.Id);note.Content="changed on B";await db.SaveChangesAsync();}
        await using(var db=a.Open()){var note=await db.ProjectContextMemories.SingleAsync();note.Content="changed on A";await db.SaveChangesAsync();}
        Assert.True((await a.Run(dav)).Succeeded);var conflicted=await b.Run(dav);Assert.False(conflicted.Succeeded);Assert.Equal(1,conflicted.ConflictsCount);
        var ui=Assert.Single(await b.Service.GetProjectMemoryConflictsAsync(space));Assert.True(ui.MayKeepLocal&&ui.MayUseRemote);
        Assert.Empty(await b.Service.GetProjectMemoryConflictsAsync(other));
        Assert.False(await b.Service.ResolveProjectMemoryConflictAsync(other,ui.Handle,true));Assert.True(await b.Service.ResolveProjectMemoryConflictAsync(space,ui.Handle,true));
        var resolved=await b.Run(dav);Assert.True(resolved.Succeeded,resolved.ErrorMessage);Assert.True((await a.Run(dav)).Succeeded);
        await using(var db=a.Open())Assert.Equal("changed on B",(await db.ProjectContextMemories.SingleAsync()).Content);
        await a.Service.SetProjectMemoryScopeAsync(space,false);start=remote.Calls.Count;Assert.True((await a.Run(dav)).Succeeded);
        Assert.DoesNotContain(remote.Calls.Skip(start),c=>c.Path.Contains(ProjectMemoryLocal.Domain));
    }
}
