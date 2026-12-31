using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Infrastructure.Collaboration;

public sealed record ProjectPlanningConnection(string ConnectionId,string ProjectId,string AgentId,string Host,string WorkspacePath,
    bool Enabled,string Generation,string Status,string Detail,string? NativeId,DateTimeOffset? LastHeartbeatUtc,DateTimeOffset UpdatedAtUtc)
{public bool Ready {get;init;}public bool HostAlive {get;init;}public bool RequiresProjectBoundHost {get;init;}}
public sealed record ProjectPlanningTurn(string ConnectionId,string HuddleId,int Revision,long EventSequence,string Claim,string Status,string Detail,DateTimeOffset StartedAtUtc,DateTimeOffset? CompletedAtUtc)
{ [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public TurnUsage? Usage {get;init;} }

/// <summary>Owner planning opt-in and fenced delivery metadata, never work authorization or a native transcript.</summary>
public sealed class ProjectPlanningConnectionStore
{
    private readonly string _connection;private readonly TimeProvider _clock;
    public ProjectPlanningConnectionStore(string path,TimeProvider? clock=null)
    {
        path=Path.GetFullPath(path);Directory.CreateDirectory(Path.GetDirectoryName(path)!);_clock=clock??TimeProvider.System;
        _connection=new SqliteConnectionStringBuilder{DataSource=path,Pooling=false,DefaultTimeout=5}.ToString();
        using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="""
            CREATE TABLE IF NOT EXISTS project_planning_connections(id TEXT PRIMARY KEY,project TEXT NOT NULL,agent TEXT NOT NULL,value TEXT NOT NULL,UNIQUE(project,agent));
            CREATE TABLE IF NOT EXISTS project_planning_native_chats(connection TEXT PRIMARY KEY,generation TEXT NOT NULL,claim TEXT NOT NULL,state TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS project_planning_creation_prompts(connection TEXT PRIMARY KEY,generation TEXT NOT NULL,claim TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS project_planning_turns(connection TEXT NOT NULL,generation TEXT NOT NULL,huddle TEXT NOT NULL,revision INTEGER NOT NULL,event INTEGER NOT NULL,claim TEXT UNIQUE NOT NULL,value TEXT NOT NULL,PRIMARY KEY(connection,huddle,revision,event));
            """;cmd.ExecuteNonQuery();if(!OperatingSystem.IsWindows())File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
    }
    public IReadOnlyList<ProjectPlanningConnection> List(string projectId)=>ReadAll().Where(c=>c.ProjectId==projectId).Select(Present).ToArray();
    public IReadOnlyList<ProjectPlanningConnection> ListEnabled(string agentId,string host)=>ReadAll().Where(c=>c.Enabled&&c.AgentId==agentId&&c.Host==host).Take(128).Select(Present).ToArray();
    public IReadOnlyList<ProjectPlanningConnection> ListActive(string host)=>ReadAll().Where(c=>c.Enabled&&c.Host==host).Take(128).Select(Present).ToArray();
    public ProjectPlanningConnection? Find(string connectionId){using var db=Open();var c=FindRaw(db,null,connectionId);return c is null?null:Present(c);}
    public ProjectPlanningConnection Set(string project,string agent,string host,string workspace,bool enabled,bool onlyIfMissing=false)=>Transaction((db,tx)=>
    {
        using var lookup=Command(db,tx,"SELECT value FROM project_planning_connections WHERE project=$p AND agent=$a",("$p",project),("$a",agent));
        var old=lookup.ExecuteScalar() is string json?JsonSerializer.Deserialize<ProjectPlanningConnection>(json):null;
        workspace=Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        // Antigravity's command was installed after the project was made. Nothing has answered through the old route yet.
        var moved=enabled&&host=="agy"&&old is {Host:"antigravity",NativeId:null,LastHeartbeatUtc:null};
        if(old is not null&&(old.Host!=host&&!moved||!old.WorkspacePath.Equals(workspace,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)))
            throw new InvalidOperationException("Existing planning connection is bound to another host or node workspace; no native chat will be reused under a changed binding.");
        if(old is not null&&!moved&&(onlyIfMissing||old.Enabled==enabled))return Present(old);
        using var count=Command(db,tx,"SELECT count(*) FROM project_planning_connections WHERE json_extract(value,'$.Enabled')=1");
        if(enabled&&Convert.ToInt64(count.ExecuteScalar())>=128)throw new InvalidOperationException("Native planning connection limit reached.");
        var value=new ProjectPlanningConnection(old?.ConnectionId??Guid.NewGuid().ToString("N"),project,agent,host,workspace,enabled,Guid.NewGuid().ToString("N"),
            enabled?(old?.Status=="uncertain"?"uncertain":"waiting"):"disconnected",enabled?"Text-only planning enabled; awaiting the configured native host. No work permission granted.":"Planning disconnected; no future host calls authorized.",old?.NativeId,null,_clock.GetUtcNow())
        { RequiresProjectBoundHost=moved?false:old?.RequiresProjectBoundHost??(onlyIfMissing&&enabled&&host=="antigravity") };
        Save(db,tx,value);return Present(value);
    });
    public bool Heartbeat(string id,string generation,string status,string detail)=>Transaction((db,tx)=>
    {
        var c=FindRaw(db,tx,id);if(!Current(c,generation))return false;
        if(status.Length>32||detail.Length>512)throw new ArgumentException("Bounded connection health required.");
        Save(db,tx,c! with {Status=c!.Status=="uncertain"&&c.NativeId is null?"uncertain":status,Detail=c.Status=="uncertain"&&c.NativeId is null?c.Detail:detail,LastHeartbeatUtc=_clock.GetUtcNow(),UpdatedAtUtc=_clock.GetUtcNow()});return true;
    });
    public string? ClaimNativeChat(string id,string generation)=>Transaction((db,tx)=>
    {
        var c=FindRaw(db,tx,id);if(!Current(c,generation)||c!.NativeId is not null)return null;
        var claim=Guid.NewGuid().ToString("N");using var cmd=Command(db,tx,"INSERT OR IGNORE INTO project_planning_native_chats VALUES($id,$g,$claim,'claimed')",("$id",id),("$g",generation),("$claim",claim));
        if(cmd.ExecuteNonQuery()!=1)return null;
        using var correlation=Command(db,tx,"INSERT OR REPLACE INTO project_planning_creation_prompts VALUES($id,$g,$claim)",("$id",id),("$g",generation),("$claim",claim));correlation.ExecuteNonQuery();
        Save(db,tx,c with {Status="creating",Detail="Native planning chat creation claimed; completion is not yet confirmed.",UpdatedAtUtc=_clock.GetUtcNow()});return claim;
    });
    public bool CompleteNativeChat(string id,string generation,string claim,string? nativeId,bool confirmed)=>Transaction((db,tx)=>
    {
        var c=FindRaw(db,tx,id);if(!Current(c,generation))return false;
        if(confirmed){if(!Guid.TryParse(nativeId,out var uuid))throw new ArgumentException("A confirmed native conversation UUID is required.");nativeId=uuid.ToString("D");}
        using var cmd=Command(db,tx,"UPDATE project_planning_native_chats SET state=$s WHERE connection=$id AND generation=$g AND claim=$claim AND state='claimed'",("$s",confirmed?"completed":"uncertain"),("$id",id),("$g",generation),("$claim",claim));
        if(cmd.ExecuteNonQuery()!=1)return false;
        Save(db,tx,c! with {NativeId=confirmed?nativeId:null,Status=confirmed?"connected":"uncertain",Detail=confirmed?"Dedicated native planning chat confirmed; this grants no work permission.":"Native chat creation outcome is uncertain; no automatic recreation will occur.",UpdatedAtUtc=_clock.GetUtcNow()});return true;
    });
    public bool ReleaseNativeChatBeforeSend(string id,string generation,string claim)=>Transaction((db,tx)=>
    {
        using var cmd=Command(db,tx,"DELETE FROM project_planning_native_chats WHERE connection=$id AND generation=$g AND claim=$claim AND state='claimed'",("$id",id),("$g",generation),("$claim",claim));
        return cmd.ExecuteNonQuery()==1;
    });
    public string? PendingNativeChatRecoveryClaim(string id,string generation)
    {
        using var db=Open();var c=FindRaw(db,null,id);
        if(!Current(c,generation)||c!.Host!="antigravity"||c.NativeId is not null)return null;
        using var cmd=Command(db,null,"SELECT claim FROM project_planning_native_chats WHERE connection=$id AND generation=$g AND state IN ('claimed','uncertain')",("$id",id),("$g",generation));
        return cmd.ExecuteScalar() as string;
    }
    public bool NativeChatUsesCorrelation(string id,string generation,string claim)
    {
        using var db=Open();using var cmd=Command(db,null,"SELECT count(*) FROM project_planning_creation_prompts WHERE connection=$id AND generation=$g AND claim=$claim",("$id",id),("$g",generation),("$claim",claim));return Convert.ToInt64(cmd.ExecuteScalar())==1;
    }
    public bool RecoverNativeChat(string id,string generation,string claim,string nativeId)=>Transaction((db,tx)=>
    {
        if(!Guid.TryParseExact(nativeId,"D",out var uuid)&&!Guid.TryParseExact(nativeId,"N",out uuid))throw new ArgumentException("A confirmed native conversation UUID is required.");
        var c=FindRaw(db,tx,id);
        if(!Current(c,generation)||c!.Host!="antigravity"||c.NativeId is not null)return false;
        using var cmd=Command(db,tx,"UPDATE project_planning_native_chats SET state='completed' WHERE connection=$id AND generation=$g AND claim=$claim AND state IN ('claimed','uncertain')",("$id",id),("$g",generation),("$claim",claim));
        if(cmd.ExecuteNonQuery()!=1)return false;
        Save(db,tx,c with {NativeId=uuid.ToString("D"),Status="connected",Detail="Dedicated native planning chat confirmed from its scoped host event and delivery receipt; no new chat was created.",UpdatedAtUtc=_clock.GetUtcNow()});return true;
    });
    public bool ApplyIfCurrent(string id,string generation,Action action)=>Transaction((db,tx)=>
    {if(!Current(FindRaw(db,tx,id),generation))return false;action();return true;});
    public string? TryClaimTurn(string id,string generation,string huddleId,int revision,long eventSequence)=>Transaction((db,tx)=>
    {
        var c=FindRaw(db,tx,id);if(!Current(c,generation)||revision<1)return null;
        using var count=Command(db,tx,"SELECT count(*) FROM project_planning_turns WHERE connection=$id AND (huddle=$h OR (generation=$g AND json_extract(value,'$.Status')='running'))",("$id",id),("$h",huddleId),("$g",generation));
        // Twelve total native calls per participant/huddle, and one outstanding call per project connection.
        using var busy=Command(db,tx,"SELECT count(*) FROM project_planning_turns WHERE connection=$id AND generation=$g AND json_extract(value,'$.Status')='running'",("$id",id),("$g",generation));
        if(Convert.ToInt64(count.ExecuteScalar())>=12||Convert.ToInt64(busy.ExecuteScalar())>0)return null;
        var claim=Guid.NewGuid().ToString("N");var turn=new ProjectPlanningTurn(id,huddleId,revision,eventSequence,claim,"running","Native text-only planning call claimed.",_clock.GetUtcNow(),null);
        using var cmd=Command(db,tx,"INSERT OR IGNORE INTO project_planning_turns VALUES($id,$g,$h,$rev,$event,$claim,$v)",("$id",id),("$g",generation),("$h",huddleId),("$rev",revision),("$event",eventSequence),("$claim",claim),("$v",JsonSerializer.Serialize(turn)));
        if(cmd.ExecuteNonQuery()!=1)return null;Save(db,tx,c! with {Status="running",Detail=turn.Detail,UpdatedAtUtc=_clock.GetUtcNow()});return claim;
    });
    public bool CompleteTurn(string id,string generation,string claim,string status,string detail,TurnUsage? usage=null)=>Transaction((db,tx)=>
    {
        var c=FindRaw(db,tx,id);if(!Current(c,generation))return false;
        using var lookup=Command(db,tx,"SELECT value FROM project_planning_turns WHERE connection=$id AND generation=$g AND claim=$claim",("$id",id),("$g",generation),("$claim",claim));
        if(lookup.ExecuteScalar() is not string json)return false;var turn=JsonSerializer.Deserialize<ProjectPlanningTurn>(json)!;if(turn.CompletedAtUtc is not null)return false;
        using var cmd=Command(db,tx,"UPDATE project_planning_turns SET value=$v WHERE claim=$claim",("$v",JsonSerializer.Serialize(turn with {Status=status,Detail=detail,CompletedAtUtc=_clock.GetUtcNow(),Usage=usage})),("$claim",claim));cmd.ExecuteNonQuery();
        Save(db,tx,c! with {Status=status=="failed"?"failed":"idle",Detail=detail,UpdatedAtUtc=_clock.GetUtcNow()});return true;
    });
    /// <summary>Token use of planning turns, for one thread or for the whole project.</summary>
    public IReadOnlyList<AgentUsage> Usage(string project,string? huddle)
    {using var db=Open();using var cmd=Command(db,null,"",("$p",project),("$h",(object?)huddle??DBNull.Value));
        return AgentUsage.Sum(cmd,"SELECT c.agent,t.value FROM project_planning_turns t JOIN project_planning_connections c ON c.id=t.connection WHERE c.project=$p AND ($h IS NULL OR t.huddle=$h)");}
    public IReadOnlyList<ProjectPlanningTurn> Turns(string id)
    {using var db=Open();using var cmd=Command(db,null,"SELECT value FROM project_planning_turns WHERE connection=$id ORDER BY rowid DESC LIMIT 128",("$id",id));using var r=cmd.ExecuteReader();var result=new List<ProjectPlanningTurn>();while(r.Read())result.Add(JsonSerializer.Deserialize<ProjectPlanningTurn>(r.GetString(0))!);return result;}
    private ProjectPlanningConnection Present(ProjectPlanningConnection c)
    {var alive=c.Enabled&&c.LastHeartbeatUtc is {} last&&last>=_clock.GetUtcNow().AddSeconds(-75);var ready=alive&&c.Status is "idle" or "connected" or "running";
        return c with {HostAlive=alive,Ready=ready,Status=c.Enabled&&!alive&&c.Status is "idle" or "connected" or "running"?"offline":c.Status};}
    private IReadOnlyList<ProjectPlanningConnection> ReadAll()
    {using var db=Open();using var cmd=Command(db,null,"SELECT value FROM project_planning_connections ORDER BY project,agent");using var r=cmd.ExecuteReader();var list=new List<ProjectPlanningConnection>();while(r.Read())list.Add(JsonSerializer.Deserialize<ProjectPlanningConnection>(r.GetString(0))!);return list;}
    private static bool Current(ProjectPlanningConnection? c,string generation)=>c is {Enabled:true}&&c.Generation==generation;
    private static ProjectPlanningConnection? FindRaw(SqliteConnection db,SqliteTransaction? tx,string id)
    {using var cmd=Command(db,tx,"SELECT value FROM project_planning_connections WHERE id=$id",("$id",id));return cmd.ExecuteScalar() is string json?JsonSerializer.Deserialize<ProjectPlanningConnection>(json):null;}
    private static void Save(SqliteConnection db,SqliteTransaction tx,ProjectPlanningConnection c)
    {using var cmd=Command(db,tx,"INSERT INTO project_planning_connections VALUES($id,$p,$a,$v) ON CONFLICT(id) DO UPDATE SET value=$v",("$id",c.ConnectionId),("$p",c.ProjectId),("$a",c.AgentId),("$v",JsonSerializer.Serialize(c)));cmd.ExecuteNonQuery();}
    private T Transaction<T>(Func<SqliteConnection,SqliteTransaction,T> work){using var db=Open();using var tx=db.BeginTransaction(deferred:false);var result=work(db,tx);tx.Commit();return result;}
    private SqliteConnection Open(){var db=new SqliteConnection(_connection);try{db.Open();return db;}catch{db.Dispose();throw;}}
    private static SqliteCommand Command(SqliteConnection db,SqliteTransaction? tx,string sql,params (string,object)[] values)
    {var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText=sql;foreach(var(key,value)in values)cmd.Parameters.AddWithValue(key,value);return cmd;}
}
