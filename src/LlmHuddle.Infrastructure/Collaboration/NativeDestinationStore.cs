using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
namespace LlmHuddle.Infrastructure.Collaboration;
public sealed record NativeDestination(string AgentId, string Host, string Mode, string? NativeId, string WorkspacePath,
    string Status, string Detail, string? OpenUrl = null, int? DispatchedRevision = null, bool AllowWorkspaceEdits = false)
{ [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public int? RecoveryRevision {get;init;} }
public sealed record NativeDelivery(string ProjectId,string HuddleId,string AgentId,string Host,int Revision,
    string Status,string Detail,string? NativeId,DateTimeOffset? ClaimedAtUtc,DateTimeOffset? CompletedAtUtc,
    bool ReplyRecorded,string? Reply,bool ReplyTruncated,string ReceiptId);
/// <summary>Workspace-local selections and fenced, at-most-once attempt receipts. No native transcript is copied.</summary>
public sealed partial class NativeDestinationStore
{
    private readonly string _connection;
    public NativeDestinationStore(string path,TimeProvider? clock=null,IReadOnlyList<LlmHuddle.Core.Configuration.CodexProgressGrant>? configuredProgress=null)
    {
        _configuredProgress=configuredProgress??[];
        _defaultClock=clock??TimeProvider.System;
        path = Path.GetFullPath(path); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connection = new SqliteConnectionStringBuilder { DataSource=path, Pooling=false, DefaultTimeout=5 }.ToString();
        using var db=Open(); using var command=db.CreateCommand(); command.CommandText="""
            CREATE TABLE IF NOT EXISTS native_destinations(project TEXT NOT NULL,huddle TEXT NOT NULL,agent TEXT NOT NULL,
                value TEXT NOT NULL,generation TEXT NOT NULL,PRIMARY KEY(project,huddle,agent));
            CREATE TABLE IF NOT EXISTS native_destination_requests(request TEXT PRIMARY KEY,fingerprint TEXT NOT NULL,value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS native_dispatches(project TEXT NOT NULL,huddle TEXT NOT NULL,agent TEXT NOT NULL,
                revision INTEGER NOT NULL,generation TEXT NOT NULL,status TEXT NOT NULL,PRIMARY KEY(project,huddle,agent,revision));
            CREATE TABLE IF NOT EXISTS native_delivery_receipts(project TEXT NOT NULL,huddle TEXT NOT NULL,agent TEXT NOT NULL,
                revision INTEGER NOT NULL,generation TEXT NOT NULL,value TEXT NOT NULL,PRIMARY KEY(project,huddle,agent,revision));
            CREATE TABLE IF NOT EXISTS native_project_destination_versions(sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                project TEXT NOT NULL,agent TEXT NOT NULL,created_ticks INTEGER NOT NULL,value TEXT,request TEXT UNIQUE NOT NULL,fingerprint TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS native_project_destination_lookup ON native_project_destination_versions(project,agent,created_ticks,sequence);
            CREATE TABLE IF NOT EXISTS project_working_folders(project TEXT PRIMARY KEY,workspace_path TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS codex_progress_permissions(project TEXT NOT NULL,agent TEXT NOT NULL,folder_key TEXT NOT NULL,
                folder TEXT NOT NULL,enabled INTEGER NOT NULL,PRIMARY KEY(project,agent,folder_key));
            """; command.ExecuteNonQuery();
        if(!OperatingSystem.IsWindows()) File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
    }
    public IReadOnlyList<NativeDestination> List(string project,string huddle)
    {
        using var db=Open(); using var cmd=db.CreateCommand();cmd.CommandText="SELECT value FROM native_destinations WHERE project=$p AND huddle=$h ORDER BY agent";
        cmd.Parameters.AddWithValue("$p",project);cmd.Parameters.AddWithValue("$h",huddle);using var r=cmd.ExecuteReader();var items=new List<NativeDestination>();
        while(r.Read())items.Add(JsonSerializer.Deserialize<NativeDestination>(r.GetString(0))!);return items;
    }
    public NativeDestination? Replay(string project,string huddle,NativeDestination proposed,string requestId,bool useForFutureHuddles=false)
    {
        ValidateRequest(requestId); using var db=Open(); using var cmd=db.CreateCommand();cmd.CommandText="SELECT fingerprint,value FROM native_destination_requests WHERE request=$r";
        cmd.Parameters.AddWithValue("$r",requestId);using var r=cmd.ExecuteReader();if(!r.Read())return null;
        if(r.GetString(0)!=Fingerprint(project,huddle,proposed,useForFutureHuddles))throw new InvalidOperationException("Request ID was already used for different destination terms.");
        return JsonSerializer.Deserialize<NativeDestination>(r.GetString(1))!;
    }
    public NativeDestination Save(string project,string huddle,NativeDestination proposed,string requestId,bool useForFutureHuddles=false,Action? validateBeforeCommit=null)
    {
        ValidateRequest(requestId);using var db=Open();using var tx=db.BeginTransaction(deferred:false);
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT fingerprint,value FROM native_destination_requests WHERE request=$r";cmd.Parameters.AddWithValue("$r",requestId);
        using(var r=cmd.ExecuteReader())if(r.Read())
        {
            if(r.GetString(0)!=Fingerprint(project,huddle,proposed,useForFutureHuddles))throw new InvalidOperationException("Request ID was already used for different destination terms.");
            return JsonSerializer.Deserialize<NativeDestination>(r.GetString(1))!;
        }
        cmd.CommandText="SELECT count(*) FROM native_dispatches WHERE project=$p AND huddle=$h AND agent=$a";
        cmd.Parameters.AddWithValue("$p",project);cmd.Parameters.AddWithValue("$h",huddle);cmd.Parameters.AddWithValue("$a",proposed.AgentId);
        if(Convert.ToInt64(cmd.ExecuteScalar())>0)throw new InvalidOperationException("A dispatch has already been attempted for this destination; retain its audited binding.");
        var value=JsonSerializer.Serialize(proposed);cmd.CommandText="""
            INSERT INTO native_destinations(project,huddle,agent,value,generation) VALUES($p,$h,$a,$v,$g)
            ON CONFLICT(project,huddle,agent) DO UPDATE SET value=$v,generation=$g;
            INSERT INTO native_destination_requests(request,fingerprint,value) VALUES($r,$f,$v);
            """;
        cmd.Parameters.AddWithValue("$v",value);cmd.Parameters.AddWithValue("$g",Guid.NewGuid().ToString("N"));cmd.Parameters.AddWithValue("$f",Fingerprint(project,huddle,proposed,useForFutureHuddles));cmd.ExecuteNonQuery();
        if(useForFutureHuddles)AppendProjectDefault(db,tx,project,proposed.AgentId,proposed,requestId,Fingerprint(project,huddle,proposed,true));
        validateBeforeCommit?.Invoke();
        tx.Commit();return proposed;
    }
    public IReadOnlyList<(string Project,string Huddle)> Pending(int offset=0)
    {
        using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT DISTINCT project,huddle FROM native_destinations WHERE json_extract(value,'$.Status')<>'dispatching' ORDER BY project,huddle LIMIT 256 OFFSET ($offset % max(1,(SELECT count(*) FROM (SELECT DISTINCT project,huddle FROM native_destinations WHERE json_extract(value,'$.Status')<>'dispatching'))))";
        cmd.Parameters.AddWithValue("$offset",Math.Max(0,offset));
        using var r=cmd.ExecuteReader();var result=new List<(string,string)>();while(r.Read())result.Add((r.GetString(0),r.GetString(1)));return result;
    }
    public string? Claim(string project,string huddle,string agent,int revision,NativeDestination? expected=null)
    {
        using var db=Open();using var tx=db.BeginTransaction(deferred:false);using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT generation,value FROM native_destinations WHERE project=$p AND huddle=$h AND agent=$a";
        cmd.Parameters.AddWithValue("$p",project);cmd.Parameters.AddWithValue("$h",huddle);cmd.Parameters.AddWithValue("$a",agent);
        string generation;NativeDestination value;using(var r=cmd.ExecuteReader()){if(!r.Read())return null;generation=r.GetString(0);value=JsonSerializer.Deserialize<NativeDestination>(r.GetString(1))!;}
        if(value.Status=="dispatching")return null;
        if(value.NativeId is not null)
        {
            cmd.CommandText="SELECT count(*) FROM native_destinations WHERE json_extract(value,'$.Status')='dispatching' AND json_extract(value,'$.Host')=$host AND json_extract(value,'$.NativeId')=$native";
            cmd.Parameters.AddWithValue("$host",value.Host);cmd.Parameters.AddWithValue("$native",value.NativeId);
            if(Convert.ToInt64(cmd.ExecuteScalar())>0)return null;
        }
        if(expected is not null && Fingerprint(project,huddle,expected)!=Fingerprint(project,huddle,value))return null;
        cmd.CommandText="INSERT OR IGNORE INTO native_dispatches(project,huddle,agent,revision,generation,status) VALUES($p,$h,$a,$rev,$g,'claimed')";
        cmd.Parameters.AddWithValue("$rev",revision);cmd.Parameters.AddWithValue("$g",generation);if(cmd.ExecuteNonQuery()!=1)return null;
        var receiptId=Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {project,huddle,agent,revision,generation})));
        var receipt=new NativeDelivery(project,huddle,agent,value.Host,revision,"claimed","Native dispatch claimed; no reply observed.",value.NativeId,DateTimeOffset.UtcNow,null,false,null,false,receiptId);
        cmd.CommandText="INSERT INTO native_delivery_receipts(project,huddle,agent,revision,generation,value) VALUES($p,$h,$a,$rev,$g,$receipt)";
        cmd.Parameters.AddWithValue("$receipt",JsonSerializer.Serialize(receipt));cmd.ExecuteNonQuery();
        cmd.CommandText="UPDATE native_destinations SET value=$v WHERE project=$p AND huddle=$h AND agent=$a AND generation=$g";
        cmd.Parameters.AddWithValue("$v",JsonSerializer.Serialize(value with {Status="dispatching",Detail="Approved revision dispatch claimed; awaiting native host result.",DispatchedRevision=revision}));cmd.ExecuteNonQuery();tx.Commit();return generation;
    }
    public void Complete(string project,string huddle,string agent,int revision,string generation,string status,string detail,string? nativeId=null,string? reply=null,bool replyTruncated=false)
    {
        using var db=Open();using var tx=db.BeginTransaction(deferred:false);using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT value FROM native_destinations WHERE project=$p AND huddle=$h AND agent=$a AND generation=$g";
        cmd.Parameters.AddWithValue("$p",project);cmd.Parameters.AddWithValue("$h",huddle);cmd.Parameters.AddWithValue("$a",agent);cmd.Parameters.AddWithValue("$g",generation);
        if(cmd.ExecuteScalar() is not string json)return;
        var value=JsonSerializer.Deserialize<NativeDestination>(json)!;
        if(value.DispatchedRevision!=revision)return;
        cmd.CommandText="SELECT value FROM native_delivery_receipts WHERE project=$p AND huddle=$h AND agent=$a AND revision=$rev AND generation=$g";
        cmd.Parameters.AddWithValue("$rev",revision);
        var previous=cmd.ExecuteScalar() is string receiptJson?JsonSerializer.Deserialize<NativeDelivery>(receiptJson):null;
        if(previous is not null && previous.CompletedAtUtc is not null)return;
        if(reply is not null && (status!="completed"||string.IsNullOrWhiteSpace(reply)||nativeId is null))reply=null;
        if(reply is {Length:>8000}){reply=reply[..8000];replyTruncated=true;}
        if(previous is not null)
        {
            var completed=previous with {Status=status,Detail=detail,NativeId=nativeId??value.NativeId,CompletedAtUtc=DateTimeOffset.UtcNow,Reply=reply,ReplyTruncated=reply is not null&&replyTruncated};
            cmd.CommandText="UPDATE native_delivery_receipts SET value=$receipt WHERE project=$p AND huddle=$h AND agent=$a AND revision=$rev AND generation=$g";
            cmd.Parameters.AddWithValue("$receipt",JsonSerializer.Serialize(completed));cmd.ExecuteNonQuery();
        }
        cmd.CommandText="""
            UPDATE native_dispatches SET status=$s WHERE project=$p AND huddle=$h AND agent=$a AND revision=$rev AND generation=$g;
            UPDATE native_destinations SET value=$v WHERE project=$p AND huddle=$h AND agent=$a AND generation=$g;
            """;
        cmd.Parameters.AddWithValue("$s",status);
        cmd.Parameters.AddWithValue("$v",JsonSerializer.Serialize(value with {Status=status,Detail=detail,NativeId=nativeId??value.NativeId,DispatchedRevision=revision}));cmd.ExecuteNonQuery();tx.Commit();
    }
    public IReadOnlyList<NativeDelivery> History(string project,string huddle)
    {
        using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="""
            SELECT r.value,d.agent,d.revision,d.status,n.value FROM native_dispatches d
            LEFT JOIN native_delivery_receipts r ON r.project=d.project AND r.huddle=d.huddle AND r.agent=d.agent AND r.revision=d.revision
            LEFT JOIN native_destinations n ON n.project=d.project AND n.huddle=d.huddle AND n.agent=d.agent
            WHERE d.project=$p AND d.huddle=$h ORDER BY d.revision DESC,d.agent LIMIT 512;
            """;
        cmd.Parameters.AddWithValue("$p",project);cmd.Parameters.AddWithValue("$h",huddle);using var reader=cmd.ExecuteReader();var result=new List<NativeDelivery>();
        while(reader.Read())
        {
            if(!reader.IsDBNull(0)){result.Add(JsonSerializer.Deserialize<NativeDelivery>(reader.GetString(0))!);continue;}
            var old=reader.IsDBNull(4)?null:JsonSerializer.Deserialize<NativeDestination>(reader.GetString(4));
            result.Add(new(project,huddle,reader.GetString(1),old?.Host??"unknown",reader.GetInt32(2),reader.GetString(3),
                "Legacy dispatch receipt; reply and timing were not captured.",old?.NativeId,null,null,false,null,false,""));
        }
        return result;
    }
    public IReadOnlyList<NativeDelivery> UnrecordedReplies()
    {
        using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT value FROM native_delivery_receipts WHERE json_extract(value,'$.Reply') IS NOT NULL AND json_extract(value,'$.ReplyRecorded')=0 ORDER BY rowid LIMIT 128";
        using var reader=cmd.ExecuteReader();var result=new List<NativeDelivery>();while(reader.Read())result.Add(JsonSerializer.Deserialize<NativeDelivery>(reader.GetString(0))!);return result;
    }
    public void MarkReplyRecorded(NativeDelivery delivery)
    {
        using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="UPDATE native_delivery_receipts SET value=json_set(value,'$.ReplyRecorded',json('true')) WHERE project=$p AND huddle=$h AND agent=$a AND revision=$r AND json_extract(value,'$.ReceiptId')=$id";
        cmd.Parameters.AddWithValue("$p",delivery.ProjectId);cmd.Parameters.AddWithValue("$h",delivery.HuddleId);cmd.Parameters.AddWithValue("$a",delivery.AgentId);cmd.Parameters.AddWithValue("$r",delivery.Revision);cmd.Parameters.AddWithValue("$id",delivery.ReceiptId);cmd.ExecuteNonQuery();
    }
    private static void ValidateRequest(string id){if(!Guid.TryParse(id,out _))throw new ArgumentException("Use a unique UUID request ID.");}
    private static string Fingerprint(string p,string h,NativeDestination d,bool useForFutureHuddles=false)=>Convert.ToHexStringLower(SHA256.HashData(useForFutureHuddles?
        JsonSerializer.SerializeToUtf8Bytes(new{p,h,d.AgentId,d.Host,d.Mode,d.NativeId,d.WorkspacePath,d.AllowWorkspaceEdits,useForFutureHuddles}):
        JsonSerializer.SerializeToUtf8Bytes(new{p,h,d.AgentId,d.Host,d.Mode,d.NativeId,d.WorkspacePath,d.AllowWorkspaceEdits})));
    private SqliteConnection Open(){var db=new SqliteConnection(_connection);try{db.Open();return db;}catch{db.Dispose();throw;}}
}
