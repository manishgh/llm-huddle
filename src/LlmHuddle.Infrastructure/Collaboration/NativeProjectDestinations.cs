using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Infrastructure.Collaboration;

public sealed partial class NativeDestinationStore
{
    private readonly TimeProvider _defaultClock;
    private bool AppendProjectDefault(SqliteConnection db,SqliteTransaction tx,string project,string agent,NativeDestination? value,string request,string fingerprint)
    {
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT fingerprint FROM native_project_destination_versions WHERE request=$request";
        cmd.Parameters.AddWithValue("$request",request);
        if(cmd.ExecuteScalar() is string old)
        {if(old!=fingerprint)throw new InvalidOperationException("Request ID was used for different project default terms.");return false;}
        cmd.CommandText="INSERT INTO native_project_destination_versions(project,agent,created_ticks,value,request,fingerprint) VALUES($p,$a,$ticks,$value,$request,$fingerprint)";
        cmd.Parameters.AddWithValue("$p",project);cmd.Parameters.AddWithValue("$a",agent);cmd.Parameters.AddWithValue("$ticks",_defaultClock.GetUtcNow().UtcTicks);
        cmd.Parameters.AddWithValue("$value",value is null?DBNull.Value:JsonSerializer.Serialize(value));cmd.Parameters.AddWithValue("$fingerprint",fingerprint);cmd.ExecuteNonQuery();return true;
    }
    public void ClearProjectDefault(string project,string agent,string requestId,Action? validateBeforeCommit=null)
    {
        ValidateRequest(requestId);using var db=Open();using var tx=db.BeginTransaction(deferred:false);
        var fingerprint=Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new{operation="clear-project-default",project,agent})));
        if(AppendProjectDefault(db,tx,project,agent,null,requestId,fingerprint))validateBeforeCommit?.Invoke();tx.Commit();
    }
    public IReadOnlyList<NativeDestination> ProjectDefaults(string project,IReadOnlyList<string> members,DateTimeOffset asOf)
    {
        using var db=Open();using var tx=db.BeginTransaction(deferred:false);var result=ReadProjectDefaults(db,tx,project,members,asOf);tx.Commit();return result;
    }
    public IReadOnlyList<NativeDestination> CurrentProjectDefaults(string project,IReadOnlyList<string> members)=>
        ProjectDefaults(project,members,_defaultClock.GetUtcNow()).Select(d=>d with
        {Detail="Current reusable owner choice for future huddles in this project."}).ToArray();
    private static List<NativeDestination> ReadProjectDefaults(SqliteConnection db,SqliteTransaction tx,string project,IReadOnlyList<string> members,DateTimeOffset asOf)
    {
        var result=new List<NativeDestination>();
        foreach(var agent in members.Distinct(StringComparer.Ordinal).Take(PlanningHuddleStore.MaxParticipants))
        {
            using var cmd=db.CreateCommand();cmd.Transaction=tx;
            cmd.CommandText="SELECT value FROM native_project_destination_versions WHERE project=$p AND agent=$a AND created_ticks<=$ticks ORDER BY created_ticks DESC,sequence DESC LIMIT 1";
            cmd.Parameters.AddWithValue("$p",project);cmd.Parameters.AddWithValue("$a",agent);cmd.Parameters.AddWithValue("$ticks",asOf.UtcTicks);
            if(cmd.ExecuteScalar() is string json)
                result.Add(JsonSerializer.Deserialize<NativeDestination>(json)! with {Status="project-default",Detail="Reusable owner choice as of this huddle's creation; materialized only on approval.",DispatchedRevision=null});
        }
        return result;
    }
    public void MaterializeProjectDefaults(string project,string huddle,IReadOnlyList<string> members,DateTimeOffset createdAtUtc)
    {
        using var db=Open();using var tx=db.BeginTransaction(deferred:false);
        foreach(var candidate in ReadProjectDefaults(db,tx,project,members,createdAtUtc))
        {
            var value=candidate with {Status="pending",Detail="Reusable project destination selected for this approved huddle."};
            using var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText="INSERT OR IGNORE INTO native_destinations(project,huddle,agent,value,generation) VALUES($p,$h,$a,$v,$g)";
            cmd.Parameters.AddWithValue("$p",project);cmd.Parameters.AddWithValue("$h",huddle);cmd.Parameters.AddWithValue("$a",value.AgentId);
            cmd.Parameters.AddWithValue("$v",JsonSerializer.Serialize(value));cmd.Parameters.AddWithValue("$g",Guid.NewGuid().ToString("N"));cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
