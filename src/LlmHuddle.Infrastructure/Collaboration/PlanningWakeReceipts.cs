using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Infrastructure.Collaboration;

public sealed record PlanningWakeReceipt(string HuddleId,string AgentId,int Revision,string RequestId,string Mode,string Status,DateTimeOffset UpdatedAtUtc);
public sealed record PlanningWakeClaim(PlanningWakeReceipt Receipt,string Lease,bool Acquired);

public sealed partial class PlanningHuddleStore
{
    internal static void WakeSchema(SqliteConnection db,SqliteTransaction tx)
    {
        using var cmd=Command(db,tx,"""
            CREATE TABLE IF NOT EXISTS planning_wake_receipts(huddle TEXT NOT NULL,agent TEXT NOT NULL,request TEXT NOT NULL,
            revision INTEGER NOT NULL,mode TEXT NOT NULL,lease TEXT NOT NULL,payload TEXT NOT NULL,
            PRIMARY KEY(huddle,agent,request));
            """);cmd.ExecuteNonQuery();
    }
    public PlanningWakeClaim ClaimWake(string agentId,string huddleId,int revision,string requestId,string mode)
    {
        agentId=Agent(agentId);Text(requestId,256);
        if(mode is not ("antigravity" or "text" or "antigravity-approved"))throw new ArgumentException("Choose a native planning delivery mode.");
        return Transaction((db,tx)=>
        {
            var huddle=Participant(db,tx,agentId,huddleId);Revision(huddle,revision);
            if(mode=="antigravity-approved"){if(!huddle.WorkAuthorized)throw new InvalidOperationException("This exact revision is no longer approved.");}
            else RequirePlanning(huddle);
            WakeSchema(db,tx);
            using var lookup=Command(db,tx,"SELECT revision,mode,lease,payload FROM planning_wake_receipts WHERE huddle=$h AND agent=$a AND request=$r",("$h",huddleId),("$a",agentId),("$r",requestId));
            using(var r=lookup.ExecuteReader())if(r.Read())
            {
                if(r.GetInt32(0)!=revision||r.GetString(1)!=mode)throw new InvalidOperationException("Delivery request terms changed.");
                return new PlanningWakeClaim(JsonSerializer.Deserialize<PlanningWakeReceipt>(r.GetString(3))!,"",false);
            }
            using var count=Command(db,tx,"SELECT count(*) FROM planning_wake_receipts WHERE huddle=$h AND agent=$a",("$h",huddleId),("$a",agentId));
            if(Convert.ToInt64(count.ExecuteScalar())>=128)throw new InvalidOperationException("Delivery receipt limit reached.");
            var receipt=new PlanningWakeReceipt(huddleId,agentId,revision,requestId,mode,"attempted",_clock.GetUtcNow());var lease=NewId();
            using var insert=Command(db,tx,"INSERT INTO planning_wake_receipts VALUES($h,$a,$r,$v,$m,$l,$p)",("$h",huddleId),("$a",agentId),("$r",requestId),("$v",revision),("$m",mode),("$l",lease),("$p",JsonSerializer.Serialize(receipt)));insert.ExecuteNonQuery();
            return new PlanningWakeClaim(receipt,lease,true);
        });
    }
    public PlanningWakeReceipt CompleteWake(string agentId,string huddleId,int revision,string requestId,string mode,string lease,string status)
    {
        agentId=Agent(agentId);Text(requestId,256);Text(lease,64);
        if(status is not ("accepted" or "failed" or "uncertain"))throw new ArgumentException("Choose an observed delivery outcome.");
        return Transaction((db,tx)=>
        {
            _=Participant(db,tx,agentId,huddleId);WakeSchema(db,tx);
            using var lookup=Command(db,tx,"SELECT payload FROM planning_wake_receipts WHERE huddle=$h AND agent=$a AND request=$r AND revision=$v AND mode=$m AND lease=$l",("$h",huddleId),("$a",agentId),("$r",requestId),("$v",revision),("$m",mode),("$l",lease));
            if(lookup.ExecuteScalar() is not string json)throw new UnauthorizedAccessException("Delivery lease does not match.");
            var previous=JsonSerializer.Deserialize<PlanningWakeReceipt>(json)!;
            if(previous.Status!="attempted")
            {if(previous.Status!=status)throw new InvalidOperationException("Delivery outcome is already recorded.");return previous;}
            var receipt=previous with {Status=status,UpdatedAtUtc=_clock.GetUtcNow()};
            using var update=Command(db,tx,"UPDATE planning_wake_receipts SET payload=$p WHERE huddle=$h AND agent=$a AND request=$r",("$p",JsonSerializer.Serialize(receipt)),("$h",huddleId),("$a",agentId),("$r",requestId));update.ExecuteNonQuery();return receipt;
        });
    }
    public IReadOnlyList<PlanningWakeReceipt> WakeReceipts(string projectId,string huddleId)=>Transaction<IReadOnlyList<PlanningWakeReceipt>>((db,tx)=>
    {
        _=Owner(db,tx,projectId,huddleId);WakeSchema(db,tx);
        using var cmd=Command(db,tx,"SELECT payload FROM planning_wake_receipts WHERE huddle=$h ORDER BY rowid DESC LIMIT 128",("$h",huddleId));
        using var r=cmd.ExecuteReader();var result=new List<PlanningWakeReceipt>();while(r.Read())result.Add(JsonSerializer.Deserialize<PlanningWakeReceipt>(r.GetString(0))!);return result;
    });
    public PlanningHuddle RecordNativeReply(string projectId,string huddleId,string agentId,int approvedRevision,string host,string nativeId,string message,bool truncated,string requestId)
    {
        agentId=Agent(agentId);Text(host,64);Text(nativeId,256);Text(message,32000);
        return Change("agent.native_reply",requestId,new {projectId,huddleId,agentId,approvedRevision,host,nativeId,message,truncated},(db,tx)=>
        {
            // A previously dispatched native call can finish after deletion. Preserve its receipt without reopening work.
            var huddle=Find(db,tx,huddleId,includeTrashed:true);
            if(huddle is null || huddle.ProjectId!=projectId)throw new KeyNotFoundException("Thread not found in this project.");
            if(!huddle.Participants.Any(p=>p.AgentId==agentId))throw new UnauthorizedAccessException("Unknown participant.");
            if(!huddle.IsChat&&!Conversation(db,tx,huddle).Events.Any(e=>e.Kind=="work.approved"&&e.Revision==approvedRevision))
                throw new InvalidOperationException("This revision was never approved.");
            // A peer named in a final answer is asked to act, exactly as if the agent had posted the message itself.
            var mentions=ExtractMentions(huddle,message).Where(m=>m!=agentId).ToArray();
            huddle=Event(db,tx,huddle,PlanningActorKind.Agent,agentId,"work.native_reply",message,
                mentions.Length==0?Json(new {host,nativeId,replyTruncated=truncated,source="managed-cli"}):
                Json(new {host,nativeId,replyTruncated=truncated,source="managed-cli",mentions}),approvedRevision);
            PostResultInThread(db,tx,huddle,agentId,message);
            return huddle;
        },includeTrashed:true);
    }
}
