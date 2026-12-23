using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
namespace LlmHuddle.Infrastructure.Collaboration;
public sealed record NativeDestination(string AgentId, string Host, string Mode, string? NativeId, string WorkspacePath,
    string Status, string Detail, string? OpenUrl = null, int? DispatchedRevision = null, bool AllowWorkspaceEdits = false)
{ [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public int? RecoveryRevision {get;init;}
  /// <summary>Last thread sequence given to this agent's session. Later messages addressed to it need another turn.</summary>
  [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public long? DispatchedSequence {get;init;}
  /// <summary>Folder the agent's session runs in when it is not <see cref="WorkspacePath"/>, for example its Git worktree. A session resumes only from its own folder.</summary>
  [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? RunFolder {get;init;}
  /// <summary>Session of the same host that a new session starts as a copy of. The original session is never written to.</summary>
  [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? ForkFrom {get;init;}
  /// <summary>Where the agent runs when that is another computer, such as "devbox:~/app". Only shown, never saved.</summary>
  [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? Place {get;init;}
  [System.Text.Json.Serialization.JsonIgnore] public string SessionFolder=>RunFolder??WorkspacePath; }
public sealed record NativeDelivery(string ProjectId,string HuddleId,string AgentId,string Host,int Revision,
    string Status,string Detail,string? NativeId,DateTimeOffset? ClaimedAtUtc,DateTimeOffset? CompletedAtUtc,
    bool ReplyRecorded,string? Reply,bool ReplyTruncated,string ReceiptId,long? TargetSequence=null)
{ [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public TurnUsage? Usage {get;init;} }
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
            CREATE TABLE IF NOT EXISTS native_followup_dispatches(project TEXT NOT NULL,huddle TEXT NOT NULL,agent TEXT NOT NULL,
                revision INTEGER NOT NULL,target_sequence INTEGER NOT NULL,value TEXT NOT NULL,
                PRIMARY KEY(project,huddle,agent,revision,target_sequence));
            CREATE TABLE IF NOT EXISTS native_project_destination_versions(sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                project TEXT NOT NULL,agent TEXT NOT NULL,created_ticks INTEGER NOT NULL,value TEXT,request TEXT UNIQUE NOT NULL,fingerprint TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS native_project_destination_lookup ON native_project_destination_versions(project,agent,created_ticks,sequence);
            CREATE TABLE IF NOT EXISTS project_working_folders(project TEXT PRIMARY KEY,workspace_path TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS project_workspace_modes(project TEXT PRIMARY KEY,mode TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS waiting_prompts(request TEXT PRIMARY KEY,value TEXT);
            CREATE TABLE IF NOT EXISTS codex_progress_permissions(project TEXT NOT NULL,agent TEXT NOT NULL,folder_key TEXT NOT NULL,
                folder TEXT NOT NULL,enabled INTEGER NOT NULL,PRIMARY KEY(project,agent,folder_key));
            """+RemoteSchema; command.ExecuteNonQuery();
        EnsureFollowUpSchema(db);
        if(!OperatingSystem.IsWindows()) File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
    }

    private static void EnsureFollowUpSchema(SqliteConnection db)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = db.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(native_followup_dispatches);";
            using var reader = info.ExecuteReader();
            while (reader.Read()) columns.Add(reader.GetString(1));
        }
        if (columns.Count > 0 && (!columns.Contains("target_sequence") || columns.Count != 6))
        {
            var seqCol = columns.Contains("target_sequence") ? "target_sequence" : "event_sequence";
            using var migrate = db.CreateCommand();
            migrate.CommandText = $"""
                CREATE TABLE native_followup_dispatches_v2(
                    project TEXT NOT NULL,huddle TEXT NOT NULL,agent TEXT NOT NULL,
                    revision INTEGER NOT NULL,target_sequence INTEGER NOT NULL,value TEXT NOT NULL,
                    PRIMARY KEY(project,huddle,agent,revision,target_sequence));
                INSERT OR REPLACE INTO native_followup_dispatches_v2(project,huddle,agent,revision,target_sequence,value)
                    SELECT project,huddle,agent,revision,{seqCol},value FROM native_followup_dispatches;
                DROP TABLE native_followup_dispatches;
                ALTER TABLE native_followup_dispatches_v2 RENAME TO native_followup_dispatches;
                """;
            migrate.ExecuteNonQuery();
        }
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
    public string? Claim(string project,string huddle,string agent,int revision,NativeDestination? expected=null,long? threadSequence=null,string? runFolder=null)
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
        cmd.Parameters.AddWithValue("$v",JsonSerializer.Serialize(value with {Status="dispatching",Detail="Approved revision dispatch claimed; awaiting native host result.",DispatchedRevision=revision,DispatchedSequence=threadSequence,RunFolder=runFolder??value.RunFolder}));cmd.ExecuteNonQuery();tx.Commit();return generation;
    }
    public void Complete(string project,string huddle,string agent,int revision,string generation,string status,string detail,string? nativeId=null,string? reply=null,bool replyTruncated=false,TurnUsage? usage=null)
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
            var completed=previous with {Status=status,Detail=detail,NativeId=nativeId??value.NativeId,CompletedAtUtc=DateTimeOffset.UtcNow,Reply=reply,ReplyTruncated=reply is not null&&replyTruncated,Usage=usage};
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

    public long LastFollowUpSequence(string project, string huddle, string agent, int revision)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT coalesce(max(target_sequence), 0) FROM native_followup_dispatches WHERE project=$p AND huddle=$h AND agent=$a AND revision=$r";
        cmd.Parameters.AddWithValue("$p", project);
        cmd.Parameters.AddWithValue("$h", huddle);
        cmd.Parameters.AddWithValue("$a", agent);
        cmd.Parameters.AddWithValue("$r", revision);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>Last sequence given to this agent's session, or null for a record that predates it.</summary>
    public long? DeliveredThrough(string project, string huddle, NativeDestination destination, int revision)
    {
        var followUp = LastFollowUpSequence(project, huddle, destination.AgentId, revision);
        return destination.DispatchedSequence is { } sent ? Math.Max(sent, followUp) : followUp > 0 ? followUp : null;
    }

    public string? ClaimFollowUp(string project, string huddle, string agent, int revision, long targetSequence, NativeDestination? expected = null)
    {
        if (targetSequence <= 0) return null;
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT generation,value FROM native_destinations WHERE project=$p AND huddle=$h AND agent=$a";
        cmd.Parameters.AddWithValue("$p", project);
        cmd.Parameters.AddWithValue("$h", huddle);
        cmd.Parameters.AddWithValue("$a", agent);
        string generation;
        NativeDestination value;
        using (var r = cmd.ExecuteReader())
        {
            if (!r.Read()) return null;
            generation = r.GetString(0);
            value = JsonSerializer.Deserialize<NativeDestination>(r.GetString(1))!;
        }
        if (value.Status != "completed" || value.DispatchedRevision != revision || value.NativeId is null) return null;
        if (expected is not null && Fingerprint(project, huddle, expected) != Fingerprint(project, huddle, value)) return null;

        cmd.CommandText = "SELECT count(*) FROM native_destinations WHERE json_extract(value,'$.Status')='dispatching' AND json_extract(value,'$.Host')=$host AND json_extract(value,'$.NativeId')=$native";
        cmd.Parameters.AddWithValue("$host", value.Host);
        cmd.Parameters.AddWithValue("$native", value.NativeId);
        if (Convert.ToInt64(cmd.ExecuteScalar()) > 0) return null;

        cmd.CommandText = "SELECT coalesce(max(target_sequence), 0) FROM native_followup_dispatches WHERE project=$p AND huddle=$h AND agent=$a AND revision=$rev";
        cmd.Parameters.AddWithValue("$rev", revision);
        if (Convert.ToInt64(cmd.ExecuteScalar()) >= targetSequence) return null;

        var receiptId = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { project, huddle, agent, revision, targetSequence, generation })));
        var receipt = new NativeDelivery(project, huddle, agent, value.Host, revision, "claimed",
            $"Selective follow-up dispatch claimed for event #{targetSequence}.", value.NativeId, DateTimeOffset.UtcNow, null, false, null, false, receiptId, TargetSequence: targetSequence);

        cmd.CommandText = """
            INSERT OR IGNORE INTO native_followup_dispatches(project,huddle,agent,revision,target_sequence,value)
            VALUES($p,$h,$a,$rev,$seq,$receipt)
            """;
        cmd.Parameters.AddWithValue("$seq", targetSequence);
        cmd.Parameters.AddWithValue("$receipt", JsonSerializer.Serialize(receipt));
        if (cmd.ExecuteNonQuery() != 1) return null;

        cmd.CommandText = "UPDATE native_destinations SET value=$v WHERE project=$p AND huddle=$h AND agent=$a AND generation=$g";
        cmd.Parameters.AddWithValue("$g", generation);
        cmd.Parameters.AddWithValue("$v", JsonSerializer.Serialize(value with { Status = "dispatching", Detail = $"Selective follow-up turn running for event #{targetSequence}.", DispatchedSequence = targetSequence }));
        cmd.ExecuteNonQuery();
        tx.Commit();
        return generation;
    }

    public void CompleteFollowUp(string project, string huddle, string agent, int revision, long targetSequence, string generation,
        string status, string detail, string? nativeId = null, string? reply = null, bool replyTruncated = false, TurnUsage? usage = null)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM native_destinations WHERE project=$p AND huddle=$h AND agent=$a AND generation=$g";
        cmd.Parameters.AddWithValue("$p", project);
        cmd.Parameters.AddWithValue("$h", huddle);
        cmd.Parameters.AddWithValue("$a", agent);
        cmd.Parameters.AddWithValue("$g", generation);
        if (cmd.ExecuteScalar() is not string destJson) return;
        var value = JsonSerializer.Deserialize<NativeDestination>(destJson)!;
        if (value.DispatchedRevision != revision) return;

        cmd.CommandText = "SELECT value FROM native_followup_dispatches WHERE project=$p AND huddle=$h AND agent=$a AND revision=$rev AND target_sequence=$seq";
        cmd.Parameters.AddWithValue("$rev", revision);
        cmd.Parameters.AddWithValue("$seq", targetSequence);
        var previous = cmd.ExecuteScalar() is string receiptJson ? JsonSerializer.Deserialize<NativeDelivery>(receiptJson) : null;
        var expectedReceiptId = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { project, huddle, agent, revision, targetSequence, generation })));
        if (previous is null || previous.CompletedAtUtc is not null || previous.ReceiptId != expectedReceiptId) return;

        if (reply is not null && (status != "completed" || string.IsNullOrWhiteSpace(reply) || (nativeId ?? value.NativeId) is null)) reply = null;
        if (reply is { Length: > 8000 }) { reply = reply[..8000]; replyTruncated = true; }
        var completed = previous with
        {
            Status = status,
            Detail = detail,
            NativeId = nativeId ?? value.NativeId,
            CompletedAtUtc = DateTimeOffset.UtcNow,
            Reply = reply,
            ReplyTruncated = reply is not null && replyTruncated,
            Usage = usage,
            TargetSequence = previous.TargetSequence ?? targetSequence
        };
        var destStatus = status == "uncertain" ? "uncertain" : "completed";
        cmd.CommandText = """
            UPDATE native_followup_dispatches SET value=$receipt
            WHERE project=$p AND huddle=$h AND agent=$a AND revision=$rev AND target_sequence=$seq;
            UPDATE native_destinations SET value=$v WHERE project=$p AND huddle=$h AND agent=$a AND generation=$g;
            """;
        cmd.Parameters.AddWithValue("$receipt", JsonSerializer.Serialize(completed));
        cmd.Parameters.AddWithValue("$v", JsonSerializer.Serialize(value with { Status = destStatus, Detail = detail, NativeId = nativeId ?? value.NativeId }));
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public IReadOnlyList<NativeDelivery> History(string project,string huddle)
    {
        using var db=Open();
        var result=new List<NativeDelivery>();
        using (var follow=db.CreateCommand())
        {
            follow.CommandText="SELECT value FROM native_followup_dispatches WHERE project=$p AND huddle=$h ORDER BY revision DESC,target_sequence DESC,agent LIMIT 256";
            follow.Parameters.AddWithValue("$p",project);follow.Parameters.AddWithValue("$h",huddle);
            using var fr=follow.ExecuteReader();
            while(fr.Read())result.Add(JsonSerializer.Deserialize<NativeDelivery>(fr.GetString(0))!);
        }
        using var cmd=db.CreateCommand();cmd.CommandText="""
            SELECT r.value,d.agent,d.revision,d.status,n.value FROM native_dispatches d
            LEFT JOIN native_delivery_receipts r ON r.project=d.project AND r.huddle=d.huddle AND r.agent=d.agent AND r.revision=d.revision
            LEFT JOIN native_destinations n ON n.project=d.project AND n.huddle=d.huddle AND n.agent=d.agent
            WHERE d.project=$p AND d.huddle=$h ORDER BY d.revision DESC,d.agent LIMIT 512;
            """;
        cmd.Parameters.AddWithValue("$p",project);cmd.Parameters.AddWithValue("$h",huddle);using var reader=cmd.ExecuteReader();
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
        using var db=Open();
        var result=new List<NativeDelivery>();
        using (var cmd=db.CreateCommand())
        {
            cmd.CommandText="SELECT value FROM native_delivery_receipts WHERE json_extract(value,'$.Reply') IS NOT NULL AND json_extract(value,'$.ReplyRecorded')=0 ORDER BY rowid LIMIT 128";
            using var reader=cmd.ExecuteReader();
            while(reader.Read())result.Add(JsonSerializer.Deserialize<NativeDelivery>(reader.GetString(0))!);
        }
        using (var follow=db.CreateCommand())
        {
            follow.CommandText="SELECT value FROM native_followup_dispatches WHERE json_extract(value,'$.Reply') IS NOT NULL AND json_extract(value,'$.ReplyRecorded')=0 ORDER BY rowid LIMIT 128";
            using var reader=follow.ExecuteReader();
            while(reader.Read())result.Add(JsonSerializer.Deserialize<NativeDelivery>(reader.GetString(0))!);
        }
        return result;
    }
    public void MarkReplyRecorded(NativeDelivery delivery)
    {
        using var db=Open();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            UPDATE native_delivery_receipts SET value=json_set(value,'$.ReplyRecorded',json('true'))
            WHERE project=$p AND huddle=$h AND agent=$a AND revision=$r AND json_extract(value,'$.ReceiptId')=$id;
            UPDATE native_followup_dispatches SET value=json_set(value,'$.ReplyRecorded',json('true'))
            WHERE project=$p AND huddle=$h AND agent=$a AND revision=$r AND json_extract(value,'$.ReceiptId')=$id;
            """;
        cmd.Parameters.AddWithValue("$p",delivery.ProjectId);cmd.Parameters.AddWithValue("$h",delivery.HuddleId);cmd.Parameters.AddWithValue("$a",delivery.AgentId);cmd.Parameters.AddWithValue("$r",delivery.Revision);cmd.Parameters.AddWithValue("$id",delivery.ReceiptId);cmd.ExecuteNonQuery();
    }
    private static void ValidateRequest(string id){if(!Guid.TryParse(id,out _))throw new ArgumentException("Use a unique UUID request ID.");}
    private static string Fingerprint(string p,string h,NativeDestination d,bool useForFutureHuddles=false)=>Convert.ToHexStringLower(SHA256.HashData(useForFutureHuddles?
        JsonSerializer.SerializeToUtf8Bytes(new{p,h,d.AgentId,d.Host,d.Mode,d.NativeId,d.WorkspacePath,d.AllowWorkspaceEdits,useForFutureHuddles}):
        JsonSerializer.SerializeToUtf8Bytes(new{p,h,d.AgentId,d.Host,d.Mode,d.NativeId,d.WorkspacePath,d.AllowWorkspaceEdits})));
    /// <summary>Removes the remembered save requests of deleted threads. They name the project only through their fingerprint.</summary>
    internal static void ForgetRequests(SqliteConnection db,SqliteTransaction tx,string project,IReadOnlyList<string> huddles,bool all)
    {
        var found=new List<string>();using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT request,fingerprint,value FROM native_destination_requests";
        using(var r=cmd.ExecuteReader())while(r.Read())
        {
            var value=JsonSerializer.Deserialize<NativeDestination>(r.GetString(2))!;var mark=r.GetString(1);
            if(huddles.Concat(all?[""]:Array.Empty<string>()).Any(h=>mark==Fingerprint(project,h,value)||mark==Fingerprint(project,h,value,true)))found.Add(r.GetString(0));
        }
        cmd.CommandText="DELETE FROM native_destination_requests WHERE request=$r";var request=cmd.Parameters.Add("$r",SqliteType.Text);
        foreach(var id in found){request.Value=id;cmd.ExecuteNonQuery();}
    }
    private SqliteConnection Open(){var db=new SqliteConnection(_connection);try{db.Open();return db;}catch{db.Dispose();throw;}}
}
