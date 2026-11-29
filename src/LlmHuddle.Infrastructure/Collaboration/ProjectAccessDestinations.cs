using System.Security.Cryptography;
using System.Text.Json;

namespace LlmHuddle.Infrastructure.Collaboration;

public sealed partial class NativeDestinationStore
{
    private static string ProjectDestinationFingerprint(string project,NativeDestination value)=>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new{operation="set-project-default",project,value})));

    public NativeDestination? ReplayProjectDestination(string project,NativeDestination value,string requestId)
    {
        ValidateRequest(requestId);using var db=Open();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT fingerprint,value FROM native_project_destination_versions WHERE request=$r";cmd.Parameters.AddWithValue("$r",requestId);
        using var reader=cmd.ExecuteReader();if(!reader.Read())return null;
        if(reader.GetString(0)!=ProjectDestinationFingerprint(project,value))throw new InvalidOperationException("Request ID was used for different project destination terms.");
        return reader.IsDBNull(1)?null:JsonSerializer.Deserialize<NativeDestination>(reader.GetString(1));
    }
    public NativeDestination SetProjectDestination(string project,NativeDestination value,string requestId,Action? validateBeforeCommit=null)
    {
        ValidateRequest(requestId);using var db=Open();using var tx=db.BeginTransaction(deferred:false);
        if(AppendProjectDefault(db,tx,project,value.AgentId,value,requestId,ProjectDestinationFingerprint(project,value)))validateBeforeCommit?.Invoke();tx.Commit();return value;
    }
    public IReadOnlyList<NativeDestination> ListProjectDestinations(string project)
    {
        using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="""
            SELECT v.value FROM native_project_destination_versions v WHERE v.project=$p AND v.created_ticks<=$now
            AND NOT EXISTS(SELECT 1 FROM native_project_destination_versions newer WHERE newer.project=v.project AND newer.agent=v.agent
                AND newer.created_ticks<=$now AND (newer.created_ticks>v.created_ticks OR (newer.created_ticks=v.created_ticks AND newer.sequence>v.sequence)))
            AND v.value IS NOT NULL ORDER BY v.agent LIMIT 100
            """;cmd.Parameters.AddWithValue("$p",project);cmd.Parameters.AddWithValue("$now",_defaultClock.GetUtcNow().UtcTicks);
        using var reader=cmd.ExecuteReader();var items=new List<NativeDestination>();while(reader.Read())items.Add(JsonSerializer.Deserialize<NativeDestination>(reader.GetString(0))! with{Status="project-default",DispatchedRevision=null,Detail="Reusable work destination for future huddles in this project."});return items;
    }
}
