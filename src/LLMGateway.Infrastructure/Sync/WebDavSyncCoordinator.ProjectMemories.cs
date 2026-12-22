using LLMGateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Sync;

// Public UI contract contains no note IDs, text, tags, fingerprints or parent paths.
public sealed record WebDavMemoryChoice(string Handle,bool MayKeepLocal,bool MayUseRemote);

public sealed partial class WebDavSyncCoordinator
{
    private GatewayDbContext MemoryDb() => new(new DbContextOptionsBuilder<GatewayDbContext>().UseSqlite(
        new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder {DataSource=_dataDirectories.GetFilePath("gateway.db")}.ToString()).Options);
    public async Task<bool> GetProjectMemoryScopeAsync(string space,CancellationToken ct=default)
    {await using var db=MemoryDb();return await ProjectMemoryLocal.EnabledAsync(db,space,ct);}
    // Changes to authorization must NOT wait for an active network sync to finish.
    public async Task SetProjectMemoryScopeAsync(string space,bool enabled,CancellationToken ct=default)
    {await using var db=MemoryDb();await ProjectMemoryLocal.SetEnabledAsync(db,space,enabled,ct);}
    public async Task<IReadOnlyList<WebDavMemoryChoice>> GetProjectMemoryConflictsAsync(string space,CancellationToken ct=default)
    {await using var db=MemoryDb();return await ProjectMemoryLocal.ListUiAsync(db,space,ct);}
    public async Task<bool> ResolveProjectMemoryConflictAsync(string space,string handle,bool keepLocal,CancellationToken ct=default)
    {
        if(!await _syncLock.WaitAsync(0,ct))return false;
        try {await using var db=MemoryDb();return await ProjectMemoryLocal.ChooseUiAsync(db,space,handle,keepLocal,ct);}
        finally {_syncLock.Release();}
    }

    private async Task<SyncCycleResult> FinishProjectMemoriesAsync(string? commit,int conflicts,bool prefsApplied,
        GatewayDbContext context,WebDavSyncTransport transport,string vault,byte[] key,CancellationToken ct)
    {
        SyncCycleResult Done(string? message=null)=>new(true,commit,conflicts,null){PortablePreferencesApplied=prefsApplied,ProjectMemoryNotice=message};
        SyncCycleResult Pending(string message,int n=0)=>new(false,commit,conflicts+n,message){PortablePreferencesApplied=prefsApplied};
        try
        {
            var cycle=await ProjectMemoryLocal.RunTransportAsync(context,transport,vault,key,ct);
            if(cycle.Status=="applied" || cycle.Status=="Applied")
            {
                var space=ProjectMemoryLocal.SpaceKey(transport,vault);
                var held=await context.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM memory_sync_hold WHERE space={space} AND reason IN ({ProjectMemoryLocal.WaitingParent},{ProjectMemoryLocal.Diverged})").SingleAsync(ct);
                if(held>0)return Done($"已同步能安全应用的记忆；另有 {held} 条保留待处理，未覆盖本机内容。");
            }
            return cycle.Status switch
            {
                "disabled" or "empty" => Done(),
                "applied" or "Applied" => Done("普通项目记忆已同步。"),
                "AppliedWithLocalEdits" => Pending("项目记忆的上次提交已确认；较新的本机修改仍保留，需再次同步。"),
                "AppliedWithHeldRecords" => Pending("部分项目记忆暂未应用，已保留；请核对项目归属或处理冲突后再次同步。"),
                "Conflict" => Pending("项目记忆发生冲突。请在当前账号的冲突列表中选择后，再次同步。",cycle.Choices.Count),
                "Ineligible" or "identity-collision" => Pending("项目记忆的归属或保护范围不匹配，已停止应用。"),
                "verifying-history" => Pending("正在分批核对项目记忆历史。已保存进度，下次同步会继续。"),
                "Abandoned" or "rechecking-fence" or "retry" or "remote-changed-during-pull" or "publication-needs-reconciliation" or "Uncertain" =>
                    Pending("项目记忆的版本或连接发生变化，进度已保留。请再次同步。"),
                _ => Pending("项目记忆未同步；普通同步步骤已完成，本机记忆未被强制覆盖。")
            };
        }
        catch(Exception ex) when(ex is not OperationCanceledException)
        {return Pending("无法安全核对或传输项目记忆。请检查连接、同步空间或客户端版本后重试。");}
    }
}

internal static partial class ProjectMemoryLocal
{
    sealed record UiDecision(string Handle,string Id,string Parent,string Base,string Head,long Clock,long Rev,string Local,string Remote,int Allowed);
    static IQueryable<UiDecision> UiRows(GatewayDbContext db,string space)=>db.Database.SqlQuery<UiDecision>($"""
        SELECT d.proof AS Handle,d.id AS Id,d.parent AS Parent,d.base AS Base,d.head AS Head,d.clock AS Clock,
               d.rev AS Rev,d.local_fp AS Local,d.remote_fp AS Remote,d.allowed AS Allowed
        FROM memory_sync_decision d JOIN memory_sync_scope s ON s.space=d.space AND s.enabled=1
        JOIN memory_sync_clock c ON c.singleton=1 AND c.rev=d.clock
        WHERE d.space={space} AND d.approved=0 AND d.base=COALESCE((SELECT head FROM memory_sync_baseline WHERE space=d.space),'')
        """);
    internal static async Task<IReadOnlyList<WebDavMemoryChoice>> ListUiAsync(GatewayDbContext db,string space,CancellationToken ct)
    {
        CheckSpace(space);var rows=await UiRows(db,space).OrderBy(d=>d.Handle).ToListAsync(ct);
        return rows.Select(d=>new WebDavMemoryChoice(d.Handle,d.Allowed!=(int)AllowedChoice.RemoteOnly,d.Allowed!=(int)AllowedChoice.LocalOnly)).ToArray();
    }
    internal static async Task<bool> ChooseUiAsync(GatewayDbContext db,string space,string handle,bool local,CancellationToken ct)
    {
        CheckSpace(space);var d=await UiRows(db,space).SingleOrDefaultAsync(d=>d.Handle==handle,ct);
        if(d==null || !Enum.IsDefined((AllowedChoice)d.Allowed))return false;
        var choice=new Choice(space,d.Parent,d.Id,d.Base,d.Head,d.Clock,d.Rev,d.Local,d.Remote,(AllowedChoice)d.Allowed);
        return Proof(choice)==handle && await ChooseAsync(db,choice,local,ct);
    }
}
